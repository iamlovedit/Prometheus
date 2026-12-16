# File incremental updates implementation plan

**Goal:** User-triggered file delta updates for portable installs, full ZIP fallback, and installer-safe online MSI upgrades.

**Architecture:** A complete target manifest defines the resulting directory. Delta archives contain changed files; unchanged local files are hash verified before copying to staging. The external updater rechecks and commits staging, rolling back on failed health. MSI-owned installs run a verified new MSI instead of replacing Windows Installer-owned files.

**Spec:** specs/automatic-updates.md, user approved 2026-10-08.

**Constraints:** stable, win-x64, GitHub only, no client secrets/startup downloads, explicit restart, preserve user data, distinguish timeout/cancellation.

## Tasks

- [x] 1. Protocol/builder: UpdateFileManifest, UpdateDeltaManifest, safe archive building/materialization. Tests: round trip add/change/remove/reuse, unsafe paths, missing/corrupt base.
- [x] 2. Service/updater: choose smaller matching delta, SHA-256/size verification, pre-stage, full fallback, resumable identity includes hash; UpdateApplyPlan prepared-root metadata; independent staging verification and installation mutual exclusion.
- [x] 3. Settings: check/download/restart actions, cancellation, visible localized errors/progress/type; ApplicationExitRequestedEvent only after successful InstallAsync. Update presentation tests.
- [x] 4. Releases: CLI builder; release.yml creates manifest/full package and verified previous-stable delta, validates reconstructed equivalence, uploads delta/checksum, forces stable Release flags.
- [x] 5. MSI compatibility: matching HKCU install path detection, download verified MSI, execute Major Upgrade; keep ZIP updater away from MSI-owned directories. Upgrade smoke checks added to CI.
- [x] 6. Verify: Release build/test; CLI sample/real package reconstruction; installer build; language key parity; independent review and diff check. Actual MSI smoke execution deferred to clean CI account.

## Decisions

- MSI requires full installer upgrade to preserve Windows Installer ownership. A future unified delta layout requires migration; raw ZIP updates must not bypass MSI ownership.
- Legacy full ZIP without a manifest remains compatible; newly generated ZIP requires complete target manifest.
- Work in branch codex/file-incremental-updates in the authorized shared workspace. No remote publish/push.

## Validation (2026-10-08)

- Release solution build: 0 errors; 27 existing warnings.
- Release solution tests: 91 update tests and 384 module tests passed (475 total), including changed-hash, ignored/rejected Range, and invalid Range resume cases.
- Multi-file self-contained desktop and NativeAOT updater published successfully as validation version 1.0.10.
- Full ZIP: 71,146,163 bytes; delta from cached 1.0.1 publish: 66,970,560 bytes. CLI reconstruction/inventory/hash comparison against the actual full ZIP passed. Runtime changes in this older baseline account for most of the delta size.
- MSI 1.0.10 build: 0 errors, 0 warnings. Upgrade script parses and correctly rejects the existing local desktop; installer execution is reserved for a clean CI account.
- 645 language keys match; settings XAML parses. Changed C# whitespace formatted and diff checked.
- Independent review found cancellation retention, streaming timeouts, data-directory overlap, archive inventory, error-message and MSI result-handling issues; fixes have focused regressions. No production release or GitHub end-to-end run performed.
