# A matching SDK version alone does not pin the runtime used by the compiler.
# Use the same Microsoft archive as CI, with an isolated host on each build.
function Expand-SkinBuildSdk($Stage, [string]$Cache, $Inputs) {
  $version = $Inputs.sdkVersion
  if ($version -cnotmatch '^\d+\.\d+\.\d+$' -or $Inputs.sdkArchiveSha512 -notmatch '^[a-f0-9]{128}$') {
    throw 'Invalid SDK identity.'
  }
  $name = "dotnet-sdk-$version-win-x64.zip"
  $archive = Assert-SkinLocalPath (Join-Path $Cache $name)
  if (!(Test-Path -LiteralPath $archive)) {
    $part = Join-Path $Stage.Path $name
    Invoke-WebRequest "https://builds.dotnet.microsoft.com/dotnet/Sdk/$version/$name" -OutFile $part -TimeoutSec 600
    if ((Get-FileHash -LiteralPath $part -Algorithm SHA512).Hash -ne $Inputs.sdkArchiveSha512) { throw 'Unexpected SDK download.' }
    [IO.File]::Move($part, $archive)
  }
  $sdk = Assert-SkinLocalPath (Join-Path $Stage.Path 'sdk')
  $stream = [IO.File]::OpenRead($archive)
  try {
    if ((Get-FileHash -InputStream $stream -Algorithm SHA512).Hash -ne $Inputs.sdkArchiveSha512) {
      throw 'Pinned Microsoft SDK archive changed.'
    }
    $stream.Position = 0
    # Track just the public certificate bundles inside this verified SDK.
    # Unknown or changed PEM files must still stop ordinary stage cleanup.
    $roots = @{}
    $zip = [IO.Compression.ZipArchive]::new($stream, 'Read', $true)
    try {
      foreach ($file in 'codesignctl.pem','timestampctl.pem') {
        $relative = "sdk/$version/trustedroots/$file"
        $entry = $zip.GetEntry($relative)
        if ($entry) {
          $data = $entry.Open()
          try { $roots[$relative] = (Get-FileHash -InputStream $data).Hash }
          finally { $data.Dispose() }
        }
      }
    } finally { $zip.Dispose() }
    $Stage | Add-Member -NotePropertyName SdkRoots -NotePropertyValue $roots
    $stream.Position = 0
    [IO.Compression.ZipFile]::ExtractToDirectory($stream, $sdk)
  } finally { $stream.Dispose() }
  return $sdk
}

function Remove-SkinSdkRootCopies($Stage) {
  if (!$Stage.PSObject.Properties['SdkRoots']) { return }
  if (!$Stage.Lease.CanWrite -or $Stage.Path -cne (Join-Path $Stage.Parent "stage-$($Stage.Id)") -or
      $Stage.Lease.Name -cne (Join-Path $Stage.Path '.build-lease')) { throw 'Expected an owned SDK build stage.' }
  foreach ($relative in $Stage.SdkRoots.Keys) {
    if ($relative -cnotmatch '^sdk/\d+\.\d+\.\d+/trustedroots/(codesignctl|timestampctl)\.pem$') { throw 'Unexpected SDK root.' }
    $path = Assert-SkinLocalPath (Join-Path $Stage.Path "sdk/$relative")
    if ([IO.File]::Exists($path) -and (Get-FileHash -LiteralPath $path).Hash -eq $Stage.SdkRoots[$relative]) {
      [IO.File]::Delete($path)
    }
  }
}
