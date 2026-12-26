[CmdletBinding()]
param(
  [Parameter(Mandatory=$true)][string]$SetupExe,
  [Parameter(Mandatory=$true)][string]$FixtureDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not [IO.Path]::IsPathRooted($SetupExe) -or -not [IO.Path]::IsPathRooted($FixtureDirectory)) { throw 'Absolute fixture paths are required.' }
$SetupExe = [IO.Path]::GetFullPath($SetupExe)
$FixtureDirectory = [IO.Path]::GetFullPath($FixtureDirectory)
if ($FixtureDirectory.Contains('"') -or (Test-Path -LiteralPath $FixtureDirectory)) { throw 'Use a new private test directory.' }
# Only the self-test branch is started. It injects fake registration and process
# control and renders its own detached visual tree, without opening any window.
$run = Start-Process -FilePath $SetupExe -ArgumentList @('--self-test',('"' + $FixtureDirectory + '"')) -WindowStyle Hidden -PassThru
try {
  if (-not $run.WaitForExit(120000)) { throw 'Installer self-test timed out; no process was force-terminated.' }
  if ($run.ExitCode -ne 0) {
    $journal = Join-Path $FixtureDirectory 'setup-self-test.log'
    # CI discards the staging directory even on failure. Keep only bounded
    # diagnostics from the private test fixture on the hosted runner.
    if ($env:GITHUB_ACTIONS -eq 'true' -and (Test-Path -LiteralPath $journal -PathType Leaf)) {
      Get-Content -LiteralPath $journal -Encoding UTF8 -Tail 16 | ForEach-Object {
        $line = $_.Replace($FixtureDirectory, '<fixture>')
        Write-Host ('Setup test | ' + $line.Substring(0, [Math]::Min(480, $line.Length)))
      }
    }
    throw "Installer self-test failed. Inspect $journal"
  }
} finally { $run.Dispose() }
$log = Join-Path $FixtureDirectory 'setup-self-test.log'
if (-not (Test-Path -LiteralPath $log) -or -not (Select-String -LiteralPath $log -SimpleMatch 'PASS all isolated installer checks complete' -Quiet)) { throw 'Installer checks did not complete.' }
foreach ($name in @('setup-install.png','setup-uninstall.png')) {
  if (-not (Test-Path -LiteralPath (Join-Path $FixtureDirectory $name))) { throw 'Installer visual fixture is missing.' }
}
. (Join-Path $PSScriptRoot '..\installer\release-artifacts.ps1')
$artifactNames = @('manager.exe','setup.exe','SHA256SUMS.txt','build-inputs.json')
foreach ($scenario in @('complete','collision')) {
  $artifactStage = Join-Path $FixtureDirectory "artifacts-$scenario-stage"
  $artifactOutput = Join-Path $FixtureDirectory "artifacts-$scenario-output"
  New-Item -ItemType Directory -Path $artifactStage,$artifactOutput | Out-Null
  foreach ($name in $artifactNames) { [IO.File]::WriteAllText((Join-Path $artifactStage $name),"fixture-$name") }
  if ($scenario -eq 'collision') { [IO.File]::WriteAllText((Join-Path $artifactOutput 'SHA256SUMS.txt'),'preserve-existing-checksums') }
  $failed = $false
  try { Publish-LocalReleaseArtifacts -StageDirectory $artifactStage -OutputDirectory $artifactOutput -Names $artifactNames }
  catch { $failed = $true }
  if ($scenario -eq 'complete') {
    if ($failed -or @(Get-ChildItem -LiteralPath $artifactOutput -File).Count -ne 4) { throw 'Complete artifact publication failed.' }
  } else {
    if (-not $failed -or @(Get-ChildItem -LiteralPath $artifactOutput -File).Count -ne 1 -or (Get-Content -LiteralPath (Join-Path $artifactOutput 'SHA256SUMS.txt') -Raw) -ne 'preserve-existing-checksums') { throw 'Partial artifact rollback overwrote existing output or retained partial assets.' }
  }
  Add-Content -LiteralPath $log -Value "PASS release artifact transaction: $scenario"
}
Get-Content -LiteralPath $log
$invalidOutput = Join-Path $FixtureDirectory 'headless-invalid-stdout.json'
$invalidError = Join-Path $FixtureDirectory 'headless-invalid-stderr.json'
$invalid = Start-Process -FilePath $SetupExe -ArgumentList @('--install-to','relative-path-is-not-allowed') -WindowStyle Hidden -PassThru -Wait -RedirectStandardOutput $invalidOutput -RedirectStandardError $invalidError
try {
  $receipt = Get-Content -LiteralPath $invalidError -Raw | ConvertFrom-Json
  if ($invalid.ExitCode -ne 2 -or $receipt.ok -or $receipt.category -ne 'invalid-arguments' -or (Get-Item -LiteralPath $invalidOutput).Length -ne 0) { throw 'Real headless error branch did not return a limited JSON error.' }
} finally { $invalid.Dispose() }
Add-Content -LiteralPath $log -Value 'PASS actual WinExe headless invalid argument branch / JSON stderr / no GUI'

