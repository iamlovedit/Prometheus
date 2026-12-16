param(
    [Parameter(Mandatory = $true)]
    [string]$PreviousMsiPath,

    [Parameter(Mandatory = $true)]
    [string]$UpgradeMsiPath
)

$ErrorActionPreference = 'Stop'

if ((Get-Process -Name 'Prometheus.Desktop' -ErrorAction SilentlyContinue) -or
    (Test-Path -LiteralPath 'HKCU:\Software\Prometheus\Installer'))
{
    throw 'Run the MSI upgrade test on a clean user account without an existing Prometheus installation or running application.'
}

$resolvedPreviousMsiPath = (Resolve-Path -LiteralPath $PreviousMsiPath).Path
$resolvedUpgradeMsiPath = (Resolve-Path -LiteralPath $UpgradeMsiPath).Path
$installer = New-Object -ComObject WindowsInstaller.Installer

function Get-MsiProperty
{
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,

        [Parameter(Mandatory = $true)]
        [string]$Name
    )

    $database = $installer.OpenDatabase($Path, 0)
    $view = $database.OpenView("SELECT `Value` FROM `Property` WHERE `Property`='$Name'")
    $null = $view.Execute()
    $record = $view.Fetch()

    if ($null -eq $record)
    {
        return $null
    }

    return $record.StringData(1)
}

function Invoke-MsiExec
{
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [Parameter(Mandatory = $true)]
        [string]$Operation
    )

    $processParameters = @{
        FilePath = 'msiexec.exe'
        ArgumentList = $Arguments
        Wait = $true
        PassThru = $true
        WindowStyle = 'Hidden'
    }
    $process = Start-Process @processParameters

    if ($process.ExitCode -notin @(0, 3010))
    {
        throw "$Operation failed with exit code $($process.ExitCode)."
    }

    return $process.ExitCode
}

function Get-InstalledProductVersion
{
    param(
        [Parameter(Mandatory = $true)]
        [string]$ProductCode
    )

    try
    {
        return $installer.ProductInfo($ProductCode, 'VersionString')
    }
    catch
    {
        return $null
    }
}

$previousProductCode = Get-MsiProperty -Path $resolvedPreviousMsiPath -Name 'ProductCode'
$upgradeProductCode = Get-MsiProperty -Path $resolvedUpgradeMsiPath -Name 'ProductCode'
$previousUpgradeCode = Get-MsiProperty -Path $resolvedPreviousMsiPath -Name 'UpgradeCode'
$upgradeUpgradeCode = Get-MsiProperty -Path $resolvedUpgradeMsiPath -Name 'UpgradeCode'
$previousVersion = [Version](Get-MsiProperty -Path $resolvedPreviousMsiPath -Name 'ProductVersion')
$upgradeVersion = [Version](Get-MsiProperty -Path $resolvedUpgradeMsiPath -Name 'ProductVersion')

if ($previousProductCode -eq $upgradeProductCode)
{
    throw 'The previous and upgrade MSI packages must have different ProductCode values.'
}

if ($previousUpgradeCode -ne $upgradeUpgradeCode)
{
    throw 'The previous and upgrade MSI packages must have the same UpgradeCode.'
}

if ($upgradeVersion -le $previousVersion)
{
    throw 'UpgradeMsiPath must have a higher ProductVersion than PreviousMsiPath.'
}

if (($null -ne (Get-InstalledProductVersion -ProductCode $previousProductCode)) -or
    ($null -ne (Get-InstalledProductVersion -ProductCode $upgradeProductCode)))
{
    throw 'One of the MSI packages is already registered for the current user.'
}

$desktopShortcutPath = Join-Path ([Environment]::GetFolderPath(
        [Environment+SpecialFolder]::DesktopDirectory)) 'Prometheus.lnk'
$startupShortcutPath = Join-Path ([Environment]::GetFolderPath(
        [Environment+SpecialFolder]::Startup)) 'Prometheus.lnk'
$startMenuShortcutPath = Join-Path ([Environment]::GetFolderPath(
        [Environment+SpecialFolder]::Programs)) 'Prometheus\Prometheus.lnk'

if ((Test-Path -LiteralPath $desktopShortcutPath) -or
    (Test-Path -LiteralPath $startupShortcutPath) -or
    (Test-Path -LiteralPath $startMenuShortcutPath))
{
    throw 'A Prometheus shortcut already exists. Remove it before running the MSI upgrade test.'
}

$artifactsDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\artifacts'))
New-Item -ItemType Directory -Path $artifactsDirectory -Force | Out-Null

$smokeDirectory = [IO.Path]::GetFullPath(
    (Join-Path $artifactsDirectory ('msi-upgrade-smoke-' + [guid]::NewGuid().ToString('N'))))

if (-not $smokeDirectory.StartsWith(
        $artifactsDirectory + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase))
{
    throw 'The MSI upgrade-test directory escaped the artifacts directory.'
}

$installDirectory = Join-Path $smokeDirectory 'custom-install'
$previousInstallLog = Join-Path $smokeDirectory 'previous-install.log'
$upgradeInstallLog = Join-Path $smokeDirectory 'upgrade-install.log'
$uninstallLog = Join-Path $smokeDirectory 'uninstall.log'
$verificationSucceeded = $false
$previousInstallExitCode = $null
$upgradeInstallExitCode = $null
$uninstallExitCode = $null
$runningApplicationProbe = $null
$runningApplicationClosed = $false
$dataDirectory = Join-Path ([Environment]::GetFolderPath(
        [Environment+SpecialFolder]::LocalApplicationData)) 'Prometheus'
$sentinelPath = Join-Path $dataDirectory ('msi-upgrade-sentinel-' + [guid]::NewGuid().ToString('N') + '.txt')
$sentinelContent = [guid]::NewGuid().ToString('N')

function Assert-UserDataPreserved
{
    if (-not (Test-Path -LiteralPath $sentinelPath) -or
        [IO.File]::ReadAllText($sentinelPath) -cne $sentinelContent)
    {
        throw 'MSI installation, upgrade, or uninstall removed or changed user data.'
    }
}

New-Item -ItemType Directory -Path $smokeDirectory -Force | Out-Null
New-Item -ItemType Directory -Path $dataDirectory -Force | Out-Null
[IO.File]::WriteAllText($sentinelPath, $sentinelContent)

