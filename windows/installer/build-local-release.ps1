[CmdletBinding()]
param(
  [Parameter(Mandatory=$true)][string]$ManagerExe,
  [Parameter(Mandatory=$true)][string]$OutputDirectory,
  [string]$BrandLogo,
  [string]$BrandIcon,
  [string]$LicenseFile,
  [string[]]$LegacyManagerSha256 = @(),
  [string]$WorkingDirectory = 'D:\EnglishDownloadInstallPath\Codex-Dynamic-Skin\BuildCache\setup-release',
  [hashtable]$Review,
  [switch]$SkipSelfTests
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if (-not $BrandLogo) { $BrandLogo = Join-Path $repository 'windows\assets\brand\codex-dream-skin.png' }
if (-not $BrandIcon) { $BrandIcon = Join-Path $repository 'windows\assets\codex-dream-skin.ico' }
if (-not $LicenseFile) { $LicenseFile = Join-Path $repository 'LICENSE' }
function Assert-LocalPath([string]$Path) {
  if (-not [IO.Path]::IsPathRooted($Path) -or $Path.StartsWith('\\')) { throw 'An absolute local path is required.' }
  $cursor = [IO.Path]::GetFullPath($Path)
  while ($cursor) {
    if ((Test-Path -LiteralPath $cursor) -and (((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) { throw 'Reparse paths are not accepted.' }
    $cursor = [IO.Path]::GetDirectoryName($cursor)
  }
  return [IO.Path]::GetFullPath($Path)
}
$ManagerExe = Assert-LocalPath $ManagerExe
$OutputDirectory = Assert-LocalPath $OutputDirectory
$WorkingDirectory = Assert-LocalPath $WorkingDirectory
$BrandLogo = Assert-LocalPath $BrandLogo
$BrandIcon = Assert-LocalPath $BrandIcon
$LicenseFile = Assert-LocalPath $LicenseFile
foreach ($inputPath in @($ManagerExe,$BrandLogo,$BrandIcon,$LicenseFile)) {
  if (-not (Test-Path -LiteralPath $inputPath -PathType Leaf) -or (Get-Item -LiteralPath $inputPath).Length -lt 1) { throw "Missing or empty input: $inputPath" }
}
$version = (Get-Content -LiteralPath (Join-Path $repository 'VERSION') -Raw).Trim()
if ($version -notmatch '^V\d+\.\d+\.\d+(\.[AB]\d+)?$') { throw 'Invalid product version.' }
$managerVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($ManagerExe).ProductVersion
if ($managerVersion -ne $version) { throw "Manager version $managerVersion does not match source version $version." }
foreach ($hash in $LegacyManagerSha256) { if ($hash -notmatch '^[a-fA-F0-9]{64}$') { throw 'Invalid legacy manager digest.' } }
if ($LegacyManagerSha256.Count -gt 32) { throw 'Too many legacy digests.' }
$setupName = "codex-dream-skin-setup-$version-win-x64.exe"
$managerName = "codex-dream-skin-$version-win-x64.exe"
foreach ($name in @($setupName,$managerName,'SHA256SUMS.txt','build-inputs.json')) {
  if (Test-Path -LiteralPath (Join-Path $OutputDirectory $name)) { throw "Refusing to overwrite a release artifact: $name" }
}
. (Join-Path $repository 'tools\build-storage.ps1')
$stage = New-SkinBuildStage $WorkingDirectory
$previousToolsPath = Enter-SkinDotNetBuild
try {
  $build = $stage.Path
  $publish = Join-Path $build 'publish'
  $metadataPath = Join-Path $build 'package-metadata.json'
  $metadata = [ordered]@{
    Version=$version
    ManagerSha256=(Get-FileHash -LiteralPath $ManagerExe -Algorithm SHA256).Hash.ToLowerInvariant()
    IconSha256=(Get-FileHash -LiteralPath $BrandIcon -Algorithm SHA256).Hash.ToLowerInvariant()
    LicenseSha256=(Get-FileHash -LiteralPath $LicenseFile -Algorithm SHA256).Hash.ToLowerInvariant()
    LegacyManagerSha256=@($LegacyManagerSha256 | ForEach-Object { $_.ToLowerInvariant() } | Sort-Object -Unique)
  }
  $logoHash = (Get-FileHash -LiteralPath $BrandLogo -Algorithm SHA256).Hash.ToLowerInvariant()
  [IO.File]::WriteAllText($metadataPath, ($metadata | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
  $dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
  $project = Join-Path $repository 'windows\app\CodexDreamSkin.Setup\CodexDreamSkin.Setup.csproj'
  $arguments = @('publish',$project,'-c','Release','-r','win-x64','-o',$publish,'--nologo',
    '--disable-build-servers','-p:UseSharedCompilation=false',
    "-p:ManagerExe=$ManagerExe", "-p:PackageMetadata=$metadataPath", "-p:BrandLogo=$BrandLogo",
    "-p:BrandIcon=$BrandIcon", "-p:LicenseFile=$LicenseFile",
    "-p:BaseIntermediateOutputPath=$(Join-Path $build 'obj')\",
    "-p:BaseOutputPath=$(Join-Path $build 'bin')\",
    '-p:ContinuousIntegrationBuild=true',
    "-p:PathMap=$repository=/_/src%2C$build=/_/build")
  & $dotnet @arguments
  if ($LASTEXITCODE -ne 0) { throw 'Modern Setup build failed.' }
  $setup = Join-Path $publish 'CodexDreamSkinSetup.exe'
  if (-not (Test-Path -LiteralPath $setup -PathType Leaf) -or (Get-Item -LiteralPath $setup).Length -lt 1000000) { throw 'Missing self-contained Setup executable.' }
  if ($PSBoundParameters.ContainsKey('Review')) {
    . (Join-Path $repository 'tools\build-storage.ps1')
    Assert-SkinReviewedExecutables $ManagerExe $setup $Review
  }
  if (-not $SkipSelfTests) {
    $fixtures = Join-Path $build 'self-test'
    & (Join-Path $repository 'windows\tests\modern-installer.tests.ps1') -SetupExe $setup -FixtureDirectory $fixtures
  }
  # Input hashes are checked again after compilation and tests. No final asset is
  # copied when a reviewed build input changed while the build was running.
  foreach ($pair in @(@($ManagerExe,$metadata.ManagerSha256),@($BrandIcon,$metadata.IconSha256),@($LicenseFile,$metadata.LicenseSha256),@($BrandLogo,$logoHash))) {
    if ((Get-FileHash -LiteralPath $pair[0] -Algorithm SHA256).Hash.ToLowerInvariant() -ne $pair[1]) { throw 'A build input changed during compilation.' }
  }
  $releaseStage = Join-Path $build 'release-stage'
  New-Item -ItemType Directory -Path $releaseStage | Out-Null
  [IO.File]::Copy($ManagerExe, (Join-Path $releaseStage $managerName), $false)
  [IO.File]::Copy($setup, (Join-Path $releaseStage $setupName), $false)
  $checksums = @($managerName,$setupName | ForEach-Object {
    "$( (Get-FileHash -LiteralPath (Join-Path $releaseStage $_) -Algorithm SHA256).Hash.ToLowerInvariant())  $_"
  })
  [IO.File]::WriteAllText((Join-Path $releaseStage 'SHA256SUMS.txt'), (($checksums -join [Environment]::NewLine) + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))
  $inputs = [ordered]@{ Version=$version; Inputs=$metadata; LogoSha256=$logoHash; SelfTestsPassed=(-not $SkipSelfTests); Target='win-x64'; Sdk=(& $dotnet --version).Trim() }
  [IO.File]::WriteAllText((Join-Path $releaseStage 'build-inputs.json'), ($inputs | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
  $artifactNames = @($managerName,$setupName,'SHA256SUMS.txt','build-inputs.json')
  . (Join-Path $PSScriptRoot 'release-artifacts.ps1')
  # Move has no overwrite semantics. A failed four-file publication rolls back
  # only unchanged files created by this invocation.
  Publish-LocalReleaseArtifacts -StageDirectory $releaseStage -OutputDirectory $OutputDirectory -Names $artifactNames
  $managerOutput = Join-Path $OutputDirectory $managerName
  $setupOutput = Join-Path $OutputDirectory $setupName
  Write-Output "Setup: $setupOutput"
  Write-Output "Manager: $managerOutput"
} finally {
  Exit-SkinDotNetBuild $previousToolsPath
  Clear-SkinBuildStage $stage
}
