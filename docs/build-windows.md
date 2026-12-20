# Windows custom edition build and release

The Windows x64 manager is a self-contained .NET 8 WPF application. The root VERSION is the product version. The compatibility engine stays at 1.8.8.

## Local packages

From a clean Git checkout, use PowerShell 7.2 or later, Git, and the exact SDK in `tools/windows-release-inputs.json`. The script checks the pinned Node archive, its executable and its license.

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

## Release

1. Review source, licenses, local-data exclusions and diff. Update VERSION, CUSTOM_CHANGELOG.md and both language release notes.
2. Commit the final source; build the exact committed files. Run manager, Setup, regression and antivirus checks.
3. Create an immutable product tag and upload the versioned Setup plus SHA256SUMS.txt. Never overwrite a public tag or release with different binaries.
4. Verify the release is public and the downloaded asset hashes match.
5. The GitHub workflow is read-only CI and retains tested artifacts. Publishing is explicit; it does not run upstream macOS/CDP release automation.

The initial public repository is a reviewed source snapshot. Local customization Git history stays local; attribution and the custom version changelog are retained. The original workflows are stored as non-executable references under docs/upstream/workflows.
