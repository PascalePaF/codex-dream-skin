# Build the exact committed tree. For a toolchain update, edit
# windows-release-inputs.json using Microsoft release-metadata and Node SHASUMS.
# Hash node.exe and LICENSE from that verified Windows ZIP as separate inputs.
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$WorkDirectory,
  [Parameter(Mandatory)][string]$OutputDirectory,
  [string]$NodeArchive,
  [switch]$KeepBuildInputs,
  [string]$DotNet = (Get-Command dotnet.exe -ErrorAction Stop).Source
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'build-storage.ps1')
$work = Assert-SkinLocalPath ([IO.Path]::GetFullPath($WorkDirectory))
$output = Assert-SkinLocalPath ([IO.Path]::GetFullPath($OutputDirectory))
$manager = Join-Path $output 'CodexDreamSkinManager.exe'
if ((Test-Path -LiteralPath $work) -or (Test-Path -LiteralPath $manager)) { throw 'Use a new work directory and an output with no existing manager.' }
if ($NodeArchive) { $NodeArchive = (Resolve-Path -LiteralPath $NodeArchive).Path }
$DotNet = (Resolve-Path -LiteralPath $DotNet).Path
New-Item -ItemType Directory -Path $work -ErrorAction Stop | Out-Null
$stage = New-SkinBuildStage $work
$previousToolsPath = Enter-SkinDotNetBuild
try {
  # Callers that also build Setup can keep the exact export until the
  # second build completes. Never reclaim a caller-supplied output folder.
  $inputRoot = if ($KeepBuildInputs) { $work } else { $stage.Path }
  $source = Join-Path $inputRoot 'source'

  $commit = (git -C $repository rev-parse --verify HEAD).Trim()
  if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{40}$') { throw 'Cannot identify the source commit.' }
  # git archive can apply checkout conversions. Force LF on all hosts, even
  # when the local Git installation normally checks out text files as CRLF.
  $snapshot = Join-Path $stage.Path 'source.zip'
  git -C $repository -c core.autocrlf=false -c core.eol=lf archive --format=zip -o $snapshot $commit
  if ($LASTEXITCODE -ne 0) { throw 'Cannot export the source commit.' }
  [IO.Compression.ZipFile]::ExtractToDirectory($snapshot, $source)
  $inputs = Get-Content -LiteralPath (Join-Path $source 'tools/windows-release-inputs.json') -Raw | ConvertFrom-Json
  $version = (Get-Content -LiteralPath (Join-Path $source 'VERSION') -Raw).Trim()
  if (-not $NodeArchive) {
    $NodeArchive = Join-Path $inputRoot 'node-win-x64.zip'
    $address = "https://nodejs.org/dist/v$($inputs.nodeVersion)/node-v$($inputs.nodeVersion)-win-x64.zip"
    Invoke-WebRequest -Uri $address -OutFile $NodeArchive
  }
  function Assert-FileHash([string]$Path, [string]$Expected) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Expected) { throw "SHA-256 mismatch: $Path" }
  }
  Assert-FileHash $NodeArchive $inputs.nodeArchiveSha256
  $node = Join-Path $stage.Path 'node.exe'
  $license = Join-Path $stage.Path 'NODE-LICENSE.txt'
  $archive = [IO.Compression.ZipFile]::OpenRead($NodeArchive)
  try {
    $prefix = "node-v$($inputs.nodeVersion)-win-x64"
    [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry("$prefix/node.exe"), $node)
    [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry("$prefix/LICENSE"), $license)
  } finally { $archive.Dispose() }
  Assert-FileHash $node $inputs.nodeExeSha256
  Assert-FileHash $license $inputs.nodeLicenseSha256

  $sdkSettings = @{ sdk = @{ version = $inputs.sdkVersion; rollForward = 'disable' } }
  $sdkSettings | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $work 'global.json') -Encoding utf8
  Push-Location -LiteralPath $source
  try {
    $sdk = (& $DotNet --version)
    if ($LASTEXITCODE -ne 0 -or $sdk -ne $inputs.sdkVersion) { throw "Install SDK $($inputs.sdkVersion) to reproduce this commit." }
    $project = 'windows/app/CodexDreamSkin.Manager/CodexDreamSkin.Manager.csproj'
    # Do not leave compiler servers mapping analyzer DLLs from the temporary stage.
    & $DotNet publish $project -c Release -r win-x64 -o $output --nologo --disable-build-servers `
      '-p:UseSharedCompilation=false' --source https://api.nuget.org/v3/index.json `
      "-p:NodeExe=$node" "-p:NodeLicense=$license" "-p:RuntimeFrameworkVersion=$($inputs.runtimeVersion)" `
      '-p:ContinuousIntegrationBuild=true' '-p:Deterministic=true' '-p:EnableSourceControlManagerQueries=false' `
      '-p:EnableSourceLink=false' "-p:PathMap=$source=/_/src"
    if ($LASTEXITCODE -ne 0) { throw 'Manager publish failed.' }
    $managed = Join-Path (Split-Path $project) 'bin/Release/net8.0-windows/win-x64/CodexDreamSkinManager.dll'
    $receipt = [ordered]@{
      commit = $commit; version = $version; sdk = $sdk; runtime = $inputs.runtimeVersion
      node = $inputs.nodeVersion; nodeSha256 = $inputs.nodeExeSha256; licenseSha256 = $inputs.nodeLicenseSha256
      assemblySha256 = (Get-FileHash -LiteralPath $managed).Hash; managerSha256 = (Get-FileHash -LiteralPath $manager).Hash
      bytes = (Get-Item -LiteralPath $manager).Length
    }
    $receipt | ConvertTo-Json | Tee-Object -FilePath (Join-Path $work 'manager-receipt.json')
  } finally { Pop-Location }
} finally {
  Exit-SkinDotNetBuild $previousToolsPath
  Clear-SkinBuildStage $stage
}
