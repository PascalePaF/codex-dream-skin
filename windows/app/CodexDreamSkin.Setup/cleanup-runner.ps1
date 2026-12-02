[CmdletBinding()]
param(
  [Parameter(Mandatory=$true)][string]$RunnerDirectory,
  [Parameter(Mandatory=$true)][ValidatePattern('^[a-f0-9]{64}$')][string]$RunnerSha256,
  [Parameter(Mandatory=$true)][ValidatePattern('^[a-f0-9]{64}$')][string]$TicketSha256,
  [Parameter(Mandatory=$true)][ValidatePattern('^[a-f0-9]{64}$')][string]$ScriptSha256,
  [Parameter(Mandatory=$true)][int]$WaitingPid,
  [Parameter(Mandatory=$true)][long]$WaitingStartTicks
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
function Get-CheckedDigest([string]$Path) {
  $stream = [IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
  $algorithm = [Security.Cryptography.SHA256]::Create()
  try { return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-','').ToLowerInvariant() }
  finally { $algorithm.Dispose(); $stream.Dispose() }
}
function Assert-SafePath([string]$Path) {
  $cursor = [IO.Path]::GetFullPath($Path)
  while ($cursor) {
    if (Test-Path -LiteralPath $cursor) {
      if (((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Refusing reparse path.' }
    }
    $cursor = [IO.Path]::GetDirectoryName($cursor)
  }
}
$folder = [IO.Path]::GetFullPath($RunnerDirectory).TrimEnd('\')
if ([IO.Path]::GetFileName($folder) -notmatch '^\.codex-dream-skin-uninstall-runner-[a-f0-9]{32}$') { throw 'Invalid cleanup directory.' }
if (-not [string]::Equals([IO.Path]::GetFullPath($PSCommandPath), (Join-Path $folder 'cleanup-runner.ps1'), [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected cleanup location.' }
Assert-SafePath $folder
$deadline = [DateTime]::UtcNow.AddSeconds(60)
do {
  $alive = $false
  $process = Get-Process -Id $WaitingPid -ErrorAction SilentlyContinue
  if ($null -ne $process) {
    try { $alive = $process.StartTime.ToUniversalTime().Ticks -eq $WaitingStartTicks } finally { $process.Dispose() }
  }
  if (-not $alive) { break }
  if ([DateTime]::UtcNow -ge $deadline) { exit 2 }
  Start-Sleep -Milliseconds 200
} while ($true)
$owned = @(
  @{ Name='codex-dream-skin.cleanup.exe'; Hash=$RunnerSha256 },
  @{ Name='uninstall-ticket.json'; Hash=$TicketSha256 },
  @{ Name='cleanup-runner.ps1'; Hash=$ScriptSha256 }
)
foreach ($entry in $owned) {
  $path = Join-Path $folder $entry.Name
  Assert-SafePath $path
  if (-not [string]::Equals((Get-CheckedDigest $path), $entry.Hash, [StringComparison]::OrdinalIgnoreCase)) { throw 'Cleanup file changed.' }
}
foreach ($entry in $owned) {
  $path = Join-Path $folder $entry.Name
  Assert-SafePath $path
  Remove-Item -LiteralPath $path -Force
}
Assert-SafePath $folder
if (@(Get-ChildItem -LiteralPath $folder -Force).Count -eq 0) { Remove-Item -LiteralPath $folder -Force }
