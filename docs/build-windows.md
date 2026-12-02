# Windows custom edition: build and release

The custom manager is .NET 8 / WPF, self-contained Windows x64. Use the .NET 8 SDK, trusted Node.js 22+ executable and the matching Node LICENSE. Git, PowerShell and the SDK must already be installed. Product version comes from root VERSION; 1.8.8 remains the embedded compatibility-engine version.

## Build

From the repository root, choose your own absolute paths. Keep build caches and outputs outside user media and settings directories.

```powershell
$nodeExe = (Get-Command node.exe).Source
$nodeVersion = (& $nodeExe --version).Trim()
$buildRoot = 'D:\EnglishDownloadInstallPath\codex-dream-skin-build'
New-Item -ItemType Directory -Path $buildRoot -Force | Out-Null
$nodeLicense = Join-Path $buildRoot 'NODE-LICENSE.txt'
Invoke-WebRequest "https://raw.githubusercontent.com/nodejs/node/$nodeVersion/LICENSE" -OutFile $nodeLicense
$managerOutput = Join-Path $buildRoot 'manager'
dotnet publish windows/app/CodexDreamSkin.Manager/CodexDreamSkin.Manager.csproj -c Release -r win-x64 -o $managerOutput "-p:NodeExe=$nodeExe" "-p:NodeLicense=$nodeLicense"
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
$managerExe = Join-Path $managerOutput 'CodexDreamSkinManager.exe'
$test = Start-Process $managerExe -ArgumentList '--self-test' -WindowStyle Hidden -Wait -PassThru
if ($test.ExitCode -ne 0) { throw 'Self-test failed' }
./windows/installer/build-local-release.ps1 -ManagerExe $managerExe -OutputDirectory (Join-Path $buildRoot 'setup') -WorkingDirectory (Join-Path $buildRoot 'setup-work')
```

The custom Setup embeds the already-built manager, brand assets and license, then runs tests in private fixture directories. It does not use the legacy Inno/bootstrap installation flow. Do not pass -SkipSelfTests when preparing a release.

For an automated current-user install, Setup accepts `--install-to <absolute-root>`. It uses the same mutex, verification, rollback and data-preservation rules as the graphical flow, emits one JSON result, and does not launch the manager automatically. Exit codes are 0 for success, 1 for installation failure, 2 for invalid arguments and 3 for another active installation. There is no silent-uninstall option.

Migrating an installation predating the new manifest requires the reviewed old manager SHA-256 in the builder's `-LegacyManagerSha256` allowlist. Unknown nonempty directories are rejected. The A8 release allowlists the verified custom A7 manager only; it does not authorize arbitrary upstream installations.

## Validation

Run windows/tests/run-tests.ps1 in Windows PowerShell 5.1. Run the portable Node tests in windows/tests and tools. Manager --self-test covers state, presentation, image processing, preview contracts, offscreen UI and branding. Setup --self-test accepts a fresh absolute private fixture directory and must not target an installation.

Native wallpaper and crash-recovery diagnostics require an interactive Windows desktop. They are separate from CI; do not run them against somebody's official client without authorization. User screenshots and runtime logs stay local.

A9 manager self-tests keep automatic monitoring disabled and exercise the queue with private files, an injected clock and fake processing; they must not start Wallpaper Engine or capture the user's desktop. Dedicated scene diagnostics use only newly created, identity-verified temporary render windows. `--a9-capture-self-test <private-absolute-output>` exercises an owned GPU fixture; `--a9-render-scene <scene.pkg> <private-absolute-output> [cancel-after-ms]` renders one downloaded scene. Evidence and generated media are local-only and must never enter a source commit or release asset.

`--a9-video-codec-self-test <private-absolute-output>` verifies system H.264 encode/decode using synthetic images; it never starts Wallpaper Engine. `--a9-render-video <scene.pkg> <private-absolute-output> <seconds> [cancel-after-ms]` verifies a real scene recording, including decoded dimensions, duration, motion, a silent track layout, output reuse and recording wall-clock timing. Low source playback rates repeat the most recent captured frame rather than speeding up the animation. The final product recording canvas is always landscape or portrait 4K.

## Release

1. Review source, licenses, local-data exclusions and diff. Update VERSION, CUSTOM_CHANGELOG.md and both language release notes.
2. Commit the final source; build the exact committed files. Run manager, Setup, regression and antivirus checks.
3. Create an immutable product tag and upload the versioned Setup plus SHA256SUMS.txt. Never overwrite a public tag or release with different binaries.
4. Verify the release is public and the downloaded asset hashes match.
5. The GitHub workflow is read-only CI and retains tested artifacts. Publishing is explicit; it does not run upstream macOS/CDP release automation.

The initial public repository is a reviewed source snapshot. Local customization Git history stays local; attribution and the custom version changelog are retained. The original workflows are stored as non-executable references under docs/upstream/workflows.
