#requires -Version 7.2
# Offline tests only. No Git remotes, GitHub account or real releases are used.
[CmdletBinding()]
param([string]$Parent = [IO.Path]::GetTempPath())
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\build-storage.ps1"
. "$PSScriptRoot\release-checks.ps1"
. "$PSScriptRoot\windows-build-sdk.ps1"

function Assert-Refused([string]$Label, [scriptblock]$Test, [string]$Pattern) {
  try { $null = & $Test } catch {
    if ($_.Exception.Message -notlike $Pattern) { throw }
    Write-Output "PASS rejected $Label"
    return
  }
  throw "Should have stopped: $Label"
}

$order = 'V1.0.1','V1.0.1.A1','V1.0.1.A9','V1.0.1.A10','V1.0.1.B1','V1.0.2'
for ($i = 1; $i -lt $order.Count; $i++) {
  if ((Get-SkinReleaseKey $order[$i]) -cle (Get-SkinReleaseKey $order[$i-1])) { throw 'Wrong product version order.' }
}
Write-Output 'PASS product update order'
Assert-Refused 'malformed tag' { Get-SkinReleaseKey 'V1.0.1.A01' } 'Invalid product tag*'
$commit = 'a' * 40
$fixtureBytes = [byte[]](1,2,3)
$asset = @{size=3; digest='sha256:' + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($fixtureBytes)).ToLowerInvariant()}
function Confirm-SampleDownload([byte[]]$Bytes) {
  $sample = [IO.MemoryStream]::new($Bytes)
  try { Assert-SkinDownload $sample $asset ([Threading.CancellationToken]::None) }
  finally { $sample.Dispose() }
}
Confirm-SampleDownload $fixtureBytes
Write-Output 'PASS full public download'
Assert-Refused 'truncated public download' { Confirm-SampleDownload @(1,2) } 'Public download*'
Assert-Refused 'oversized public download' { Confirm-SampleDownload @(1,2,3,4) } 'Oversized*'
Assert-Refused 'same-length changed download' { Confirm-SampleDownload @(1,2,4) } 'Public download*'
$tip = 'b' * 40
$header = "commit:$tip parent:$commit"
Assert-SkinReleaseHistory $commit $tip @($header, '', 'README.md','docs/releases/V1.0.1.A22-en.md')
Write-Output 'PASS resume after a documentation-only advance'
foreach ($path in 'VERSION','windows/app/Manager.cs','tools/build.ps1','.github/workflows/ci.yml','docs/misleading.md.ps1') {
  Assert-Refused "resume after change to $path" { Assert-SkinReleaseHistory $commit $tip @($header,$path) } 'Unexpected release history*'
}
Assert-Refused 'resume after merge' { Assert-SkinReleaseHistory $commit $tip @("$header $commit",'README.md') } 'Unexpected release history*'
Assert-Refused 'resume with incomplete ancestry' { Assert-SkinReleaseHistory $commit $tip @('AGENTS.md') } 'Unexpected release ancestry*'
$run = @{ id = 123; status = 'completed'; event = 'push'; conclusion = 'success'; head_sha = $commit
  head_branch = 'main'; path = '.github/workflows/ci.yml'; head_repository = @{full_name='PascalePaF/codex-dream-skin'} }
Assert-SkinReleaseRun $run $commit
foreach ($bad in @{conclusion='failure'}, @{head_branch='test'}, @{event='pull_request'}, @{head_sha=('b' * 40)}, @{status='in_progress'}) {
  $wrong = $run.Clone()
  $field = @($bad.Keys)[0]
  $wrong[$field] = $bad[$field]
  Assert-Refused "CI $field" { Assert-SkinReleaseRun $wrong $commit } 'Expected a successful Windows CI*'
}

