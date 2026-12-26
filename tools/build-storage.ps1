# The SDK's first run can append the temporary CLI home to the user's PATH.
# Scope this setting to the current process and restore it even on failure.
function Enter-SkinDotNetBuild {
  $previous = [Environment]::GetEnvironmentVariable('DOTNET_ADD_GLOBAL_TOOLS_TO_PATH', 'Process')
  [Environment]::SetEnvironmentVariable('DOTNET_ADD_GLOBAL_TOOLS_TO_PATH', '0', 'Process')
  return $previous
}

function Exit-SkinDotNetBuild([AllowNull()]$Previous) {
  # A null passed through the .NET string overload can become an empty value.
  $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $Previous
}

# Compare both executables with an independently reviewed pair before running
# Setup. Never read the expected hashes from the binaries being built.
function Assert-SkinReviewedExecutables([string]$Manager, [string]$Setup, [hashtable]$Review) {
  foreach ($kind in 'Manager','Setup') {
    $expected = $Review[$kind]
    if ($expected -isnot [string] -or $expected -notmatch '\A[0-9A-Fa-f]{64}\z') {
      throw "Missing or invalid reviewed $kind SHA-256."
    }
    $path = if ($kind -eq 'Manager') { $Manager } else { $Setup }
    if ((Get-FileHash -LiteralPath (Assert-SkinLocalPath $path) -Algorithm SHA256 -ErrorAction Stop).Hash -ne $expected) {
      throw "$kind differs from the reviewed SHA-256."
    }
  }
}

# Per-invocation build scratch only. Never adopt an existing folder based on its age or name.
function Assert-SkinLocalPath([string]$Path) {
  if ($Path -notmatch '^[a-zA-Z]:[\\/]' -or $Path.Substring(2).Contains(':')) { throw 'Use an absolute local build path.' }
  $full = [IO.Path]::GetFullPath($Path)
  $cursor = $full
  while ($cursor) {
    if ([IO.File]::Exists($cursor) -or [IO.Directory]::Exists($cursor)) {
      if ([IO.File]::GetAttributes($cursor) -band [IO.FileAttributes]::ReparsePoint) { throw "Link in build path: $cursor" }
    } elseif (Get-Item -LiteralPath $cursor -Force -ErrorAction SilentlyContinue) {
      throw "Unresolvable build path: $cursor"
    }
    $cursor = [IO.Path]::GetDirectoryName($cursor)
  }
  return $full
}

function New-SkinBuildStage([string]$Parent) {
  $root = Assert-SkinLocalPath $Parent
  $null = [IO.Directory]::CreateDirectory($root)
  $id = [guid]::NewGuid().ToString('N')
  $path = Join-Path $root "stage-$id"
  New-Item -ItemType Directory -Path $path -ErrorAction Stop | Out-Null
  $null = Assert-SkinLocalPath $path
  $ticket = [IO.File]::Open((Join-Path $path '.build-lease'), 'CreateNew', 'ReadWrite', 'None')
  return [pscustomobject]@{ Parent = $root; Id = $id; Path = $path; Lease = $ticket }
}

function Clear-SkinBuildStage($Stage) {
  # Only the live owner can release a stage. A stale path or copied marker is insufficient.
  $lease = $Stage.Lease
  try {
    if ($Stage.Id -cnotmatch '^[a-f0-9]{32}$' -or !$lease.CanWrite -or
        $Stage.Path -cne (Join-Path $Stage.Parent "stage-$($Stage.Id)") -or
        $lease.Name -cne (Join-Path $Stage.Path '.build-lease')) { throw 'Not an owned build stage.' }
    $path = Assert-SkinLocalPath $Stage.Path
    $pending = [Collections.Generic.Stack[string]]::new()
    $dirs = [Collections.Generic.Stack[string]]::new()
    $files = [Collections.Generic.List[string]]::new()
    $pending.Push($path)
    while ($pending.Count) {
      $dir = $pending.Pop()
      $dirs.Push($dir)
      foreach ($item in [IO.DirectoryInfo]::new($dir).EnumerateFileSystemInfos()) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint -or
            !$item.FullName.StartsWith($path + '\', [StringComparison]::OrdinalIgnoreCase) -or
            $item.Name -in '.git','.local-evidence','manager-settings.json' -or
            (Test-SkinProtectedStageItem $item)) {
          throw "Unexpected entry in build stage: $($item.Name)"
        }
        if ($item -is [IO.DirectoryInfo]) { $pending.Push($item.FullName) }
        elseif ($item.FullName -ne $lease.Name) { $files.Add($item.FullName) }
      }
    }
    foreach ($file in $files) {
      $null = Assert-SkinLocalPath $file
      [IO.File]::Delete($file)
    }
    $marker = Assert-SkinLocalPath $lease.Name
    $lease.Dispose()
    [IO.File]::Delete($marker)
    while ($dirs.Count) { [IO.Directory]::Delete((Assert-SkinLocalPath $dirs.Pop()), $false) }
  } finally { $lease.Dispose() }
}

function Test-SkinProtectedStageItem([IO.FileSystemInfo]$Item) {
  # Path.GetRandomFileName may accidentally produce an empty 8.3 directory
  # ending in .snk. Never accept a key file, a nonempty directory or a link.
  if ($Item.Extension -notin '.pfx','.p12','.pem','.snk','.key','.kdbx') { return $false }
  if ($Item -isnot [IO.DirectoryInfo] -or $Item.Name -cnotmatch '^[a-z0-9]{8}\.snk$' -or
      ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $true }
  return [bool]($Item.EnumerateFileSystemInfos() | Select-Object -First 1)
}
