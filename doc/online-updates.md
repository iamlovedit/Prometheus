# Online update releases

Publish a stable `v<major>.<minor>.<patch>` tag with a matching nonempty CHANGELOG.md section. CI injects this version, publishes the multi-file self-contained win-x64 desktop and updater, and creates a manifest-bearing full ZIP with SHA-256 checksum. MSI gets its own checksum and retains the install/uninstall smoke tests.

The first release supporting this protocol must be installed manually by old clients. Portable installs then use file-level incremental ZIP updates with full ZIP fallback. Windows Installer installations use the complete MSI Major Upgrade instead.

Before building MSI, CI selects the highest stable semantic version strictly below the target (ignoring drafts, prereleases, invalid tags and the target itself on reruns). It downloads that release's full ZIP and checksum, verifies size, SHA-256 and any GitHub digest, reconstructs the target from the delta and verifies its complete file inventory against both the publish directory and actual full ZIP. A delta is released only when strictly smaller than the full ZIP. No older stable release means full-only success; a selected baseline with missing or invalid assets fails the release and requires operator correction.

Run packaging locally with the .NET 10 SDK:

```powershell
dotnet run --project src/Prometheus.ReleaseTool -c Release -- full --source artifacts/desktop --version 1.2.3 --output release-output/Prometheus-1.2.3-win-x64.zip
dotnet run --project src/Prometheus.ReleaseTool -c Release -- delta --base-zip previous.zip --base-version 1.2.2 --source artifacts/desktop --version 1.2.3 --output release-output/Prometheus-1.2.2-to-1.2.3-win-x64.delta.zip --full-zip release-output/Prometheus-1.2.3-win-x64.zip
```

Outputs must be outside the source directory and must not already exist. The full command writes `prometheus-manifest.json` into the publish directory; create the full ZIP before building MSI. The delta command uses and removes its own unique temporary directory. Packages contain application files only, never user data, logs, credentials or League Client tokens. GitHub authentication is limited to release CI steps, never shipped to clients.

CI also requires the selected previous stable release's MSI. Its size and every available SHA-256 source (matching `.sha256` and GitHub digest) are verified; at least one valid SHA-256 source is mandatory. Missing MSI, missing integrity evidence, download failure or any mismatch fails the release. After building and smoke-testing the new MSI, `Test-MsiUpgrade.ps1` validates Major Upgrade from that verified previous installer. Only the first stable release skips this upgrade check.

The upgrade test requires a clean user account and checks running-process closure, installed executable and registry versions, custom install directory and shortcut options, uninstall cleanup, and preservation of a user-data sentinel. Run it in CI or an isolated Windows account; it intentionally rejects an existing installation or running desktop process.

Reruns synchronize release assets, title and changelog-derived notes and force a published stable release. After uploading the expected assets, they remove obsolete delta ZIP/checksum assets targeting this version, including when the current run emits no delta. Release lookup and baseline download failures fail explicitly rather than treating a failed network request as an absent release. Existing master changelog synchronization remains in the separate changelog workflow. A CI run is still required to verify GitHub integration and MSI behavior; local synthetic package checks do not replace the Windows installer smoke tests.
