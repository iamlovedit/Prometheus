using Prometheus.Update;

namespace Prometheus.Update.Tests;

public sealed class UpdatePackageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prometheus-delta-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Delta_RoundTrip_ReusesUnchangedAndAddsReplacesDeletesFiles()
    {
        var old = MakeDirectory("old");
        var target = MakeDirectory("target");
        await File.WriteAllTextAsync(Path.Combine(old, "unchanged.dll"), "same");
        await File.WriteAllTextAsync(Path.Combine(target, "unchanged.dll"), "same");
        await File.WriteAllTextAsync(Path.Combine(old, "changed.dll"), "old");
        await File.WriteAllTextAsync(Path.Combine(target, "changed.dll"), "new");
        await File.WriteAllTextAsync(Path.Combine(old, "deleted.dll"), "deleted");
        await File.WriteAllTextAsync(Path.Combine(target, "added.dll"), "added");
        var full = Path.Combine(_root, "full.zip");
        var delta = Path.Combine(_root, "delta.zip");
        await UpdatePackages.CreateFullAsync(target, "2.0.0", full);
        var manifest = await UpdatePackages.CreateDeltaAsync(old, "1.0.0", target, "2.0.0", delta);
        Assert.Equal(new[] { "added.dll", "changed.dll" }, manifest.PayloadPaths);

        var destination = Path.Combine(_root, "staging");
        await UpdatePackages.MaterializeDeltaAsync(delta, old, "1.0.0", "2.0.0", destination);
        await UpdatePackages.VerifyDirectoryAsync(destination, manifest.Target);
        Assert.False(File.Exists(Path.Combine(destination, "deleted.dll")));
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(destination, "changed.dll")));
        Assert.Equal("same", await File.ReadAllTextAsync(Path.Combine(destination, "unchanged.dll")));
    }

    [Fact]
    public async Task Delta_WhenReusedFileWasModified_RejectsBeforeChangingInstallation()
    {
        var old = MakeDirectory("old");
        var target = MakeDirectory("target");
        await File.WriteAllTextAsync(Path.Combine(old, "same.dll"), "same");
        await File.WriteAllTextAsync(Path.Combine(target, "same.dll"), "same");
        var delta = Path.Combine(_root, "delta.zip");
        await UpdatePackages.CreateDeltaAsync(old, "1.0.0", target, "2.0.0", delta);
        await File.WriteAllTextAsync(Path.Combine(old, "same.dll"), "evil");
        await Assert.ThrowsAnyAsync<Exception>(() => UpdatePackages.MaterializeDeltaAsync(delta, old, "1.0.0", "2.0.0", Path.Combine(_root, "staging")));
        Assert.Equal("evil", await File.ReadAllTextAsync(Path.Combine(old, "same.dll")));
    }

    [Theory]
    [InlineData("../escape.dll")]
    [InlineData("C:/escape.dll")]
    [InlineData("CON.txt")]
    [InlineData("prometheus-manifest.json")]
    public void Manifest_WithUnsafeOrReservedPath_IsRejected(string path)
    {
        var manifest = new UpdateFileManifest { Version = "2.0.0", Files = [new UpdateFile { Path = path, Size = 1, Sha256 = new string('a', 64) }] };
        Assert.Throws<InvalidDataException>(() => UpdatePackages.ValidateManifest(manifest));
    }

    [Fact]
    public void Manifest_WithFileDirectoryCollision_IsRejected()
    {
        var manifest = new UpdateFileManifest { Version = "2.0.0", Files = [new UpdateFile { Path = "a", Sha256 = new string('a', 64) }, new UpdateFile { Path = "a/b", Sha256 = new string('b', 64) }] };
        Assert.Throws<InvalidDataException>(() => UpdatePackages.ValidateManifest(manifest));
    }

    [Fact]
    public async Task FullPackage_WithExplicitFileDirectoryCollision_IsRejected()
    {
        MakeDirectory("source");
        var zip = Path.Combine(_root, "collision.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
        {
            archive.CreateEntry("a/");
            using var file = archive.CreateEntry("a").Open();
            file.WriteByte(1);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdatePackages.MaterializeFullAsync(zip, "2.0.0", Path.Combine(_root, "staging")));
    }

    private string MakeDirectory(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
