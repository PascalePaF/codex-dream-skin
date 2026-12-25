#requires -Version 7.2
# Run from a reviewed product commit. No pushes or GitHub writes without -Publish.
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$Version,
  [switch]$Publish,
  [switch]$Resume,
  [string]$WaitForRelease,
  [string]$ArtifactArchive,
  [string]$StorageRoot = 'D:\EnglishDownloadInstallPath\Codex-Dynamic-Skin'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\build-storage.ps1"
. "$PSScriptRoot\local-packages.ps1"
. "$PSScriptRoot\release-checks.ps1"

$repo = 'PascalePaF/codex-dream-skin'
$url = "https://github.com/$repo"
$root = Assert-SkinLocalPath $StorageRoot
$key = Get-SkinReleaseKey $Version
if ($WaitForRelease -and ($Resume -or !$Publish -or (Get-SkinReleaseKey $WaitForRelease) -cge $key)) {
  throw 'WaitForRelease requires a new publication after an earlier version.'
}

function Invoke-ReleaseGit {
  $result = git -C "$PSScriptRoot\.." @args
  if ($LASTEXITCODE) { throw "Git failed: $($args[0])" }
  $result
}
function Invoke-ReleaseGh {
  $result = gh @args
  if ($LASTEXITCODE) { throw "GitHub CLI failed: $($args[0])" }
  $result
}
function Get-ReleaseApi([string]$Path) {
  Invoke-ReleaseGh api --hostname github.com "repos/$repo/$Path" | ConvertFrom-Json -Depth 32
}
function Assert-ReleaseRefs {
  $refs = @(Invoke-ReleaseGit ls-remote origin refs/heads/main "refs/tags/$Version" "refs/tags/$Version^{}")
  $tag = Invoke-ReleaseGit rev-parse --verify "refs/tags/$Version"
  $heads = @($refs | Where-Object { $_ -cmatch '^[0-9a-f]{40}\trefs/heads/main$' })
  if ($heads.Count -ne 1 -or $refs -cnotcontains "$tag`trefs/tags/$Version" -or
      ($tag -cne $commit -and $refs -cnotcontains "$commit`trefs/tags/$Version^{}")) {
    throw 'Remote main or product tag does not match the release commit.'
  }
  $tip = $heads[0].Substring(0,40)
  if ($tip -ceq $commit) { return }
  if (!$Resume) { throw 'Remote main advanced. Inspect changes before resuming.' }
  # Use the object ID returned by ls-remote. A stale local main must not be trusted.
  Invoke-ReleaseGit merge-base --is-ancestor $commit $tip
  $history = @(Invoke-ReleaseGit log --max-count=33 --first-parent --no-renames --name-only '--format=commit:%H parent:%P' "$commit..$tip" --)
  Assert-SkinReleaseHistory $commit $tip $history
}
function Wait-ReleaseRun {
  $until = [datetime]::UtcNow.AddMinutes(45)
  do {
    $runs = (Get-ReleaseApi "actions/workflows/ci.yml/runs?branch=main&event=push&head_sha=$commit&per_page=1").workflow_runs
    if ($runs.Count) {
      $run = $runs[0]
      if ($run.status -ceq 'completed') {
        Assert-SkinReleaseRun $run $commit
        return $run.id
      }
    }
    Start-Sleep -Seconds 20
  } while ([datetime]::UtcNow -lt $until)
  throw 'Timed out waiting for CI. Inspect the run and resume this version later.'
}
function Get-ProductRelease {
  $items = @(Get-ReleaseApi 'releases?per_page=30' | Where-Object tag_name -CEQ $Version)
  if ($items.Count -gt 1) { throw 'Ambiguous GitHub releases.' }
  $items
}

if ((@(Invoke-ReleaseGit remote get-url --push --all origin) -join ',') -cne "$url.git" -or
    (Invoke-ReleaseGit remote get-url origin) -cne "$url.git") {
  throw 'Check the GitHub origin before publishing.'
}
$commit = Invoke-ReleaseGit rev-parse --verify HEAD
if ($commit -cnotmatch '^[a-f0-9]{40}$' -or (Invoke-ReleaseGit show HEAD:VERSION) -cne $Version) { throw 'Unexpected product commit.' }
$notes = (Invoke-ReleaseGit show "HEAD:docs/releases/$Version.md") -join [Environment]::NewLine
$english = (Invoke-ReleaseGit show "HEAD:docs/releases/$Version-en.md") -join [Environment]::NewLine
if (!$notes.Contains("($Version-en.md)") -or !$english.Contains("($Version.md)") -or
    (Invoke-ReleaseGit show HEAD:CUSTOM_CHANGELOG.md) -cnotcontains "## $Version") { throw 'Update both release notes and the changelog.' }
