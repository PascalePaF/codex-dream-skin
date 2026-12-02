function Assert-ReleaseArtifactPath([string]$Path) {
  if (-not [IO.Path]::IsPathRooted($Path) -or $Path.StartsWith('\\')) { throw 'An absolute local artifact path is required.' }
  $cursor = [IO.Path]::GetFullPath($Path)
  while ($cursor) {
    if ((Test-Path -LiteralPath $cursor) -and (((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) { throw 'Reparse artifact paths are not accepted.' }
    $cursor = [IO.Path]::GetDirectoryName($cursor)
  }
}
function Publish-LocalReleaseArtifacts {
  param(
    [Parameter(Mandatory=$true)][string]$StageDirectory,
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [Parameter(Mandatory=$true)][string[]]$Names
  )
  Assert-ReleaseArtifactPath $StageDirectory
  Assert-ReleaseArtifactPath $OutputDirectory
  $hashes = @{}
  foreach ($name in $Names) {
    if ([IO.Path]::GetFileName($name) -cne $name -or $name.Contains(':') -or $name -in @('.','..') -or $hashes.ContainsKey($name)) { throw 'Invalid artifact name.' }
    $path = Join-Path $StageDirectory $name
    Assert-ReleaseArtifactPath $path
    $hashes[$name] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
  }
  $created = [Collections.Generic.List[string]]::new()
  try {
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    foreach ($name in $Names) {
      $source = Join-Path $StageDirectory $name
      $destination = Join-Path $OutputDirectory $name
      Assert-ReleaseArtifactPath $source
      Assert-ReleaseArtifactPath $destination
      if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -cne $hashes[$name]) { throw 'A staged artifact changed.' }
      [IO.File]::Move($source,$destination)
      $created.Add($name)
    }
  } catch {
    $publicationError = $_
    foreach ($name in $created) {
      $path = Join-Path $OutputDirectory $name
      try {
        Assert-ReleaseArtifactPath $path
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ceq $hashes[$name]) { Remove-Item -LiteralPath $path -Force }
        else { Write-Warning "A changed artifact was retained for review: $name" }
      } catch { Write-Warning "An artifact was retained for review: $name" }
    }
    throw $publicationError
  }
}
