# A terminated process can report exit code zero. Require the complete journal
# written by ManagerSelfTestSession, including the final probe and cleanup.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$JournalPath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$lines = @(Get-Content -LiteralPath $JournalPath -Encoding UTF8)
if ($lines.Count % 2 -ne 0) { throw 'Manager self-test stopped during a check.' }
$passed = for ($i = 0; $i -lt $lines.Count; $i += 2) {
  $begin = $lines[$i] -split "\t"
  $end = $lines[$i + 1] -split "\t"
  if ($begin.Count -ne 3 -or $end.Count -ne 3 -or $begin[1] -cne 'START' -or $end[1] -cne 'PASS' -or
      [string]::IsNullOrWhiteSpace($begin[2]) -or $begin[2] -cne $end[2]) {
    throw "Incomplete or failed manager self-test at journal line $($i + 1)."
  }
  $begin[2]
}
$checks = @($passed)
if ($checks.Count -lt 80 -or $checks[0] -cne 'Extract and validate private runtime' -or
    $checks[-2] -cne 'RunnerReturnsAfterParentExit' -or $checks[-1] -cne 'Remove test runtime') {
  throw "Incomplete manager self-test journal ($($checks.Count) paired checks)."
}
foreach ($required in 'ManagerWallpaperHealthSelfTest', 'ManagerPlaybackHandoffSelfTest',
         'ManagerPlaybackStabilitySelfTest',
         'ManagerA14PlaylistSelfTest', 'ManagerA15PlaylistSelfTest', 'ManagerPlaylistOrderSelfTest') {
  if ($checks -cnotcontains $required) { throw "Required manager check missing: $required" }
}
Write-Host "Verified $($checks.Count) completed manager checks."
