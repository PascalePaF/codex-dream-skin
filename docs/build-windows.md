# Windows custom edition build and release

The Windows x64 manager is a self-contained .NET 8 WPF application. The root VERSION is the product version. The compatibility engine stays at 1.8.8.

## Local packages

From a clean Git checkout, use PowerShell 7.2 or later and Git. The build reuses the Microsoft SDK archive pinned in `tools/windows-release-inputs.json` and checks its SHA-512 on every extraction. The SDK runs in a private temporary directory so a system runtime update cannot change the compiler host. The script also checks the pinned Node archive, its executable and its license.

```powershell
pwsh -NoProfile -File tools/build-windows-local.ps1
```

The default storage root is `D:\EnglishDownloadInstallPath\Codex-Dynamic-Skin`. Use `-StorageRoot` for a different dedicated local directory. Shared packages and tools live under `BuildCache`. The build disables automatic .NET global tools PATH updates for its subprocesses. A single lock serializes builds under that root. The manager and Setup use the same Git export. Normal completion and handled failures remove only the scratch directory leased by this invocation. A terminated process can leave unclaimed work for manual inspection. Never recursively delete the storage root.

Each verified set in `Versions\LocalBuilds\<commit>` contains the manager, Setup, checksums, build inputs and a local receipt. The command verifies and reuses a matching set. Use `-Recheck` for a fresh build and byte comparison. Keep the current package and the most recent other set by default. `-Keep` allows 2 through 10. Installed versions, modified sets, unknown files and commits without a local branch or tag are protected from expiration. Manual packages and signing materials stay outside this store. Use Git commits and tags for source history. The command never installs, launches, signs, uploads or publishes a build.

Identical packages from different commits share one retention slot. Use `-RunTests` for a fresh build with the Node suite, payload validation and Windows script regressions in the same private scratch area. The command also compares the new files against any existing package for the commit. Use Node.js 22 or later for these additional tests.

Run `pwsh -NoProfile -File tools/test-build-storage.ps1` to check stage ownership, failure cleanup and retention. The lower-level manager builder discards its export by default. CI uses `-KeepBuildInputs` while the matching Setup still needs it.

The custom Setup embeds the already-built manager, brand assets and license, then runs tests in private fixture directories. It does not use the legacy Inno/bootstrap installation flow. Do not pass -SkipSelfTests when preparing a release.

For an automated current-user install, Setup accepts `--install-to <absolute-root>`. It uses the same mutex, verification, rollback and data-preservation rules as the graphical flow, emits one JSON result, and does not launch the manager automatically. Exit codes are 0 for success, 1 for installation failure, 2 for invalid arguments and 3 for another active installation. There is no silent-uninstall option.

Migrating an installation predating the new manifest requires the reviewed old manager SHA-256 in the builder's `-LegacyManagerSha256` allowlist. Unknown nonempty directories are rejected. The A8 release allowlists the verified custom A7 manager only; it does not authorize arbitrary upstream installations.

## Validation

Run windows/tests/run-tests.ps1 in Windows PowerShell 5.1. Run the portable Node tests in windows/tests and tools. Manager --self-test covers state, presentation, image processing, preview contracts, offscreen UI and branding. Setup --self-test accepts a fresh absolute private fixture directory and must not target an installation.

Native wallpaper and crash-recovery diagnostics require an interactive Windows desktop. They are separate from CI; do not run them against somebody's official client without authorization. User screenshots and runtime logs stay local.

A12 `--self-test` covers persistent nonmodal import queues, combined library filters and bulk edits, per-wallpaper display modes, actual offscreen shader pixels, cache protection and maintenance, power/idle/fullscreen scheduling, and mocked GitHub update downloads and handoff. It must not call GitHub, start Wallpaper Engine, delete real user cache, or replace an installed manager. Setup tests include the update command's validation and rollback using private fixtures.

A13 additionally checks real private Steam sharing locks and consistent manifest snapshots, recovery of persisted errors without regenerating valid output, and isolation from unresolved failures. Settings-index tests render the real WPF page at compact/high-DPI sizes, check navigation and numeric edits, and preserve wallpaper drafts. Thumbnail tests cover bounded workers/cache, source invalidation, complete image edges and warm reuse across scrolling, filtering and group changes. These tests use private fixtures, no desktop input or real Steam mutation.

A14 tests the manager's four palettes, protected favorites, the filter toolbar and wallpaper-name copying with an isolated clipboard callback. Group playback uses a controllable timer to exercise the 30-second and seven-day boundaries and changes to the active library. Parameter tests distinguish a successful manual Apply from a pending edit, a cancelled application and a scheduled change. Workshop fixtures cover offline and running-engine states, stable card identity and the reuse of existing still and video outputs. Run the synthetic H.264 diagnostic below to verify the system codec on the deployment machine.

For the Web recording smoke test, use a private self-contained HTML animation with a marker in each corner. Decode the resulting clip, check the four markers and compare frames at two different times. Check the saved cover against the original cover's first frame at its original pixel dimensions. For large video projects, exercise both a 4K video and a 1080-line video with decoder padding. Check the direct Steam path and the absence of a second large movie in the manager cache. Keep fixture files, captured frames and local Workshop metadata out of the public source and release.

`--a12-native-opacity-self-test <private-absolute-output>` creates its own identity-verified fixture window, checks 0/60/99/100 reveal and normal/crash recovery, and records a local receipt. It never targets the official client. Keep this diagnostic separate from the ordinary self-test and run it against the exact final executable when changing opacity or guard behavior.