$engine = Invoke-ReleaseGit show HEAD:windows/VERSION
if ($engine -cnotmatch '^\d+\.\d+\.\d+$' -or (Invoke-ReleaseGit show HEAD:macos/VERSION) -cne $engine -or
    (Invoke-ReleaseGit show HEAD:macos/package.json | ConvertFrom-Json).version -cne $engine -or
    (Invoke-ReleaseGit show HEAD:macos/scripts/common-macos.sh) -cnotcontains ('SKIN_VERSION="' + $engine + '"')) { throw 'Runtime version mismatch.' }
foreach ($platform in 'windows','macos') {
  if ((Invoke-ReleaseGit show "HEAD:$platform/scripts/injector.mjs") -cnotcontains ('const SKIN_VERSION = "' + $engine + '";')) {
    throw "Inconsistent $platform runtime."
  }
}

$latest = (Get-ReleaseApi releases/latest).tag_name
if ($key -clt (Get-SkinReleaseKey $latest) -or ($Version -ceq $latest -and !$Resume)) { throw 'Expected a newer product version.' }
if (!$Resume) {
  if (!$Publish) { throw 'Use -Publish for a reviewed new version, or -Resume to verify an existing push.' }
  if (Invoke-ReleaseGit status --porcelain) { throw 'Commit changes and review the entire outgoing diff first.' }
  $main = (Get-ReleaseApi commits/main).sha
  Invoke-ReleaseGit merge-base --is-ancestor $main $commit
  if ($WaitForRelease -and ((Invoke-ReleaseGit show "$($main):VERSION") -cne $WaitForRelease -or
      (Invoke-ReleaseGit rev-parse --verify "refs/tags/$WaitForRelease^{commit}") -cne $main)) {
    throw 'Previous product tag must identify the reviewed main commit.'
  }
  if ($key -cle (Get-SkinReleaseKey (Invoke-ReleaseGit show "$($main):VERSION"))) { throw 'No version increase on main.' }
  if (Invoke-ReleaseGit ls-remote origin "refs/tags/$Version") { throw 'Remote tag exists. Check it and use -Resume.' }
  & "$PSScriptRoot\test-release-checks.ps1" -Parent "$root\BuildCache\scratch"
  & "$PSScriptRoot\build-windows-local.ps1" -StorageRoot $root -RunTests
  # Allow local regression to overlap the previous CI run. Neither the new tag
  # nor main can advance while that publication is incomplete.
  if ($WaitForRelease) {
    Write-Host "Waiting for the previous public release $WaitForRelease"
    $until = [datetime]::UtcNow.AddMinutes(45)
    do {
      $prior = Get-ReleaseApi releases/latest
      if ((Get-SkinReleaseKey $prior.tag_name) -cgt (Get-SkinReleaseKey $WaitForRelease)) {
        throw 'A different version has already been published.'
      }
      if ($prior.tag_name -ceq $WaitForRelease) { break }
      if ([datetime]::UtcNow -ge $until) { throw 'Previous release not confirmed. No push was attempted.' }
      Start-Sleep -Seconds 30
    } while ($true)
    if ($prior.draft -or $prior.prerelease -or !$prior.published_at -or $prior.target_commitish -cne $main -or
        $prior.assets.Count -ne 3 -or @($prior.assets | Where-Object state -cne 'uploaded').Count -gt 0 -or
        (Get-ReleaseApi commits/main).sha -cne $main) {
      throw 'The previous release or its source changed during testing.'
    }
    $previousPackage = Get-SkinLocalPackage "$root\Versions\LocalBuilds" $main
    if ($previousPackage.Version -cne $WaitForRelease) { throw 'Unexpected previous build.' }
    Assert-SkinReleaseAssets $prior @(Get-SkinPackageAssets $previousPackage) $WaitForRelease $main
    $latest = $prior.tag_name
  }
  if ((Invoke-ReleaseGit rev-parse HEAD) -cne $commit -or (Invoke-ReleaseGit status --porcelain)) { throw 'Source changed while testing.' }
  if (!(Invoke-ReleaseGit tag --list $Version)) { Invoke-ReleaseGit tag -a $Version $commit -m "codex dream skin $Version" }
}
if ((Invoke-ReleaseGit rev-parse --verify "refs/tags/$Version^{commit}") -cne $commit) { throw 'Incorrect local tag.' }
$package = Get-SkinLocalPackage "$root\Versions\LocalBuilds" $commit
if ($package.Version -cne $Version) { throw 'Wrong local package.' }
if (!$Resume) {
  Invoke-ReleaseGit -c push.followTags=false push --atomic origin "$($commit):refs/heads/main" "refs/tags/$Version"
}
Assert-ReleaseRefs
Write-Host "Waiting for Windows CI for $commit"
$runId = Wait-ReleaseRun
Write-Host "Passed: $url/actions/runs/$runId"
$stage = New-SkinBuildStage "$root\BuildCache\scratch"
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
try {
  $env:TEMP = $env:TMP = $stage.Path
  $artifact = Join-Path $stage.Path 'ci'
  if ($ArtifactArchive) {
    $archive = Assert-SkinLocalPath $ArtifactArchive
    $records = (Get-ReleaseApi "actions/runs/$runId/artifacts?name=codex-dream-skin-windows").artifacts
    if ($records.Count -ne 1 -or $records[0].expired -or $records[0].name -cne 'codex-dream-skin-windows' -or
        $records[0].workflow_run.id -ne $runId -or $records[0].workflow_run.head_sha -cne $commit -or
        (Get-Item -LiteralPath $archive).Length -ne $records[0].size_in_bytes -or
        $records[0].digest -ne "sha256:$((Get-FileHash -LiteralPath $archive).Hash)") {
      throw 'The archive must match the live artifact of this successful run.'
    }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $artifact)
  } else {
    Invoke-ReleaseGh run download $runId --repo $repo --name codex-dream-skin-windows --dir $artifact
  }
  $files = @(Get-SkinReleaseFiles $package $artifact)
  $files | Select-Object Name,Size,Digest | Format-List
  $release = Get-ProductRelease
  if (!$Publish) {
    if ($release) { Assert-SkinReleaseAssets $release $files $Version $commit -AllowPartial:$release.draft }
    Write-Host 'Verification only. Git and GitHub have not been changed.'
    return
  }
  if (!$release) {
    Assert-ReleaseRefs
    if ($latest -ceq $Version) { throw 'Could not find the current public release.' }
    $notes = $notes.Replace("($Version-en.md)", "($url/blob/$Version/docs/releases/$Version-en.md)")
    $notes = $notes.Replace('(../', "($url/blob/$Version/docs/")
    $previous = Invoke-ReleaseGit show HEAD^:VERSION
    if ($previous -cne $latest -and $previous -cne $Version -and (Get-SkinReleaseKey $previous) -cgt (Get-SkinReleaseKey $latest)) {
      $notes += [Environment]::NewLine + [Environment]::NewLine + "本次安装包也包含 [$previous 的改进]($url/blob/$Version/docs/releases/$previous.md)。"
    }
    $notes += @"


可从「设置 → 软件更新」升级。首次安装请下载 ``$($files[1].Name)``。

由 [PascalePaF](https://github.com/PascalePaF) 维护，基于 [CCDawn/Codex-Dynamic-Skin](https://github.com/CCDawn/Codex-Dynamic-Skin) 定制。

[完整变更]($url/compare/$latest...$Version) · [Windows 测试]($url/actions/runs/$runId)
"@
    $file = Join-Path $stage.Path 'notes.md'
    Set-Content -LiteralPath $file -Value $notes -Encoding utf8
    Invoke-ReleaseGh release create $Version --repo $repo --verify-tag --target $commit --draft --title "codex dream skin $Version" --notes-file $file
    $release = Get-ProductRelease
  }
  if ($release.draft) {
    Assert-SkinReleaseAssets $release $files $Version $commit -AllowPartial
    foreach ($file in $files) {
      if (!($release.assets | Where-Object name -CEQ $file.Name)) {
        Invoke-ReleaseGh release upload $Version $file.Path --repo $repo
      }
    }
    $draft = Get-ReleaseApi "releases/$($release.id)"
    Assert-SkinReleaseAssets $draft $files $Version $commit
    Assert-ReleaseRefs
    if (!$draft.draft -or (Get-ReleaseApi releases/latest).tag_name -cne $latest -or $latest -ceq $Version) {
      throw 'Release state changed. Recheck before publishing.'
    }
    Invoke-ReleaseGh release edit $Version --repo $repo --draft=false --latest
  }
  $public = Get-ReleaseApi releases/latest
  Assert-SkinReleaseAssets $public $files $Version $commit
  if ($public.draft -or !$public.published_at -or $public.id -ne $release.id) { throw 'Expected a public latest release.' }
  foreach ($asset in $public.assets) {
    Test-SkinPublicAsset $asset
  }
  Write-Host "Published and verified: $($public.html_url)"
} finally {
  $env:TEMP = $oldTemp
  $env:TMP = $oldTmp
  Clear-SkinBuildStage $stage
}
