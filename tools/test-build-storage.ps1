#requires -Version 7.2
[CmdletBinding()]
param([string]$Parent = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\build-storage.ps1"
. "$PSScriptRoot\local-packages.ps1"

function Assert-BuildTest($Ok, [string]$Message) {
  if (!$Ok) { throw $Message }
  Write-Output "PASS $Message"
}

function New-PackageFixture([string]$Store, [string]$Id, [int]$Number) {
  $folder = Join-Path $Store $Id
  $null = [IO.Directory]::CreateDirectory($folder)
  $version = "V1.0.0.A$Number"
  $manager = "codex-dream-skin-$version-win-x64.exe"
  $setup = "codex-dream-skin-setup-$version-win-x64.exe"
  $files = [ordered]@{}
  $sums = foreach ($name in $manager, $setup) {
    [IO.File]::WriteAllText("$folder\$name", "fixture $name")
    $files[$name] = (Get-FileHash -LiteralPath "$folder\$name").Hash.ToLowerInvariant()
    "$($files[$name])  $name"
  }
  $sums | Set-Content -LiteralPath "$folder\SHA256SUMS.txt"
  @{Version=$version; SelfTestsPassed=$true; Inputs=@{ManagerSha256=$files[$manager]}} |
    ConvertTo-Json | Set-Content -LiteralPath "$folder\build-inputs.json"
  foreach ($name in 'SHA256SUMS.txt','build-inputs.json') {
    $files[$name] = (Get-FileHash -LiteralPath "$folder\$name").Hash.ToLowerInvariant()
  }
  @{schema='dream-skin/local-package/v1'; version=$version; commit=$Id; files=$files} |
    ConvertTo-Json | Set-Content -LiteralPath "$folder\local-build.json"
  [IO.File]::SetCreationTimeUtc("$folder\local-build.json", [datetime]::UtcNow.Date.AddMinutes($Number))
}

$test = New-SkinBuildStage $Parent
try {
  $root = $test.Path
  $peer = Join-Path $root 'other'
  $null = [IO.Directory]::CreateDirectory($peer)
  $unrelated = Join-Path $peer 'keep.txt'
  [IO.File]::WriteAllText($unrelated,'keep me')
  $scratch = New-SkinBuildStage $root
  [IO.File]::WriteAllText("$($scratch.Path)\temporary.txt",'temporary')
  $empty = [IO.Directory]::CreateDirectory("$($scratch.Path)\ab01cd23.snk")
  Assert-BuildTest (!(Test-SkinProtectedStageItem $empty)) 'A random empty SDK directory can be reclaimed'
  $keyName = [IO.FileInfo]::new("$($scratch.Path)\ab09cd57.snk")
  Assert-BuildTest (Test-SkinProtectedStageItem $keyName) 'A key file is always protected'
  $extra = Join-Path $empty.FullName 'keep.txt'
  [IO.File]::WriteAllText($extra,'test')
  Assert-BuildTest (Test-SkinProtectedStageItem $empty) 'A nonempty directory with a protected name is preserved'
  [IO.File]::Delete($extra)
  Clear-SkinBuildStage $scratch
  Assert-BuildTest (!(Test-Path -LiteralPath $scratch.Path) -and (Test-Path -LiteralPath $unrelated)) 'Only the owned stage was removed'
  $rejected = $false
  try { Clear-SkinBuildStage $scratch } catch { $rejected = $true }
  Assert-BuildTest $rejected 'A closed lease cannot be reused'

  $scratch = New-SkinBuildStage $root
  $link = Join-Path $scratch.Path 'redirect'
  try {
    New-Item -ItemType Junction -Path $link -Target $peer | Out-Null
    $rejected = $false
    try { Clear-SkinBuildStage $scratch } catch { $rejected = $_.Exception.Message -like 'Unexpected entry*' }
    Assert-BuildTest ($rejected -and (Test-Path -LiteralPath $unrelated)) 'A junction stops cleanup without touching its target'
  } finally {
    $scratch.Lease.Dispose()
    if ([IO.Directory]::Exists($link)) { [IO.Directory]::Delete($link,$false) }
  }

  $initial = [Environment]::GetEnvironmentVariable('DOTNET_ADD_GLOBAL_TOOLS_TO_PATH','Process')
  $before = [Environment]::GetEnvironmentVariable('Path','User')
  $old = Enter-SkinDotNetBuild
  try { Assert-BuildTest ($env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -ceq '0') 'Suppress .NET first-run PATH changes' }
  finally { Exit-SkinDotNetBuild $old }
  $failed = $false
  try {
    & "$PSScriptRoot\build-release-manager.ps1" -WorkDirectory "$root\failed" -OutputDirectory "$root\out" -NodeArchive $unrelated
  } catch { $failed = $_.Exception.Message -like 'SHA-256 mismatch*' }
  Assert-BuildTest ($failed -and @(Get-ChildItem -LiteralPath "$root\failed" -Force).Count -eq 0) 'A rejected Node archive leaves no source export or build scratch'
  Assert-BuildTest (([Environment]::GetEnvironmentVariable('DOTNET_ADD_GLOBAL_TOOLS_TO_PATH','Process') -ceq $initial) -and
    ([Environment]::GetEnvironmentVariable('Path','User') -ceq $before)) 'Failure restores the caller environment'

  $store = Join-Path $root 'local'
  $oldest = (git -C $PSScriptRoot rev-parse HEAD).Trim()
  $prior = 'b' * 40
  $current = 'c' * 40
  $changed = 'd' * 40
  $extra = 'e' * 40
  New-PackageFixture $store $oldest 1
  New-PackageFixture $store $prior 2
  New-PackageFixture $store $current 3
  New-PackageFixture $store $changed 4
  New-PackageFixture $store $extra 5
  Add-Content -LiteralPath "$store\$changed\SHA256SUMS.txt" -Value 'changed'
  [IO.File]::WriteAllText("$store\$extra\manual.txt",'private notes')
  Limit-SkinLocalPackages $store $current 2 'V1.0.0.A1'
  Assert-BuildTest (Test-Path -LiteralPath "$store\$oldest") 'The installed version is pinned even when older'
  $refs = git -C $PSScriptRoot for-each-ref "--contains=$oldest" '--format=%(refname)' refs/heads refs/tags
  Limit-SkinLocalPackages $store $current 2 ''
  Assert-BuildTest ((Test-Path -LiteralPath "$store\$oldest") -eq (!$refs)) 'Only local Git-backed packages may expire'
  foreach ($keepId in $prior, $current, $changed, $extra) {
    Assert-BuildTest (Test-Path -LiteralPath "$store\$keepId\local-build.json") "Retained package $($keepId[0])"
  }
  Assert-BuildTest ((Get-Content -LiteralPath $unrelated) -ceq 'keep me') 'Other files are unchanged'
  $mirror = Join-Path $root 'duplicates'
  New-PackageFixture $mirror $oldest 3
  New-PackageFixture $mirror $current 3
  New-PackageFixture $mirror $prior 2
  Limit-SkinLocalPackages $mirror $current 2 ''
  Assert-BuildTest (((Test-Path -LiteralPath "$mirror\$oldest") -eq (!$refs)) -and
    (Test-Path -LiteralPath "$mirror\$prior") -and (Test-Path -LiteralPath "$mirror\$current")) 'Identical builds do not consume a rollback slot'
} finally { Clear-SkinBuildStage $test }
Assert-BuildTest (!(Test-Path -LiteralPath $test.Path)) 'No residual test stage'