# Run the actual cleanup script against fake runner files only. A nonexistent
# PID makes this independent of every real application and current session.
$cleanupSource = Join-Path $PSScriptRoot '..\app\CodexDreamSkin.Setup\cleanup-runner.ps1'
$powershell = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
foreach ($scenario in @('clean','unknown-file','changed-file')) {
  $folder = Join-Path $FixtureDirectory ('.codex-dream-skin-uninstall-runner-' + [Guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Path $folder | Out-Null
  $runner = Join-Path $folder 'codex-dream-skin.cleanup.exe'
  $ticket = Join-Path $folder 'uninstall-ticket.json'
  $script = Join-Path $folder 'cleanup-runner.ps1'
  [IO.File]::WriteAllText($runner,'fixture-not-an-executable')
  [IO.File]::WriteAllText($ticket,'fixture-ticket')
  [IO.File]::Copy($cleanupSource,$script)
  $runnerHash = (Get-FileHash -LiteralPath $runner -Algorithm SHA256).Hash.ToLowerInvariant()
  $ticketHash = (Get-FileHash -LiteralPath $ticket -Algorithm SHA256).Hash.ToLowerInvariant()
  $scriptHash = (Get-FileHash -LiteralPath $script -Algorithm SHA256).Hash.ToLowerInvariant()
  $sentinel = Join-Path $folder 'user-do-not-remove.txt'
  if ($scenario -eq 'unknown-file') { [IO.File]::WriteAllText($sentinel,'preserve-unknown') }
  if ($scenario -eq 'changed-file') { [IO.File]::AppendAllText($runner,'changed') }
  $arguments = @('-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','RemoteSigned','-File',('"' + $script + '"'),
    '-RunnerDirectory',('"' + $folder + '"'),'-RunnerSha256',$runnerHash,'-TicketSha256',$ticketHash,
    '-ScriptSha256',$scriptHash,'-WaitingPid','2147483647','-WaitingStartTicks','0')
  $cleanup = Start-Process -FilePath $powershell -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait
  try {
    if (-not $cleanup.WaitForExit(15000)) { throw 'Private cleanup test timed out.' }
    if ($scenario -eq 'changed-file') {
      if ($cleanup.ExitCode -eq 0 -or -not (Test-Path -LiteralPath $runner) -or -not (Test-Path -LiteralPath $ticket)) { throw 'Cleanup accepted changed files.' }
    } else {
      if ($cleanup.ExitCode -ne 0 -or (Test-Path -LiteralPath $runner) -or (Test-Path -LiteralPath $ticket) -or (Test-Path -LiteralPath $script)) { throw 'Cleanup did not remove only its runner files.' }
      if ($scenario -eq 'clean' -and (Test-Path -LiteralPath $folder)) { throw 'Empty runner directory was not cleaned.' }
      if ($scenario -eq 'unknown-file' -and (Get-Content -LiteralPath $sentinel -Raw) -ne 'preserve-unknown') { throw 'Cleanup altered an unrelated file.' }
    }
  } finally { $cleanup.Dispose() }
  $line = "PASS temporary uninstall cleanup: $scenario"
  Add-Content -LiteralPath $log -Value $line
  Write-Output $line
}
