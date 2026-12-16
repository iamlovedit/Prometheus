using System.IO.Compression;
using System.Text.Json;

namespace Prometheus.Update;

/// <summary>Builds and reconstructs file deltas against an exhaustive target file inventory.</summary>
public static class UpdatePackages
{
    private const int MaximumFiles = 20000;
    private const long MaximumExpandedSize = 8L * 1024 * 1024 * 1024;

    public static async Task<UpdateFileManifest> CreateManifestAsync(string root, string version,
        CancellationToken cancellationToken = default)
    {
        var manifest = new UpdateFileManifest { Version = version };
        foreach (var path in EnumerateSafeFiles(root).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (relative == UpdateProtocol.ManifestFileName) continue;
            manifest.Files.Add(new UpdateFile
            {
                Path = relative,
                Size = new FileInfo(path).Length,
                Sha256 = await UpdateSecurity.ComputeSha256Async(path, cancellationToken).ConfigureAwait(false)
            });
        }
        ValidateManifest(manifest);
        return manifest;
    }

    public static async Task<UpdateFileManifest> CreateFullAsync(string sourceRoot, string version,
        string zipPath, CancellationToken cancellationToken = default)
    {
        var manifest = await CreateManifestAsync(sourceRoot, version, cancellationToken).ConfigureAwait(false);
        WriteManifest(sourceRoot, manifest);
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        await AddFileAsync(archive, Path.Combine(sourceRoot, UpdateProtocol.ManifestFileName),
            UpdateProtocol.ManifestFileName, cancellationToken).ConfigureAwait(false);
        foreach (var file in manifest.Files)
        {
            await AddFileAsync(archive, UpdatePaths.ResolveUnderRoot(sourceRoot, file.Path),
                file.Path, cancellationToken).ConfigureAwait(false);
        }
        return manifest;
    }

    public static async Task<UpdateDeltaManifest> CreateDeltaAsync(string baseRoot, string baseVersion,
        string targetRoot, string targetVersion, string zipPath,
        CancellationToken cancellationToken = default)
    {
        var baseline = await CreateManifestAsync(baseRoot, baseVersion, cancellationToken).ConfigureAwait(false);
        var target = await CreateManifestAsync(targetRoot, targetVersion, cancellationToken).ConfigureAwait(false);
        if (UpdateVersion.Parse(baseVersion).CompareTo(UpdateVersion.Parse(targetVersion)) >= 0)
            throw new InvalidDataException("A delta must target a newer version.");
        var previous = baseline.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var delta = new UpdateDeltaManifest
        {
            BaseVersion = baseVersion,
            Target = target,
            PayloadPaths = target.Files.Where(file => !previous.TryGetValue(file.Path, out var old)
                || old.Size != file.Size || old.Sha256 != file.Sha256).Select(file => file.Path).ToList()
        };
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var entry = archive.CreateEntry(UpdateProtocol.DeltaManifestFileName);
        await using (var stream = entry.Open())
        {
            await JsonSerializer.SerializeAsync(stream, delta, UpdateJsonContext.Default.UpdateDeltaManifest,
                cancellationToken).ConfigureAwait(false);
        }
        foreach (var relative in delta.PayloadPaths)
        {
            await AddFileAsync(archive, UpdatePaths.ResolveUnderRoot(targetRoot, relative),
                "files/" + relative, cancellationToken).ConfigureAwait(false);
        }
        return delta;
    }

    public static async Task<UpdateFileManifest> MaterializeFullAsync(string zipPath, string version,
        string destination, CancellationToken cancellationToken = default)
    {
        CreateEmptyDestination(destination);
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = ReadSafeEntries(archive);
        UpdateFileManifest? manifest = null;
        if (entries.TryGetValue(UpdateProtocol.ManifestFileName, out var manifestEntry))
        {
            manifest = await ReadManifestAsync(manifestEntry, cancellationToken).ConfigureAwait(false);
            ValidateManifest(manifest);
            if (manifest.Version != version) throw new InvalidDataException("Package manifest version mismatch.");
            var expected = manifest.Files.Select(file => file.Path).Append(UpdateProtocol.ManifestFileName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!expected.SetEquals(entries.Keys)) throw new InvalidDataException("Package inventory mismatch.");
        }
        foreach (var (path, entry) in entries)
        {
            await ExtractAsync(entry, UpdatePaths.ResolveUnderRoot(destination, path), cancellationToken).ConfigureAwait(false);
        }
        manifest ??= await CreateManifestAsync(destination, version, cancellationToken).ConfigureAwait(false);
        await VerifyDirectoryAsync(destination, manifest, cancellationToken).ConfigureAwait(false);
        WriteManifest(destination, manifest);
        return manifest;
    }

