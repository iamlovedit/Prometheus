using Prometheus.Update;

try
{
    if (args.Length == 0 || args[0] is not ("full" or "delta"))
        throw new ArgumentException("Usage: full --source <publish> --version <version> --output <zip>, or delta --base-zip <zip> --base-version <version> --source <publish> --version <version> --output <zip> --full-zip <zip>.");

    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    var allowed = args[0] == "full"
        ? new[] { "--source", "--version", "--output" }
        : new[] { "--base-zip", "--base-version", "--source", "--version", "--output", "--full-zip" };
    for (var i = 1; i < args.Length; i += 2)
    {
        if (i + 1 >= args.Length || !allowed.Contains(args[i]) || !options.TryAdd(args[i], args[i + 1]))
            throw new ArgumentException("Unknown, duplicate, or incomplete argument: " + args[i]);
    }
    foreach (var key in allowed)
        if (!options.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Missing argument: " + key);

    var version = options["--version"];
    _ = UpdateVersion.Parse(version);
    var source = Path.GetFullPath(options["--source"]);
    var output = Path.GetFullPath(options["--output"]);
    if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
    RejectOutputUnderSource(source, output);
    if (File.Exists(output) || File.Exists(output + ".sha256"))
        throw new IOException("Output or checksum already exists: " + output);
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);

    // Build in an exclusively owned directory, publishing only verified packages.
    var temporary = Directory.CreateTempSubdirectory("Prometheus.ReleaseTool-");
    try
    {
        var candidate = Path.Combine(temporary.FullName, "package.zip");
        if (args[0] == "full")
        {
            await UpdatePackages.CreateFullAsync(source, version, candidate);
        }
        else
        {
            var baseVersion = options["--base-version"];
            _ = UpdateVersion.Parse(baseVersion);
            var baseline = Path.Combine(temporary.FullName, "baseline");
            var reconstructed = Path.Combine(temporary.FullName, "reconstructed");
            var full = Path.Combine(temporary.FullName, "full");
            await UpdatePackages.MaterializeFullAsync(Path.GetFullPath(options["--base-zip"]), baseVersion, baseline);
            var delta = await UpdatePackages.CreateDeltaAsync(baseline, baseVersion, source, version, candidate);
            await UpdatePackages.MaterializeDeltaAsync(candidate, baseline, baseVersion, version, reconstructed);
            await UpdatePackages.VerifyDirectoryAsync(reconstructed, delta.Target);
            await UpdatePackages.VerifyDirectoryAsync(source, delta.Target);
            // Also prove equivalence to the actual full artifact, not just the publish directory.
            await UpdatePackages.MaterializeFullAsync(Path.GetFullPath(options["--full-zip"]), version, full);
            await UpdatePackages.VerifyDirectoryAsync(full, delta.Target);
            if (new FileInfo(candidate).Length >= new FileInfo(options["--full-zip"]).Length)
            {
                Console.WriteLine("Delta verified but is not smaller than the full ZIP; publishing full only.");
                return 0;
            }
        }
        var hash = await UpdateSecurity.ComputeSha256Async(candidate);
        File.Move(candidate, output);
        await File.WriteAllTextAsync(output + ".sha256", $"{hash.ToLowerInvariant()}  {Path.GetFileName(output)}");
        Console.WriteLine($"Created {output}");
    }
    finally
    {
        // This path is returned by CreateTempSubdirectory, never supplied by the caller.
        if (temporary.Exists && !temporary.Attributes.HasFlag(FileAttributes.ReparsePoint))
            temporary.Delete(true);
    }
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine("Release packaging failed: " + exception.Message);
    return 1;
}

static void RejectOutputUnderSource(string source, string output)
{
    var root = Path.TrimEndingDirectorySeparator(source) + Path.DirectorySeparatorChar;
    if (output.StartsWith(root, StringComparison.OrdinalIgnoreCase) || string.Equals(source, output, StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("Package output must be outside the source directory.");
    // Prevent a junction in the output path from redirecting writes into the source.
    for (var directory = new DirectoryInfo(Path.GetDirectoryName(output)!); directory != null; directory = directory.Parent)
        if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException("Package output directory must not traverse a reparse point.");
}
