# Confirm bytes served by the public download route, independently of API metadata.
function Assert-SkinDownload([IO.Stream]$Stream, $Asset, [Threading.CancellationToken]$Token) {
  $hash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
  try {
    $buffer = [byte[]]::new(131072)
    $size = [long]0
    while (($count = $Stream.ReadAsync($buffer,0,$buffer.Length,$Token).GetAwaiter().GetResult()) -gt 0) {
      $size += $count
      if ($size -gt $Asset.size) { throw 'Oversized public download.' }
      $hash.AppendData($buffer,0,$count)
    }
    $digest = 'sha256:' + [Convert]::ToHexString($hash.GetHashAndReset()).ToLowerInvariant()
    if ($size -ne $Asset.size -or $digest -cne $Asset.digest) { throw 'Public download digest or size mismatch.' }
  } finally { $hash.Dispose() }
}

function Test-SkinPublicAsset($Asset) {
  $client = [Net.Http.HttpClient]::new()
  try {
    $client.DefaultRequestHeaders.UserAgent.ParseAdd('codex-dream-skin-release-check/1.0')
    for ($attempt = 1; $attempt -le 3; $attempt++) {
      $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(4))
      $response = $null
      try {
        $response = $client.GetAsync([uri]$Asset.browser_download_url,
          [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $timeout.Token).GetAwaiter().GetResult()
        if ($response.StatusCode -ne 200 -or $response.RequestMessage.RequestUri.Scheme -cne 'https') {
          throw 'Public asset not available yet.'
        }
        $stream = $response.Content.ReadAsStreamAsync($timeout.Token).GetAwaiter().GetResult()
        Assert-SkinDownload $stream $Asset $timeout.Token
        Write-Host "Verified public download: $($Asset.name) ($($Asset.size) bytes)"
        return
      } catch {
        if ($attempt -eq 3 -or $_.Exception.Message -match 'digest|Oversized') {
          throw "Could not verify public download: $($Asset.name)"
        }
        Start-Sleep -Seconds (4 * $attempt)
      } finally {
        if ($response) { $response.Dispose() }
        $timeout.Dispose()
      }
    }
  } finally { $client.Dispose() }
}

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