    public static async Task<UpdateFileManifest> MaterializeDeltaAsync(string zipPath, string baseRoot,
        string baseVersion, string targetVersion, string destination,
        CancellationToken cancellationToken = default)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = ReadSafeEntries(archive);
        if (!entries.TryGetValue(UpdateProtocol.DeltaManifestFileName, out var entry)
            || entry.Length > 8 * 1024 * 1024)
            throw new InvalidDataException("Missing or oversized delta manifest.");
        await using var stream = entry.Open();
        var delta = await JsonSerializer.DeserializeAsync(stream, UpdateJsonContext.Default.UpdateDeltaManifest,
            cancellationToken).ConfigureAwait(false) ?? throw new InvalidDataException("Empty delta manifest.");
        if (delta.SchemaVersion != UpdateProtocol.SchemaVersion || delta.BaseVersion != baseVersion
            || delta.Target is null || delta.Target.Version != targetVersion
            || delta.PayloadPaths is null || UpdateVersion.Parse(baseVersion).CompareTo(UpdateVersion.Parse(targetVersion)) >= 0)
            throw new InvalidDataException("Delta version mismatch.");
        ValidateManifest(delta.Target);
        var targets = delta.Target.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var payload = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in delta.PayloadPaths)
        {
            if (path != UpdatePaths.NormalizeRelativePath(path) || !targets.ContainsKey(path) || !payload.Add(path))
                throw new InvalidDataException("Invalid delta payload inventory.");
        }
        if (!entries.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(
                payload.Select(path => "files/" + path).Append(UpdateProtocol.DeltaManifestFileName)))
            throw new InvalidDataException("Delta archive inventory mismatch.");
        CreateEmptyDestination(destination);
        foreach (var file in delta.Target.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = UpdatePaths.ResolveUnderRoot(destination, file.Path);
            if (payload.Contains(file.Path))
            {
                var content = entries["files/" + file.Path];
                if (content.Length != file.Size) throw new InvalidDataException("Delta file size mismatch.");
                await ExtractAsync(content, target, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var source = UpdatePaths.ResolveUnderRoot(baseRoot, file.Path);
                EnsureNoReparsePoints(baseRoot, file.Path);
                await UpdateSecurity.VerifyFileAsync(source, file.Size, file.Sha256, cancellationToken).ConfigureAwait(false);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var input = File.OpenRead(source);
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }
        }
        await VerifyDirectoryAsync(destination, delta.Target, cancellationToken).ConfigureAwait(false);
        WriteManifest(destination, delta.Target);
        return delta.Target;
    }

    public static void ValidateManifest(UpdateFileManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.SchemaVersion != UpdateProtocol.SchemaVersion
            || !UpdateVersion.TryParse(manifest.Version, out _)
            || manifest.RuntimeIdentifier != UpdateProtocol.WindowsX64Rid
            || manifest.Files is null || manifest.Files.Count is 0 or > MaximumFiles)
            throw new InvalidDataException("Invalid update manifest.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long size = 0;
        foreach (var file in manifest.Files)
        {
            if (file is null || file.Path != UpdatePaths.NormalizeRelativePath(file.Path)
                || file.Path.Equals(UpdateProtocol.ManifestFileName, StringComparison.OrdinalIgnoreCase)
                || file.Path.Equals(UpdateProtocol.DeltaManifestFileName, StringComparison.OrdinalIgnoreCase)
                || file.Size < 0 || file.Size > MaximumExpandedSize || !UpdateValidation.IsSha256(file.Sha256)
                || !paths.Add(file.Path))
                throw new InvalidDataException("Invalid update file inventory.");
            size += file.Size;
            if (size > MaximumExpandedSize) throw new InvalidDataException("Update exceeds size limit.");
        }
        foreach (var path in paths)
        {
            for (var index = path.IndexOf('/'); index >= 0; index = path.IndexOf('/', index + 1))
                if (paths.Contains(path[..index])) throw new InvalidDataException("File/directory conflict in update.");
        }
    }

    public static async Task VerifyDirectoryAsync(string root, UpdateFileManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ValidateManifest(manifest);
        var actual = EnumerateSafeFiles(root).Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Equals(UpdateProtocol.ManifestFileName, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actual.SetEquals(manifest.Files.Select(file => file.Path)))
            throw new InvalidDataException("Prepared update contains missing or unexpected files.");
        foreach (var file in manifest.Files)
        {
            EnsureNoReparsePoints(root, file.Path);
            await UpdateSecurity.VerifyFileAsync(UpdatePaths.ResolveUnderRoot(root, file.Path), file.Size,
                file.Sha256, cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<UpdateFileManifest> ReadDirectoryManifestAsync(string root,
        CancellationToken cancellationToken = default)
    {
        EnsureNoReparsePoints(root, UpdateProtocol.ManifestFileName);
        var path = Path.Combine(root, UpdateProtocol.ManifestFileName);
        if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new InvalidDataException("Oversized manifest.");
        await using var stream = File.OpenRead(path);
        var manifest = await JsonSerializer.DeserializeAsync(stream, UpdateJsonContext.Default.UpdateFileManifest,
            cancellationToken).ConfigureAwait(false) ?? throw new InvalidDataException("Empty manifest.");
        ValidateManifest(manifest);
        return manifest;
    }

    public static void EnsureNoReparsePoints(string root, string relative)
    {
        var current = Path.GetFullPath(root);
        for (var directory = new DirectoryInfo(current); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Reparse points are not allowed in update paths.");
        foreach (var segment in UpdatePaths.NormalizeRelativePath(relative).Split('/'))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Reparse points are not allowed in update paths.");
        }
    }

    private static IEnumerable<string> EnumerateSafeFiles(string root)
    {
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Reparse directories are not allowed.");
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Reparse entries are not allowed.");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (var file in EnumerateSafeFiles(path)) yield return file;
            }
            else yield return path;
        }
    }

    private static Dictionary<string, ZipArchiveEntry> ReadSafeEntries(ZipArchive archive)
    {
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        var allPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long size = 0;
        if (archive.Entries.Count > MaximumFiles + 1) throw new InvalidDataException("Too many update entries.");
        foreach (var entry in archive.Entries)
        {
            var path = UpdatePaths.NormalizeRelativePath(entry.FullName.TrimEnd('/'));
            if (!allPaths.Add(path)) throw new InvalidDataException("Duplicate update file/directory entry.");
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000
                || ((FileAttributes)entry.ExternalAttributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Links are not allowed in update archives.");
            if (string.IsNullOrEmpty(entry.Name)) continue;
            size += entry.Length;
            if (size > MaximumExpandedSize || !files.TryAdd(path, entry))
                throw new InvalidDataException("Oversized or duplicate update entries.");
        }
        foreach (var path in allPaths)
            for (var index = path.IndexOf('/'); index >= 0; index = path.IndexOf('/', index + 1))
                if (files.ContainsKey(path[..index])) throw new InvalidDataException("File/directory conflict in archive.");
        return files;
    }

    private static async Task<UpdateFileManifest> ReadManifestAsync(ZipArchiveEntry entry, CancellationToken token)
    {
        if (entry.Length > 8 * 1024 * 1024) throw new InvalidDataException("Oversized manifest.");
        await using var stream = entry.Open();
        return await JsonSerializer.DeserializeAsync(stream, UpdateJsonContext.Default.UpdateFileManifest, token)
            .ConfigureAwait(false) ?? throw new InvalidDataException("Empty manifest.");
    }

    private static void CreateEmptyDestination(string destination)
    {
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("Update staging already exists.");
        Directory.CreateDirectory(destination);
    }

    private static void WriteManifest(string root, UpdateFileManifest manifest) =>
        UpdatePaths.WriteJsonAtomic(Path.Combine(root, UpdateProtocol.ManifestFileName), manifest,
            UpdateJsonContext.Default.UpdateFileManifest);

    private static async Task ExtractAsync(ZipArchiveEntry entry, string path, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var source = entry.Open();
        await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(destination, token).ConfigureAwait(false);
    }

    private static async Task AddFileAsync(ZipArchive archive, string path, string name, CancellationToken token)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using var source = File.OpenRead(path);
        await using var target = entry.Open();
        await source.CopyToAsync(target, token).ConfigureAwait(false);
    }
}