$stage = New-SkinBuildStage $Parent
try {
  $tag = 'V1.0.1.A22'
  $names = @("codex-dream-skin-$tag-win-x64.exe", "codex-dream-skin-setup-$tag-win-x64.exe", 'SHA256SUMS.txt', 'build-inputs.json')
  $root = $stage.Path
  $null = New-Item -ItemType Directory -Path "$root\manager","$root\setup"
  $hashes = foreach ($name in $names) {
    Set-Content -LiteralPath "$root\setup\$name" -Value $name
    (Get-FileHash -LiteralPath "$root\setup\$name").Hash.ToLowerInvariant()
  }
  $managerFile = "$root\setup\$($names[0])"
  $setupFile = "$root\setup\$($names[1])"
  Assert-SkinReviewedExecutables $managerFile $setupFile @{Manager=$hashes[0]; Setup=$hashes[1]}
  Write-Output 'PASS reviewed executable pair'
  Assert-Refused 'missing Setup review' {
    Assert-SkinReviewedExecutables $managerFile $setupFile @{Manager=$hashes[0]}
  } 'Missing or invalid reviewed Setup*'
  Assert-Refused 'changed manager before testing' {
    Assert-SkinReviewedExecutables $managerFile $setupFile @{Manager=$hashes[1]; Setup=$hashes[1]}
  } 'Manager differs*'
  Assert-Refused 'changed Setup before testing' {
    Assert-SkinReviewedExecutables $managerFile $setupFile @{Manager=$hashes[0]; Setup=$hashes[0]}
  } 'Setup differs*'
  Copy-Item -LiteralPath "$root\setup\$($names[0])" -Destination "$root\manager\CodexDreamSkinManager.exe"
  $package = @{Names=$names; Content=($hashes -join '/')}
  $files = @(Get-SkinReleaseFiles $package $root)
  if ($files.Count -ne 3 -or $files.Name -ccontains 'build-inputs.json') { throw 'Unexpected published files.' }
  $assets = @($files | ForEach-Object {
    @{ name=$_.Name; digest=$_.Digest; state='uploaded'; size=$_.Size
       browser_download_url="https://github.com/PascalePaF/codex-dream-skin/releases/download/$tag/$($_.Name)" }
  })
  $release = @{tag_name=$tag; target_commitish=$commit; prerelease=$false; draft=$true; assets=@($assets[0])}
  Assert-SkinReleaseAssets $release $files $tag $commit -AllowPartial
  Assert-Refused 'incomplete draft' { Assert-SkinReleaseAssets $release $files $tag $commit } 'Unexpected release*'
  $release.assets = $assets
  Assert-SkinReleaseAssets $release $files $tag $commit
  Assert-Refused 'wrong tag' { Assert-SkinReleaseAssets $release $files 'V1.0.1.A21' $commit } 'Unexpected release*'
  $release.draft = $false
  Assert-SkinReleaseAssets $release $files $tag $commit
  Write-Output 'PASS draft resume and complete public release'
  $package.Path = "$root\setup"
  $package.Version = $tag
  Assert-SkinReleaseAssets $release @(Get-SkinPackageAssets $package) $tag $commit
  $install = Join-Path $root 'install'
  $null = New-Item -ItemType Directory -Path "$install\payload"
  $owned = @('payload\CodexDreamSkinManager.exe','codex-dream-skin.setup.exe','codex-dream-skin.ico','codex-dream-skin.LICENSE.txt')
  $manifest = @{ Schema=1; Product='PascalePaF.codex-dream-skin.native'; InstallationId=('a' * 32); Root=$install; Version=$tag; Files=@{} }
  for ($i = 0; $i -lt 4; $i++) {
    $dest = Join-Path $install $owned[$i]
    Copy-Item -LiteralPath "$root\setup\$($names[$i])" -Destination $dest
    $manifest.Files[$owned[$i]] = @{ Length=(Get-Item -LiteralPath $dest).Length; Sha256=$hashes[$i] }
  }
  $manifestPath = "$install\codex-dream-skin.install.json"
  $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath
  Assert-SkinInstalledBuild $install $package
  $registration = @{ProductId=$manifest.Product; InstallationId=$manifest.InstallationId; DisplayName='codex dream skin'
    InstallLocation=$install; DisplayVersion=$tag; UninstallString=('"'+(Join-Path $install 'codex-dream-skin.setup.exe')+'" --uninstall')}
  Assert-SkinRegistrationValues $manifest $registration 'fixture'
  foreach ($field in 'DisplayVersion','UninstallString','InstallLocation','InstallationId','ProductId','DisplayName') {
    $bad = $registration.Clone(); $bad[$field] = 'stale'
    Assert-Refused "stale registration $field" { Assert-SkinRegistrationValues $manifest $bad 'fixture' } 'Installation identity*'
  }
  Write-Output 'PASS installed manager, setup and manifest correspond to tagged build'
  $wrongContent = $package.Clone()
  $wrongContent.Content = $package.Content.Replace($hashes[0],$hashes[1])
  Assert-Refused 'same version different manager' { Assert-SkinInstalledBuild $install $wrongContent } 'Installed file differs*'
  Add-Content -LiteralPath "$install\codex-dream-skin.setup.exe" -Value 'change'
  Assert-Refused 'changed installed setup' { Assert-SkinInstalledBuild $install $package } 'Installed file differs*'
  $manifest.Version = 'V1.0.1.A20'
  $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath
  Assert-Refused 'wrong installed version' { Assert-SkinInstalledBuild $install $package } 'Unexpected installation identity*'
  Assert-Refused 'public modification' { Assert-SkinReleaseAssets $release $files $tag $commit -AllowPartial } 'Unexpected release*'
  $release.assets = @($assets[0],$assets[0],$assets[2])
  Assert-Refused 'duplicate asset' { Assert-SkinReleaseAssets $release $files $tag $commit } 'Unexpected or inconsistent*'
  $release.assets = $assets
  $assets[1].digest = $assets[0].digest
  Assert-Refused 'incorrect GitHub digest' { Assert-SkinReleaseAssets $release $files $tag $commit } 'Unexpected or inconsistent*'
  Add-Content -LiteralPath "$root\setup\$($names[1])" -Value 'changed'
  Assert-Refused 'different CI installer' { Get-SkinReleaseFiles $package $root } 'CI and local builds differ*'

  $fixture = Join-Path $root 'dotnet-sdk-1.2.3-win-x64.zip'
  $zip = [IO.Compression.ZipFile]::Open($fixture, 'Create')
  try {
    $writer = [IO.StreamWriter]::new($zip.CreateEntry('sdk/1.2.3/trustedroots/codesignctl.pem').Open())
    try { $writer.Write('public fixture') } finally { $writer.Dispose() }
  } finally { $zip.Dispose() }
  $sdkInputs = @{sdkVersion='1.2.3'; sdkArchiveSha512=('0' * 128)}
  Assert-Refused 'invalid SDK archive' { Expand-SkinBuildSdk $stage $root $sdkInputs } 'Pinned Microsoft SDK*'
  $sdkInputs.sdkArchiveSha512 = (Get-FileHash -LiteralPath $fixture -Algorithm SHA512).Hash
  $sdk = Expand-SkinBuildSdk $stage $root $sdkInputs
  $copy = Join-Path $sdk 'sdk/1.2.3/trustedroots/codesignctl.pem'
  [IO.File]::WriteAllText($copy, 'changed fixture')
  Remove-SkinSdkRootCopies $stage
  if (!(Test-Path -LiteralPath $copy)) { throw 'Changed SDK root must be protected.' }
  [IO.File]::WriteAllText($copy, 'public fixture')
  Remove-SkinSdkRootCopies $stage
  if (Test-Path -LiteralPath $copy) { throw 'Verified SDK root was not reclaimed.' }
  Write-Output 'PASS only unchanged SDK public certificate copies are reclaimed'
} finally {
  Clear-SkinBuildStage $stage
}
