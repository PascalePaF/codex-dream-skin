#requires -Version 7.2
# Read-only acceptance check after Setup. Use the published tag, not a floating branch.
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$Version,
  [string]$StorageRoot = 'D:\EnglishDownloadInstallPath\Codex-Dynamic-Skin',
  [string]$InstallRoot
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\build-storage.ps1"
. "$PSScriptRoot\local-packages.ps1"
. "$PSScriptRoot\release-checks.ps1"
$null = Get-SkinReleaseKey $Version
$root = Assert-SkinLocalPath $StorageRoot
if (!$InstallRoot) { $InstallRoot = Join-Path $root 'App' }
$commit = git -C "$PSScriptRoot\.." rev-parse --verify "refs/tags/$Version^{commit}"
if ($LASTEXITCODE) { throw 'Missing product tag.' }
$package = Get-SkinLocalPackage "$root\Versions\LocalBuilds" $commit
if ($package.Version -cne $Version) { throw 'Local package does not match the product tag.' }
$releaseJson = gh api "repos/PascalePaF/codex-dream-skin/releases/tags/$Version"
if ($LASTEXITCODE) { throw 'Cannot verify the published release.' }
$release = ($releaseJson -join [Environment]::NewLine) | ConvertFrom-Json
if ($release.draft -or !$release.published_at) { throw 'Expected a public release.' }
Assert-SkinReleaseAssets $release @(Get-SkinPackageAssets $package) $Version $commit
Assert-SkinInstalledBuild $InstallRoot $package
Assert-SkinWindowsRegistration $InstallRoot $Version
