# The same numeric ordering as GitHubUpdateVersion in the Windows manager.
function Get-SkinReleaseKey([string]$Tag) {
  if ($Tag -cnotmatch '^V(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})(?:\.([AB])([1-9][0-9]{0,8}))?\z') {
    throw "Invalid product tag: $Tag"
  }
  return '{0:D9}.{1:D9}.{2:D9}.{3}.{4:D9}' -f [int]$Matches[1],[int]$Matches[2],[int]$Matches[3],[string]$Matches[4],[int]$Matches[5]
}

function Assert-SkinReleaseRun($Run, [string]$Commit) {
  if ($Run.head_sha -cne $Commit -or $Run.head_branch -cne 'main' -or $Run.event -cne 'push' -or
      $Run.head_repository.full_name -cne 'PascalePaF/codex-dream-skin' -or $Run.path -cne '.github/workflows/ci.yml' -or
      $Run.status -cne 'completed' -or $Run.conclusion -cne 'success' -or "$($Run.id)" -cnotmatch '^[1-9][0-9]+$') {
    throw 'Expected a successful Windows CI push run for this exact main commit.'
  }
}

# Compare the artifact against the independent local build, including the Setup
# test receipt. Expose only the three public files. Never upload a directory glob.
function Get-SkinReleaseFiles($Package, [string]$Artifact) {
  $hashes = $Package.Content.Split('/')
  $manager = Assert-SkinLocalPath "$Artifact\manager\CodexDreamSkinManager.exe"
  if ((Get-FileHash -LiteralPath $manager).Hash -ne $hashes[0]) { throw 'CI manager differs from local manager.' }
  for ($i = 0; $i -lt $Package.Names.Count; $i++) {
    $name = $Package.Names[$i]
    $path = Assert-SkinLocalPath "$Artifact\setup\$name"
    $size = (Get-Item -LiteralPath $path).Length
    if ($size -le 0 -or $size -gt 512MB -or (Get-FileHash -LiteralPath $path).Hash -ne $hashes[$i]) {
      throw "CI and local builds differ: $name"
    }
    if ($i -lt 3) {
      [pscustomobject]@{ Name = $name; Path = $path; Size = $size; Digest = "sha256:$($hashes[$i])" }
    }
  }
}

function Assert-SkinReleaseAssets($Release, $Files, [string]$Tag, [string]$Commit, [switch]$AllowPartial) {
  if ($Release.tag_name -cne $Tag -or $Release.target_commitish -cne $Commit -or $Release.prerelease -ne $false -or
      $Files.Count -ne 3 -or (!$AllowPartial -and $Release.assets.Count -ne 3) -or ($AllowPartial -and !$Release.draft)) {
    throw 'Unexpected release identity, status or asset count.'
  }
  $seen = @{}
  foreach ($asset in $Release.assets) {
    $expected = @($Files | Where-Object Name -CEQ $asset.name)
    $url = "https://github.com/PascalePaF/codex-dream-skin/releases/download/$Tag/$($asset.name)"
    if ($expected.Count -ne 1 -or $seen[$asset.name] -or $asset.state -cne 'uploaded' -or
        $asset.size -ne $expected[0].Size -or $asset.digest -cne $expected[0].Digest -or
        (!$Release.draft -and $asset.browser_download_url -cne $url)) {
      throw "Unexpected or inconsistent release asset: $($asset.name)"
    }
    $seen[$asset.name] = $true
  }
}