# This exception is deliberately limited to a resumed, already tagged build.
# Require a linear path with exclusively documentation changes in every commit,
# including changes later reverted. The tag, artifact and CI identity stay fixed.
function Assert-SkinReleaseHistory([string]$Commit, [string]$Main, [string[]]$History) {
  $cursor = $Main
  $docs = 0
  foreach ($line in $History) {
    if (!$line) { continue }
    if ($line -cmatch '^commit:([a-f0-9]{40}) parent:([a-f0-9]{40})$') {
      if ($Matches[1] -cne $cursor -or $cursor -ceq $Commit) { throw 'Unexpected release ancestry.' }
      $cursor = $Matches[2]
      continue
    }
    if ($line -cnotmatch '^(README(\.en)?\.md|AGENTS\.md|docs/(?:[a-zA-Z0-9_-]+/)*[a-zA-Z0-9_.-]+\.md)$') {
      throw 'Unexpected release history. Only documentation may advance during a resume.'
    }
    $docs++
  }
  if ($cursor -cne $Commit -or $docs -eq 0) { throw 'Unexpected release ancestry.' }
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

# Use only a package already verified by Get-SkinLocalPackage. No executable
# paths are taken from the installation manifest or release metadata.
function Get-SkinPackageAssets($Package) {
  $hashes = $Package.Content.Split('/')
  for ($i = 0; $i -lt 3; $i++) {
    $name = $Package.Names[$i]
    $path = Assert-SkinLocalPath (Join-Path $Package.Path $name)
    [pscustomobject]@{ Name = $name; Path = $path; Size = (Get-Item -LiteralPath $path).Length; Digest = "sha256:$($hashes[$i])" }
  }
}

function Assert-SkinInstalledBuild([string]$Root, $Package) {
  $rootPath = (Assert-SkinLocalPath $Root).TrimEnd('\')
  $manifest = Assert-SkinLocalPath (Join-Path $rootPath 'codex-dream-skin.install.json')
  $info = Get-Item -LiteralPath $manifest -ErrorAction Stop
  if ($info.PSIsContainer -or $info.Length -gt 32768) { throw 'Invalid install record.' }
  $original = (Get-FileHash -LiteralPath $manifest).Hash
  $record = Get-Content -LiteralPath $manifest -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable -ErrorAction Stop
  $owned = @('payload\CodexDreamSkinManager.exe','codex-dream-skin.setup.exe','codex-dream-skin.ico','codex-dream-skin.LICENSE.txt')
  if ($record.Schema -ne 1 -or $record.Product -cne 'PascalePaF.codex-dream-skin.native' -or
      $record.InstallationId -cnotmatch '^[a-f0-9]{32}$' -or $record.Root -ne $rootPath -or
      $record.Version -cne $Package.Version -or $record.Files -isnot [Collections.IDictionary] -or
      $record.Files.Count -ne $owned.Count) { throw 'Unexpected installation identity.' }
  $hashes = $Package.Content.Split('/')
  for ($i = 0; $i -lt $owned.Count; $i++) {
    $name = $owned[$i]
    $file = Assert-SkinLocalPath (Join-Path $rootPath $name)
    $entry = $record.Files[$name]
    if (!$entry -or $entry.Sha256 -cnotmatch '^[0-9a-f]{64}$' -or
        ($i -lt 2 -and $entry.Sha256 -cne $hashes[$i]) -or $entry.Length -lt 1 -or $entry.Length -gt 512MB -or
        (Get-Item -LiteralPath $file).Length -ne $entry.Length -or (Get-FileHash -LiteralPath $file).Hash -ne $entry.Sha256) {
      throw "Installed file differs from the verified build or its manifest: $name"
    }
  }
  if ((Get-FileHash -LiteralPath $manifest).Hash -ne $original) { throw 'Installation changed during verification.' }
  Write-Host "Verified $($Package.Version) installed files, manager build $($hashes[0].Substring(0,12))"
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

function Assert-SkinRegistrationValues($Record, [System.Collections.IDictionary]$Values, [string]$View) {
  if ($Values['ProductId'] -cne $Record.Product -or $Values['InstallationId'] -cne $Record.InstallationId -or
      $Values['DisplayName'] -cne 'codex dream skin' -or $Values['InstallLocation'] -ne $Record.Root -or
      $Values['DisplayVersion'] -cne $Record.Version -or
      $Values['UninstallString'] -ne ('"' + (Join-Path $Record.Root 'codex-dream-skin.setup.exe') + '" --uninstall')) {
    throw "Installation identity, version or uninstall command mismatch in $View."
  }
}

# Verify the OS view independently. A terminal launched by another application
# can see a different HKCU value even when both refer to the same Windows SID.
function Assert-SkinWindowsRegistration([string]$Root, [string]$Version) {
  $folder = Assert-SkinLocalPath $Root
  $record = Get-Content -Raw -LiteralPath (Assert-SkinLocalPath (Join-Path $folder 'codex-dream-skin.install.json')) | ConvertFrom-Json
  if ($record.Root -ne $folder -or $record.Version -cne $Version -or $record.Product -cne 'PascalePaF.codex-dream-skin.native') {
    throw 'Unexpected install record during registry verification.'
  }
  $base = 'Software\Microsoft\Windows\CurrentVersion\Uninstall'
  $sub = "$base\PascalePaF.codex-dream-skin"
  $old = "$base\{DCCDAF1A-9ACD-4AAB-B55B-DF17EB2CDA2E}_is1"
  $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
  $os = @{}; $session = @{}
  $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($sub)
  if (!$key) { throw 'Missing current-user registration.' }
  try {
    foreach ($field in 'DisplayName','ProductId','InstallationId','InstallLocation','DisplayVersion','UninstallString') {
      $session[$field] = $key.GetValue($field,$null,[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
      $result = Invoke-CimMethod -Namespace root/default -ClassName StdRegProv -MethodName GetStringValue -Arguments @{
        hDefKey=[uint32]2147483651; sSubKeyName="$sid\$sub"; sValueName=$field
      }
      if ($result.ReturnValue -ne 0) { throw "Could not verify system registration for $field." }
      $os[$field] = $result.sValue
    }
  } finally { $key.Dispose() }
  Assert-SkinRegistrationValues $record $os 'Windows'
  Assert-SkinRegistrationValues $record $session 'the current process registry view'
  $prior = Invoke-CimMethod -Namespace root/default -ClassName StdRegProv -MethodName GetStringValue -Arguments @{
    hDefKey=[uint32]2147483651; sSubKeyName="$sid\$old"; sValueName='InstallLocation'
  }
  if ($prior.ReturnValue -notin 0,2) { throw 'Could not verify the legacy registration.' }
  if ($prior.ReturnValue -eq 0 -and $prior.sValue.TrimEnd('\') -eq $folder) { throw 'Stale Inno uninstall entry for this installation.' }
  Write-Host "Verified $Version in Windows and current process, including uninstall command"
}
