#requires -Version 7.2
# Build a local Windows package from committed sources. This command never
# pushes tags, uploads assets, changes the installation or starts the manager.
[CmdletBinding(DefaultParameterSetName='Standard')]
param(
  [string]$StorageRoot = 'D:\EnglishDownloadInstallPath\Codex-Dynamic-Skin',
  [ValidateRange(2,10)][int]$Keep = 2,
  [Parameter(ParameterSetName='Standard')][switch]$RunTests,
  [Parameter(Mandatory,ParameterSetName='Reviewed')][ValidatePattern('\A[0-9a-fA-F]{64}\z')][string]$ReviewedManagerSha256,
  [Parameter(Mandatory,ParameterSetName='Reviewed')][ValidatePattern('\A[0-9a-fA-F]{64}\z')][string]$ReviewedSetupSha256,
  [switch]$Recheck
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\build-storage.ps1"
. "$PSScriptRoot\local-packages.ps1"
. "$PSScriptRoot\windows-build-sdk.ps1"
$repo = Split-Path -Parent $PSScriptRoot
$root = Assert-SkinLocalPath $StorageRoot
$cache = Assert-SkinLocalPath (Join-Path $root 'BuildCache')
$packages = Assert-SkinLocalPath (Join-Path $root 'Versions\LocalBuilds')
$commit = (git -C $repo rev-parse --verify HEAD).Trim()
if ($LASTEXITCODE -or $commit -cnotmatch '^[a-f0-9]{40}$') { throw 'Cannot determine HEAD.' }
$changes = git -C $repo status --porcelain
if ($LASTEXITCODE -or $changes) { throw 'Commit changes before packaging a local release.' }
$version = (Get-Content -LiteralPath "$repo\VERSION" -Raw).Trim()
$inputs = Get-Content -LiteralPath "$repo\tools\windows-release-inputs.json" -Raw | ConvertFrom-Json
if ($version -cnotmatch '^V\d+\.\d+\.\d+(\.[AB]\d+)?$' -or $inputs.nodeVersion -notmatch '^\d+\.\d+\.\d+$') {
  throw 'Unexpected product or tool version.'
}
$toolchain = Assert-SkinLocalPath (Join-Path $cache 'toolchain')
$nodeZip = Assert-SkinLocalPath (Join-Path $toolchain "node-v$($inputs.nodeVersion)-win-x64.zip")
$reviewArgs = @{}
if ($PSCmdlet.ParameterSetName -eq 'Reviewed') {
  $reviewArgs.Review = @{ Manager=$ReviewedManagerSha256; Setup=$ReviewedSetupSha256 }
}
$destination = Join-Path $packages $commit
$null = [IO.Directory]::CreateDirectory($packages)
$null = [IO.Directory]::CreateDirectory($toolchain)
$lockPath = Assert-SkinLocalPath (Join-Path $cache 'local-build.lock')
$lock = [IO.File]::Open($lockPath,'OpenOrCreate','ReadWrite','None')
$stage = $null
$previous = @{}
$previousToolsPath = Enter-SkinDotNetBuild
try {
  $exists = Test-Path -LiteralPath $destination
  if ($exists) {
    $existing = Get-SkinLocalPackage $packages $commit
    if ($existing.Version -cne $version) { throw 'Package version differs from the source commit.' }
    if ($reviewArgs.Count) {
      Assert-SkinReviewedExecutables (Join-Path $destination $existing.Names[0]) (Join-Path $destination $existing.Names[1]) $reviewArgs.Review
    }
  }
  if (!$exists -or $Recheck -or $RunTests) {
    $stage = New-SkinBuildStage (Join-Path $cache 'scratch')
    $work = $stage.Path
    $sdk = Expand-SkinBuildSdk $stage $toolchain $inputs
    $environment = @{
      'DOTNET_ROOT' = $sdk
      'DOTNET_CLI_HOME' = "$cache\dotnet"; 'NUGET_PACKAGES' = "$cache\nuget"
      'NUGET_HTTP_CACHE_PATH' = "$work\http"
      'DOTNET_BUNDLE_EXTRACT_BASE_DIR' = "$work\bundle"; 'TEMP' = "$work\t"; 'TMP' = "$work\t"
    }
    foreach ($key in $environment.Keys) {
      $previous[$key] = [Environment]::GetEnvironmentVariable($key,'Process')
      $null = [IO.Directory]::CreateDirectory((Assert-SkinLocalPath $environment[$key]))
      [Environment]::SetEnvironmentVariable($key,$environment[$key],'Process')
    }
    $previous['PATH'] = $env:PATH
    $env:PATH = "$sdk;$env:PATH"
    if ((Get-Command dotnet.exe).Source -ne (Join-Path $sdk 'dotnet.exe')) {
      throw 'Could not select the isolated release SDK.'
    }
    if (!(Test-Path -LiteralPath $nodeZip)) {
      $name = [IO.Path]::GetFileName($nodeZip)
      $part = Join-Path $work $name
      Invoke-WebRequest "https://nodejs.org/dist/v$($inputs.nodeVersion)/$name" -OutFile $part
      if ((Get-FileHash -LiteralPath $part).Hash -ne $inputs.nodeArchiveSha256) { throw 'Unverified Node archive.' }
      [IO.File]::Move($part,$nodeZip)
    }
    if ((Get-FileHash -LiteralPath $nodeZip).Hash -ne $inputs.nodeArchiveSha256) { throw 'Pinned Node archive changed.' }
    & "$PSScriptRoot\build-release-manager.ps1" -WorkDirectory "$work\m" -OutputDirectory "$work\bin" -KeepBuildInputs -NodeArchive $nodeZip
    $receipt = Get-Content -LiteralPath "$work\m\manager-receipt.json" -Raw | ConvertFrom-Json
    $manager = "$work\bin\CodexDreamSkinManager.exe"
    if ($receipt.commit -cne $commit -or $receipt.version -cne $version -or
        (Get-FileHash -LiteralPath $manager).Hash -ne $receipt.managerSha256) { throw 'Manager input changed.' }
    $output = "$work\package"
    Push-Location -LiteralPath "$work\m\source"
    try {
      if ($RunTests) {
        node tools/build-theme-manager.mjs
        if ($LASTEXITCODE) { throw 'Engine fixture build failed.' }
        $tests = @(Get-ChildItem -Path 'windows/tests/*.test.mjs','tools/*.test.mjs' -File | ForEach-Object { $_.FullName })
        if (!$tests.Count) { throw 'Missing Node tests.' }
        node --test @tests
        if ($LASTEXITCODE) { throw 'Node tests failed.' }
        node windows/scripts/injector.mjs --check-payload
        if ($LASTEXITCODE) { throw 'Payload validation failed.' }
        powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File windows/tests/run-tests.ps1
        if ($LASTEXITCODE) { throw 'Windows tests failed.' }
      }
      & .\windows\installer\build-local-release.ps1 -ManagerExe $manager -OutputDirectory $output -WorkingDirectory "$work\setup" -LegacyManagerSha256 $inputs.legacyManagerSha256 @reviewArgs
    } finally { Pop-Location }
    $proof = Get-Content -LiteralPath "$output\build-inputs.json" -Raw | ConvertFrom-Json
    $sums = Get-Content -LiteralPath "$output\SHA256SUMS.txt"
    $hashes = [ordered]@{}
    foreach ($f in Get-ChildItem -LiteralPath $output -File -Force) {
      $hashes[$f.Name] = (Get-FileHash -LiteralPath $f.FullName).Hash.ToLowerInvariant()
    }
    if (!$proof.SelfTestsPassed -or $proof.Version -cne $version -or $proof.Inputs.ManagerSha256 -ne $receipt.managerSha256 -or
        $hashes["codex-dream-skin-$version-win-x64.exe"] -ne $receipt.managerSha256 -or $sums.Count -ne 2 -or $hashes.Count -ne 4) {
      throw 'Local package verification failed.'
    }
    foreach ($name in "codex-dream-skin-$version-win-x64.exe","codex-dream-skin-setup-$version-win-x64.exe") {
      if ($sums -cnotcontains "$($hashes[$name])  $name") { throw 'Checksum mismatch.' }
    }
    if ($reviewArgs.Count) {
      Assert-SkinReviewedExecutables "$output\codex-dream-skin-$version-win-x64.exe" "$output\codex-dream-skin-setup-$version-win-x64.exe" $reviewArgs.Review
    }
    if ($exists) {
      foreach ($name in $hashes.Keys) {
        if ((Get-FileHash -LiteralPath "$destination\$name").Hash -ne $hashes[$name]) { throw 'Local rebuild differs. Existing package preserved.' }
      }
    } else {
      $record = [ordered]@{schema='dream-skin/local-package/v1'; version=$version; commit=$commit; files=$hashes}
      $record | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath "$output\local-build.json" -Encoding utf8
      $null = Assert-SkinLocalPath $destination
      [IO.Directory]::Move($output,$destination)
    }
  }
  $installed = ''
  $manifest = Assert-SkinLocalPath "$root\App\codex-dream-skin.install.json"
  if (Test-Path -LiteralPath $manifest) {
    if ((Get-Item -LiteralPath $manifest).Length -gt 65536) { throw 'Unexpected installation manifest size.' }
    $installed = (Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json).Version
    if ($installed -cnotmatch '^V\d+\.\d+\.\d+(\.[AB]\d+)?$') { throw 'Unknown installed version.' }
  }
  Limit-SkinLocalPackages $packages $commit $Keep $installed
  Write-Output "Verified local package: $destination"
} finally {
  Exit-SkinDotNetBuild $previousToolsPath
  foreach ($key in $previous.Keys) {
    if ($null -eq $previous[$key]) { Remove-Item -LiteralPath "Env:$key" -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable($key,$previous[$key],'Process') }
  }
  try {
    if ($null -ne $stage) {
      try { Remove-SkinSdkRootCopies $stage }
      finally { Clear-SkinBuildStage $stage }
    }
  }
  finally { $lock.Dispose() }
}
