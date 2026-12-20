# A rotating store for this build command only. No scans of other downloads,
# installations, version folders or user-selected output directories.
function Get-SkinLocalPackage([string]$Root, [string]$Commit) {
  if ($Commit -cnotmatch '^[0-9a-f]{40}$') { throw 'Invalid release commit.' }
  $path = Assert-SkinLocalPath (Join-Path $Root $Commit)
  $receipt = Assert-SkinLocalPath (Join-Path $path 'local-build.json')
  $info = Get-Item -LiteralPath $receipt -Force -ErrorAction Stop
  if ($info.PSIsContainer -or $info.Length -gt 8192) { throw 'Not a local build receipt.' }
  $receiptHash = (Get-FileHash -LiteralPath $receipt).Hash
  $record = Get-Content -LiteralPath $receipt -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable -ErrorAction Stop
  if ($record.schema -cne 'dream-skin/local-package/v1' -or $record.commit -cne $Commit -or
      $record.version -cnotmatch '^V\d+\.\d+\.\d+(\.[AB]\d+)?$' -or
      $record.files -isnot [Collections.IDictionary] -or $record.files.Count -ne 4) { throw 'Invalid local package identity.' }
  $version = $record.version
  $names = @("codex-dream-skin-$version-win-x64.exe", "codex-dream-skin-setup-$version-win-x64.exe", 'SHA256SUMS.txt', 'build-inputs.json')
  if (@(Get-ChildItem -LiteralPath $path -Force).Count -ne 5) { throw 'Unexpected local package contents.' }
  foreach ($name in $names) {
    $file = Assert-SkinLocalPath (Join-Path $path $name)
    if ($record.files[$name] -isnot [string] -or $record.files[$name] -cnotmatch '^[a-f0-9]{64}$' -or
        (Get-FileHash -LiteralPath $file).Hash -ne $record.files[$name]) {
      throw "Unverified build artifact: $name"
    }
  }
  if ((Get-Item -LiteralPath "$path\build-inputs.json").Length -gt 16384 -or
      (Get-Item -LiteralPath "$path\SHA256SUMS.txt").Length -gt 2048) { throw 'Excessive local package metadata.' }
  $proof = Get-Content -LiteralPath "$path\build-inputs.json" -Raw | ConvertFrom-Json -ErrorAction Stop
  $sums = @(Get-Content -LiteralPath "$path\SHA256SUMS.txt")
  if ($proof.SelfTestsPassed -isnot [bool] -or !$proof.SelfTestsPassed -or $proof.Version -cne $version -or
      $proof.Inputs.ManagerSha256 -ne $record.files[$names[0]] -or $sums.Count -ne 2 -or
      (Get-FileHash -LiteralPath $receipt).Hash -ne $receiptHash) { throw 'Inconsistent build record.' }
  foreach ($name in $names[0..1]) {
    if ($sums -cnotcontains "$($record.files[$name])  $name") { throw 'Invalid package checksums.' }
  }
  return [pscustomobject]@{ Path = $path; Commit = $Commit; Version = $version; Created = $info.CreationTimeUtc
    ReceiptHash = $receiptHash; Names = $names; Content = ($names | ForEach-Object { $record.files[$_] }) -join '/' }
}

function Limit-SkinLocalPackages([string]$Root, [string]$Current, [int]$Keep, [string]$InstalledVersion) {
  if ($Keep -lt 2) { throw 'Keep the current package and at least one fallback.' }
  $latest = Get-SkinLocalPackage $Root $Current
  $retained = @{ $latest.Content = $latest }
  $others = foreach ($item in Get-ChildItem -Directory -LiteralPath $Root -Force) {
    if ($item.Name -ceq $Current -or $item.Name -cnotmatch '^[a-f0-9]{40}$') { continue }
    try { Get-SkinLocalPackage $Root $item.Name }
    catch { Write-Warning "Preserving unfamiliar or modified package $($item.Name)." }
  }
  foreach ($old in $others | Sort-Object Created -Descending) {
    $equivalent = $retained[$old.Content]
    if (!$equivalent -and ($retained.Count -lt $Keep -or $InstalledVersion -eq $old.Version)) {
      $retained[$old.Content] = $old
      continue
    }
    # A package is eligible only when its sources are still on a local branch or tag.
    $refs = git -C $PSScriptRoot for-each-ref "--contains=$($old.Commit)" '--format=%(refname)' refs/heads refs/tags
    if ($LASTEXITCODE -or !$refs) { continue }
    try {
      $again = Get-SkinLocalPackage $Root $old.Commit
      if ($again.ReceiptHash -ne $old.ReceiptHash) { continue }
      if ($equivalent -and (Get-SkinLocalPackage $Root $equivalent.Commit).Content -cne $old.Content) { continue }
      # No recursive deletion. Only the four exact names and their receipt.
      foreach ($name in $again.Names + 'local-build.json') {
        [IO.File]::Delete((Assert-SkinLocalPath (Join-Path $again.Path $name)))
      }
      [IO.Directory]::Delete((Assert-SkinLocalPath $again.Path), $false)
    } catch { Write-Warning "Could not retire local package $($old.Commit): $_" }
  }
}
