# This test writes ordinary first-run settings only on a fresh GitHub-hosted worker.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ManagerExe)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
  throw 'The ordinary startup test requires a disposable GitHub-hosted runner.'
}
$manager = (Resolve-Path -LiteralPath $ManagerExe).Path
$productVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($manager).ProductVersion
if ($productVersion -notmatch '^V\d+\.\d+\.\d+(\.[AB]\d+)?$') { throw 'The manager has no valid product version.' }
$expectedTitle = "codex dream skin · $productVersion"
$managerData = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CodexDreamSkin'
if (Test-Path -LiteralPath $managerData) { throw 'The ordinary startup test requires an unused manager profile.' }
$library = Join-Path $env:RUNNER_TEMP 'manager-smoke-library'
New-Item -ItemType Directory -Path $library,$managerData | Out-Null
@{
  LibraryPath = $library; StartWithWindows = $false; MinimizeToTrayOnClose = $false
  AutoCheckUpdates = $false; AutoDownloadUpdates = $false; AutoGenerateEnabled = $false
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $managerData 'manager-settings.json') -Encoding utf8
$start = [Diagnostics.ProcessStartInfo]::new($manager)
$start.UseShellExecute = $false
$process = [Diagnostics.Process]::Start($start)
$exitRequest = $null
try {
  $timer = [Diagnostics.Stopwatch]::StartNew()
  do {
    if ($process.HasExited) { throw "Manager exited before opening its main window: $($process.ExitCode)" }
    $process.Refresh()
    if ($process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle -ceq $expectedTitle -and $process.Responding) { break }
    if ($timer.Elapsed.TotalSeconds -gt 75) { throw "Could not confirm the responsive main window for $productVersion. Last title: '$($process.MainWindowTitle)'." }
    Start-Sleep -Milliseconds 250
  } while ($true)
  Write-Output "Ordinary startup opened the responsive main window in $($timer.ElapsedMilliseconds) ms."
  $stop = [Diagnostics.ProcessStartInfo]::new($manager)
  $stop.UseShellExecute = $false
  $stop.ArgumentList.Add('--request-exit')
  $stop.ArgumentList.Add($manager)
  $exitRequest = [Diagnostics.Process]::Start($stop)
  if (-not $exitRequest.WaitForExit(25000) -or $exitRequest.ExitCode -ne 0) { throw 'The normal exit request failed.' }
  if (-not $process.WaitForExit(15000) -or $process.ExitCode -ne 0) { throw 'The manager did not exit normally.' }
  Write-Output 'The original manager and its same-path exit request both returned 0.'
} finally {
  foreach ($child in @($exitRequest, $process)) {
    if ($null -ne $child) {
      try { if (-not $child.HasExited) { $child.Kill() } } finally { $child.Dispose() }
    }
  }
}