try
{
    $previousInstallExitCode = Invoke-MsiExec -Operation 'Previous MSI installation' -Arguments @(
        '/i',
        "`"$resolvedPreviousMsiPath`"",
        '/qn',
        '/norestart',
        "INSTALLFOLDER=`"$installDirectory`"",
        'DESKTOP_SHORTCUT=0',
        'START_WITH_WINDOWS=1',
        '/l*v',
        "`"$previousInstallLog`"")
    if (-not (Test-Path -LiteralPath (Join-Path $installDirectory 'Prometheus.Desktop.exe')))
    {
        throw 'The previous MSI did not install to the requested custom directory.'
    }
    Assert-UserDataPreserved

    # Exercise installer process closure without starting the application's network/background work.
    $probeDirectory = Join-Path $smokeDirectory 'process-probe'
    $probeExecutable = Join-Path $probeDirectory 'Prometheus.Desktop.exe'
    New-Item -ItemType Directory -Path $probeDirectory | Out-Null
    Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') `
        -Destination $probeExecutable
    $runningApplicationProbe = Start-Process -FilePath $probeExecutable `
        -ArgumentList '-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 300' `
        -WindowStyle Hidden -PassThru
    Start-Sleep -Milliseconds 500
    if ($runningApplicationProbe.HasExited)
    {
        throw 'The running-application probe exited before the MSI major upgrade.'
    }

    $upgradeInstallExitCode = Invoke-MsiExec -Operation 'MSI major upgrade' -Arguments @(
        '/i',
        "`"$resolvedUpgradeMsiPath`"",
        '/qn',
        '/norestart',
        '/l*v',
        "`"$upgradeInstallLog`"")
    $runningApplicationProbe.Refresh()
    $runningApplicationClosed = $runningApplicationProbe.HasExited
    if (-not $runningApplicationClosed)
    {
        throw 'Prometheus.Desktop.exe remains running after the MSI major upgrade.'
    }
    Assert-UserDataPreserved

    if ($null -ne (Get-InstalledProductVersion -ProductCode $previousProductCode))
    {
        throw 'The previous MSI registration remains after the major upgrade.'
    }

    $installedUpgradeVersion = Get-InstalledProductVersion -ProductCode $upgradeProductCode
    if ($null -eq $installedUpgradeVersion)
    {
        throw 'The upgrade MSI registration is missing after the major upgrade.'
    }

    $installedExecutable = Join-Path $installDirectory 'Prometheus.Desktop.exe'
    if (-not (Test-Path -LiteralPath $installedExecutable))
    {
        throw 'The major upgrade did not preserve the custom installation directory.'
    }
    $installedExecutableVersion = (Get-Item -LiteralPath $installedExecutable).VersionInfo.ProductVersion.Split('+')[0]
    if ([Version]$installedExecutableVersion -ne $upgradeVersion)
    {
        throw 'The installed executable version does not match the upgrade MSI.'
    }

    if (Test-Path -LiteralPath $desktopShortcutPath)
    {
        throw 'The major upgrade did not preserve the disabled desktop shortcut option.'
    }

    if (-not (Test-Path -LiteralPath $startupShortcutPath))
    {
        throw 'The major upgrade did not preserve the enabled startup option.'
    }

    if (-not (Test-Path -LiteralPath $startMenuShortcutPath))
    {
        throw 'The Start menu shortcut is missing after the major upgrade.'
    }

    $settings = Get-ItemProperty -LiteralPath 'HKCU:\Software\Prometheus\Installer'
    if ($settings.DesktopShortcut -ne '0' -or $settings.StartWithWindows -ne '1')
    {
        throw 'The major upgrade did not preserve the installer option values.'
    }

    if ($settings.InstallFolder.TrimEnd('\') -ne $installDirectory.TrimEnd('\'))
    {
        throw 'The persisted installation directory does not match the upgraded directory.'
    }

    if ([Version]$installedUpgradeVersion -ne $upgradeVersion)
    {
        throw 'The registered product version does not match the upgrade MSI.'
    }

    $verificationSucceeded = $true
}
finally
{
    try
    {
        # Query both registrations so failed upgrades also clean up whichever product survived.
        foreach ($productCode in @($upgradeProductCode, $previousProductCode))
        {
            if ($null -ne (Get-InstalledProductVersion -ProductCode $productCode))
            {
                $uninstallExitCode = Invoke-MsiExec -Operation 'MSI uninstall' -Arguments @(
                    '/x', $productCode, '/qn', '/norestart', '/l*v', "`"$uninstallLog`"")
            }
        }
        if ($verificationSucceeded)
        {
            Assert-UserDataPreserved
            if (($null -ne (Get-InstalledProductVersion -ProductCode $previousProductCode)) -or
                ($null -ne (Get-InstalledProductVersion -ProductCode $upgradeProductCode)) -or
                (Test-Path -LiteralPath 'HKCU:\Software\Prometheus\Installer'))
            {
                throw 'An MSI product or installer registry setting remains after uninstall.'
            }
            if ((Test-Path -LiteralPath (Join-Path $installDirectory 'Prometheus.Desktop.exe')) -or
                @(Get-ChildItem -LiteralPath $installDirectory -Recurse -File -ErrorAction SilentlyContinue).Count -ne 0)
            {
                throw 'Application files remain after MSI uninstall.'
            }
            if ((Test-Path -LiteralPath $desktopShortcutPath) -or
                (Test-Path -LiteralPath $startupShortcutPath) -or
                (Test-Path -LiteralPath $startMenuShortcutPath))
            {
                throw 'Prometheus shortcuts remain after MSI uninstall.'
            }
            if (Test-Path -LiteralPath $smokeDirectory)
            {
                Remove-Item -LiteralPath $smokeDirectory -Recurse -Force
            }
        }
    }
    finally
    {
        if ($null -ne $runningApplicationProbe)
        {
            $runningApplicationProbe.Refresh()
            if (-not $runningApplicationProbe.HasExited)
            {
                Stop-Process -Id $runningApplicationProbe.Id -Force -ErrorAction SilentlyContinue
            }
            $runningApplicationProbe.Dispose()
        }
        Remove-Item -LiteralPath $sentinelPath -Force -ErrorAction SilentlyContinue
    }
}

[pscustomobject]@{
    PreviousVersion = $previousVersion
    UpgradeVersion = $upgradeVersion
    CustomInstallDirectoryPreserved = $true
    ShortcutOptionsPreserved = $true
    RunningApplicationClosed = $runningApplicationClosed
    UserDataPreserved = $true
    InstalledExecutableVersion = $installedExecutableVersion
    PreviousInstallExitCode = $previousInstallExitCode
    UpgradeInstallExitCode = $upgradeInstallExitCode
    UninstallExitCode = $uninstallExitCode
} | Format-List
