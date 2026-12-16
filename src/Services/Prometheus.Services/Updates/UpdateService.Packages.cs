#nullable enable
using Prometheus.Services.Interfaces.Updates;
using Prometheus.Update;
using Serilog;

namespace Prometheus.Services.Updates;

public sealed partial class UpdateService
{
    private GitHubReleaseSelection SelectDownload(GitHubReleaseSelection full)
    {
        _isDelta = false;
        if (_options.IsMsiInstall)
            return UpdateValidation.ValidatePackageAsset(full.Release, _options.GitHubOwner,
                _options.GitHubRepository, $"Prometheus-{full.Version}-win-x64.msi");
        var name = $"Prometheus-{_options.CurrentVersion}-to-{full.Version}-win-x64.delta.zip";
        if (!full.Release.Assets.Any(asset => asset.Name == name)) return full;
        try
        {
            var delta = UpdateValidation.ValidatePackageAsset(full.Release, _options.GitHubOwner,
                _options.GitHubRepository, name);
            if (delta.Package.Size >= full.Package.Size) return full;
            _isDelta = true;
            return delta;
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Ignoring an invalid optional delta package");
            return full;
        }
    }

    private void RefreshAvailableUpdate()
    {
        if (_selection is null) return;
        AvailableUpdate = new AvailableUpdate
        {
            Version = _selection.Version,
            ReleaseNotes = _selection.Release.Body ?? string.Empty,
            DownloadSize = _selection.Package.Size,
            IsIncremental = _isDelta,
            IsMsi = _options.IsMsiInstall,
            ReleasePageUrl = new Uri($"https://github.com/{_options.GitHubOwner}/"
                + $"{_options.GitHubRepository}/releases/tag/{_selection.Release.TagName}")
        };
    }

    private async Task DownloadAndPrepareAsync(CancellationToken cancellationToken)
    {
        var selection = _selection ?? throw new InvalidOperationException("Missing update selection.");
        SetState(UpdateState.Downloading, 0, null);
        var updateRoot = Path.Combine(_localDataRoot, "Updates", selection.Version);
        Directory.CreateDirectory(updateRoot);
        _packageSha256 = await ResolvePackageSha256Async(selection, cancellationToken).ConfigureAwait(false);
        _packagePath = Path.Combine(updateRoot, selection.Package.Name);
        var metadataPath = _packagePath + ".download.json";
        PreparePartialDownload(metadataPath, _packagePath, selection, _packageSha256);
        if (File.Exists(_packagePath))
        {
            try
            {
                await UpdateSecurity.VerifyFileAsync(_packagePath, selection.Package.Size,
                    _packageSha256, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                File.Delete(_packagePath);
            }
        }
        if (!File.Exists(_packagePath))
            await DownloadPackageAsync(selection.Package.BrowserDownloadUrl, _packagePath,
                selection.Package.Size, cancellationToken).ConfigureAwait(false);
        SetState(UpdateState.Verifying, 1, null);
        try
        {
            await UpdateSecurity.VerifyFileAsync(_packagePath, selection.Package.Size,
                _packageSha256, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            File.Delete(_packagePath);
            throw;
        }
        File.Delete(metadataPath);
        var installRoot = Path.GetFullPath(_options.InstallRoot).TrimEnd(Path.DirectorySeparatorChar);
        var dataRoot = Path.GetFullPath(_localDataRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (installRoot.Equals(dataRoot, StringComparison.OrdinalIgnoreCase)
            || installRoot.StartsWith(dataRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || dataRoot.StartsWith(installRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Application and user data directories must be separate.");
        if (_options.IsMsiInstall) return;
        _preparedRoot = installRoot + ".update-staging-" + Guid.NewGuid().ToString("N");
        var manifest = _isDelta
            ? await UpdatePackages.MaterializeDeltaAsync(_packagePath, installRoot, _options.CurrentVersion,
                selection.Version, _preparedRoot, cancellationToken).ConfigureAwait(false)
            : await UpdatePackages.MaterializeFullAsync(_packagePath, selection.Version,
                _preparedRoot, cancellationToken).ConfigureAwait(false);
        if (!manifest.Files.Any(file => file.Path == UpdateProtocol.DesktopExecutableName))
            throw new InvalidDataException("Package does not contain the desktop executable.");
        if (!_validateDesktopVersion(Path.Combine(_preparedRoot, UpdateProtocol.DesktopExecutableName), selection.Version))
            throw new InvalidDataException("The staged desktop version does not match the Release.");
        _preparedManifestSha256 = await UpdateSecurity.ComputeSha256Async(
            Path.Combine(_preparedRoot, UpdateProtocol.ManifestFileName), cancellationToken).ConfigureAwait(false);
    }

    private void CleanupPreparedRoot()
    {
        if (_preparedRoot is not null && Directory.Exists(_preparedRoot))
        {
            try { Directory.Delete(_preparedRoot, true); }
            catch (IOException exception) { Log.Debug(exception, "Unable to remove stale update staging"); }
            catch (UnauthorizedAccessException exception) { Log.Debug(exception, "Unable to remove stale update staging"); }
        }
        _preparedRoot = null;
        _preparedManifestSha256 = null;
    }
}
