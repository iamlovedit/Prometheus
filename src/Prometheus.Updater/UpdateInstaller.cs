using System.Diagnostics;
using System.IO.Compression;
using Prometheus.Update;

namespace Prometheus.Updater;

internal static class UpdateInstaller
{
    public static async Task<string> PrepareStagingAsync(UpdateApplyPlan plan,
        Func<string, string, bool>? validateDesktopVersion = null)
    {
        UpdateValidation.ValidateApplyPlan(plan);
        await UpdateSecurity.VerifyFileAsync(plan.PackagePath, plan.PackageSize,
            plan.PackageSha256).ConfigureAwait(false);

        var installRoot = NormalizeInstallRoot(plan.InstallRoot);
        var stagingRoot = plan.PreparedRoot is null
            ? installRoot + ".update-staging-" + Guid.NewGuid().ToString("N")
            : Path.GetFullPath(plan.PreparedRoot);
        if (plan.PreparedRoot is not null && (!stagingRoot.StartsWith(installRoot + ".update-staging-",
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetDirectoryName(stagingRoot), Path.GetDirectoryName(installRoot),
                StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The prepared update must be a sibling of the installation.");
        try
        {
            if (plan.PreparedRoot is not null)
            {
                UpdatePackages.EnsureNoReparsePoints(stagingRoot, UpdateProtocol.ManifestFileName);
                var manifestPath = Path.Combine(stagingRoot, UpdateProtocol.ManifestFileName);
                await UpdateSecurity.VerifyFileAsync(manifestPath, new FileInfo(manifestPath).Length,
                    plan.PreparedManifestSha256!).ConfigureAwait(false);
                var manifest = await UpdatePackages.ReadDirectoryManifestAsync(stagingRoot).ConfigureAwait(false);
                if (manifest.Version != plan.TargetVersion) throw new InvalidDataException("Prepared version mismatch.");
                await UpdatePackages.VerifyDirectoryAsync(stagingRoot, manifest).ConfigureAwait(false);
            }
            else
            {
                await UpdatePackages.MaterializeFullAsync(plan.PackagePath, plan.TargetVersion,
                    stagingRoot).ConfigureAwait(false);
            }
            var desktopPath = Path.Combine(stagingRoot,
                UpdateProtocol.DesktopExecutableName);
            if (!File.Exists(desktopPath))
            {
                throw new InvalidDataException(
                    $"The update package does not contain {UpdateProtocol.DesktopExecutableName} at its root.");
            }

            var isExpectedVersion = validateDesktopVersion is null
                ? HasExpectedDesktopVersion(desktopPath, plan.TargetVersion)
                : validateDesktopVersion(desktopPath, plan.TargetVersion);
            if (!isExpectedVersion)
            {
                throw new InvalidDataException(
                    "The desktop executable version does not match the GitHub Release tag.");
            }
            return stagingRoot;
        }
        catch
        {
            TryDeleteDirectory(stagingRoot);
            throw;
        }
    }

    public static string GetBackupRoot(string installRoot)
    {
        return NormalizeInstallRoot(installRoot) + ".rollback";
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch (Exception exception)
        {
            BootstrapperLog.Write(
                $"Unable to remove update directory {path}: {exception.Message}");
        }
    }


    private static bool HasExpectedDesktopVersion(string desktopPath, string targetVersion)
    {
        var productVersion = FileVersionInfo.GetVersionInfo(desktopPath).ProductVersion?
            .Split('+')[0];
        return string.Equals(productVersion, targetVersion, StringComparison.Ordinal);
    }

    private static string NormalizeInstallRoot(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var installRoot = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(Path.GetFileName(installRoot))
            || Directory.GetParent(installRoot) is null)
        {
            throw new InvalidDataException("The Prometheus installation directory is invalid.");
        }
        return installRoot;
    }

}