The built-in updater downloads only versioned stable Setup assets from PascalePaF/codex-dream-skin, checks the GitHub digest against SHA256SUMS and downloaded bytes, then passes an installation-bound ticket to the verified Setup using `--update-from`. This is an internal handoff, not a general installation path override. Automatic installation requires an idle manager, a verified existing manifest, persisted settings and a matching newer product version. Downloads and receipts live under the installation's Updates directory; the official client is never shut down.

A9 manager self-tests keep automatic monitoring disabled and exercise the queue with private files, an injected clock and fake processing; they must not start Wallpaper Engine or capture the user's desktop. Dedicated scene diagnostics use only newly created, identity-verified temporary render windows. `--a9-capture-self-test <private-absolute-output>` exercises an owned GPU fixture; `--a9-render-scene <scene.pkg> <private-absolute-output> [cancel-after-ms]` renders one downloaded scene. Evidence and generated media are local-only and must never enter a source commit or release asset.

`--a9-video-codec-self-test <private-absolute-output>` verifies system H.264 encode/decode using synthetic images; it never starts Wallpaper Engine. `--a9-render-video <scene.pkg> <private-absolute-output> <seconds> [cancel-after-ms]` verifies a real scene recording, including decoded dimensions, duration, motion, a silent track layout, output reuse and recording wall-clock timing. Low source playback rates repeat the most recent captured frame rather than speeding up the animation. The final product recording canvas is always landscape or portrait 4K.

## Local builds after external review

When a workstation requires review before execution, scan the committed build inputs first. Push the reviewed source to main without a product tag. Wait for the Windows job and verify its commit and artifact digest. Have both executables in the tested artifact reviewed. Use the two SHA-256 values from the completed reviews.

```powershell
pwsh -NoProfile -File tools/build-windows-local.ps1 -ReviewedManagerSha256 $managerHash -ReviewedSetupSha256 $setupHash
```

This mode checks both files before Setup self-tests, when accepting the package and when reusing a cached build. It does not upload files or validate a scanner's verdict. Run the full manager tests on the isolated Windows worker. The local `-RunTests` option is intentionally separate because it can start additional executables. Stop on any mismatch. Once both builds agree and all tests pass, push the new product tag for the tested commit and use the resume flow below.

## Release

Finish each Windows product version by publishing its source, tag and installer together. Review every outgoing commit, licensing and local-data exclusions. Update VERSION, CUSTOM_CHANGELOG.md and both release notes. Commit the reviewed changes. Use the build prerequisites above, a GitHub CLI login with repository write access and the HTTPS origin for this project. Fetch main before the review.

```powershell
$version = (Get-Content VERSION -Raw).Trim()
pwsh -NoProfile -File tools/publish-windows-release.ps1 -Version $version -Publish
```

1. The command checks version ordering, release notes and engine versions. It builds from a clean Git commit, runs local regression and Setup tests, then pushes main and the product tag atomically without force.
2. It waits for the successful Windows push run for that exact commit. CI remains read-only. The command compares the tested manager, Setup, SHA-256 list and build receipt with the independent local build. Only the two executables and SHA256SUMS.txt go into the GitHub draft.
3. Before publishing, it checks the remote refs and the names, sizes and GitHub digests of all three draft assets. It verifies the public latest release and the download endpoints after publishing. Return the installer, release and test links. A documentation or tooling change alone does not need another product release.

For sequential releases, add `-WaitForRelease <previous-tag>` to a new `-Publish` run. Local tests can overlap the preceding CI run. The next push waits for that exact tag, commit and three published assets on the preceding main commit. Keep the previous local package available for digest comparison. A timeout leaves the new build local.

After installing the verified Setup, run `pwsh -NoProfile -File tools/verify-windows-install.ps1 -Version (Get-Content VERSION -Raw).Trim()`. For non-default paths, specify `-StorageRoot` and `-InstallRoot`. The read-only check compares the tag, local package, published release metadata and installed manager and Setup. It verifies all four installed files against the installation manifest. Settings → Software Update shows the first 12 characters of the verified manager SHA-256, with the full value on hover. Portable copies have no installation record.

If the push succeeded but a later step stopped, inspect the run and any draft first. From the same tagged commit with the same local package, use `-Resume` alone to check the CI artifact without writing to GitHub. Use `-Resume -Publish` to continue. The command only fills missing draft assets and never overwrites a tag or published asset. A conflicting draft, failed tests or an expired artifact requires investigation. Use a new version for source fixes. The existing workflow retains artifacts for seven days.

Fetch main before resuming. A short linear advance affecting only the two READMEs, AGENTS.md or Markdown under docs is allowed on resume. Each intervening commit is checked. Merges, product and build changes require review. The original tag and exact successful CI commit are always required. Every public asset is streamed back for size and digest verification without keeping an extra installer.

If a previous download is available, `-ArtifactArchive` accepts the absolute path of the original CI ZIP. Its size and SHA-256 must match the live artifact for that same run. Run `pwsh -NoProfile -File tools/test-release-checks.ps1` to test the release guards offline. The normal local build command never publishes.

The initial public repository is a reviewed source snapshot. Local customization Git history stays local; attribution and the custom version changelog are retained. The original workflows are stored as non-executable references under docs/upstream/workflows.
