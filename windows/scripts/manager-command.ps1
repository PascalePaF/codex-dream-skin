[CmdletBinding()]
param(
  [Parameter(Mandatory = $true)]
  [ValidateSet('SetWallpaper', 'SetReveal', 'Pause', 'Resume', 'Status', 'ConnectionStatus', 'LauncherInfo', 'NativeClientInfo', 'ListThemes', 'SaveTheme', 'UseTheme', 'ReadTheme', 'ListWallpaperEngine', 'UseWallpaperEngine', 'UseSceneStream')]
  [string]$Action,
  [string]$Path,
  [string]$Name,
  [string]$ThemeId,
  [string]$SteamLibraryPath,
  [string]$StreamUrl,
  [ValidateRange(0, 100)]
  [int]$Percent = 100,
  [string]$StateRoot = (Join-Path $env:LOCALAPPDATA 'CodexDreamSkin')
)

$ErrorActionPreference = 'Stop'
$utf8Output = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8Output
$OutputEncoding = $utf8Output
. (Join-Path $PSScriptRoot 'common-windows.ps1')
. (Join-Path $PSScriptRoot 'theme-windows.ps1')

$paths = Get-DreamSkinThemePaths -StateRoot $StateRoot

function ConvertTo-DreamSkinManagerThemeResult {
  param(
    [Parameter(Mandatory = $true)][string]$Action,
    [Parameter(Mandatory = $true)][object]$LoadedTheme
  )
  [pscustomobject]@{
    action = $Action
    themeId = "$($LoadedTheme.Theme.id)"
    name = "$($LoadedTheme.Theme.name)"
    mediaPath = $LoadedTheme.MediaPath
    mediaType = $LoadedTheme.MediaType
    source = if ($LoadedTheme.Theme.media -and $LoadedTheme.Theme.media.source) {
      "$($LoadedTheme.Theme.media.source)"
    } else { 'managed' }
    reveal = Get-DreamSkinThemeMediaOpacity -Theme $LoadedTheme.Theme
  }
}

function Initialize-DreamSkinManagerThemeStore {
  Initialize-DreamSkinThemeStore -SkillRoot (Split-Path -Parent $PSScriptRoot) `
    -StateRoot $StateRoot | Out-Null
}

function Test-DreamSkinManagerWatcherIdentity {
  param([AllowNull()][object]$State, [AllowNull()][object]$Connection, [int]$Port)
  if ($null -eq $State -or $null -eq $Connection -or -not $State.injectorPid -or
    -not $State.injectorStartedAt -or -not $State.injectorPath -or -not $State.nodePath -or
    [int]$State.port -ne $Port -or "$($State.browserId)" -cne "$($Connection.Identity.BrowserId)") {
    return $false
  }
  # A live PID alone is insufficient: state can outlive both the watcher and
  # its browser. Reuse the registered-package checks before trusting either.
  $stateCodex = Get-DreamSkinCodexInstallFromState -State $State
  if ($null -eq $stateCodex -or
    -not (Test-DreamSkinPathEqual -Left $stateCodex.Executable -Right $Connection.Codex.Executable) -or
    -not (Test-DreamSkinPathEqual -Left $stateCodex.PackageRoot -Right $Connection.Codex.PackageRoot)) {
    return $false
  }
  $processHandle = $null
  try {
    $processId = [int]$State.injectorPid
    $processHandle = Get-Process -Id $processId -ErrorAction SilentlyContinue
    if ($null -eq $processHandle -or $processHandle.HasExited) { return $false }
    $process = Get-CimInstance Win32_Process -Filter "ProcessId = $processId" -ErrorAction SilentlyContinue
    if ($null -eq $process) { return $false }
    $processPath = Get-DreamSkinProcessExecutablePath -ProcessInfo $process
    $commandLine = "$($process.CommandLine)"
    if (-not $processPath -or -not $commandLine -or
      [System.IO.Path]::GetFileName($processPath) -ine 'node.exe' -or
      -not (Test-DreamSkinPathEqual -Left $processPath -Right "$($State.nodePath)") -or
      -not (Test-DreamSkinCommandLineToken -CommandLine $commandLine -Token "$($State.injectorPath)") -or
      -not (Test-DreamSkinCommandLineToken -CommandLine $commandLine -Token '--watch')) {
      return $false
    }
    $portPattern = '(?i)(?:^|\s)--port(?:=|\s+)' + [regex]::Escape("$Port") + '(?=$|\s)'
    $browserPattern = '(?:^|\s)(?i:--browser-id)(?:=|\s+)' +
      [regex]::Escape("$($Connection.Identity.BrowserId)") + '(?=$|\s)'
    return [bool]([regex]::IsMatch($commandLine, $portPattern) -and
      [regex]::IsMatch($commandLine, $browserPattern) -and
      $processHandle.StartTime.ToUniversalTime().ToString('o') -ceq "$($State.injectorStartedAt)" -and
      -not $processHandle.HasExited)
  } catch {
    # An uninspectable or recycled process never counts as a live watcher.
    return $false
  } finally {
    if ($null -ne $processHandle) { $processHandle.Dispose() }
  }
}

switch ($Action) {
  'NativeClientInfo' {
    # Only registered, validated Store installations can receive a native
    # wallpaper. Reading this metadata never launches or configures the app.
    $installs = @(Get-DreamSkinRegisteredCodexInstalls)
    $executables = @($installs | ForEach-Object { $_.Executable } | Sort-Object -Unique)
    $running = $false
    foreach ($install in $installs) {
      if (@(Get-DreamSkinCodexProcesses -Codex $install).Count -gt 0) { $running = $true }
    }
    [pscustomobject]@{
      action = $Action
      executables = $executables
      codexRunning = $running
    } | ConvertTo-Json -Depth 3
  }
  'LauncherInfo' {
    $codex = Get-DreamSkinCodexInstall
    [pscustomobject]@{
      action = $Action
      appUserModelId = $codex.AppUserModelId
      executable = $codex.Executable
    } | ConvertTo-Json
  }
  'ConnectionStatus' {
    # This probe must remain read-only, including when state is missing or
    # corrupt. It neither initializes the theme store nor repairs old state.
    $state = $null
    try { $state = Read-DreamSkinState -Path (Join-Path $StateRoot 'state.json') } catch {}
    $port = 9335
    if ($null -ne $state -and $state.port) { $port = [int]$state.port }
    $connection = Get-DreamSkinVerifiedCdpIdentityForAnyRegistered -Port $port
    $codexRunning = $null -ne $connection
    if (-not $codexRunning) {
      foreach ($install in @(Get-DreamSkinRegisteredCodexInstalls)) {
        if (@(Get-DreamSkinCodexProcesses -Codex $install).Count -gt 0) {
          $codexRunning = $true
          break
        }
      }
    }
    [pscustomobject]@{
      action = $Action
      endpointReady = [bool]($null -ne $connection)
      watcherRunning = [bool](Test-DreamSkinManagerWatcherIdentity -State $state -Connection $connection -Port $port)
      codexRunning = [bool]$codexRunning
      port = $port
    } | ConvertTo-Json
  }
  'SetWallpaper' {
    if (-not $Path) { throw 'SetWallpaper requires -Path.' }
    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $theme = $null
    if (Test-Path -LiteralPath $paths.Active -PathType Container) {
      try {
        $theme = (Read-DreamSkinTheme -ThemeDirectory $paths.Active -SkipImageMetadata).Theme
      } catch {
        $theme = $null
      }
    }
    $result = Set-DreamSkinActiveTheme -ImagePath $fullPath -Theme $theme `
      -Name ([System.IO.Path]::GetFileNameWithoutExtension($fullPath)) -StateRoot $StateRoot -SkipImageArchive
    ConvertTo-DreamSkinManagerThemeResult -Action $Action -LoadedTheme $result |
      ConvertTo-Json -Depth 5
  }
  'SetReveal' {
    $result = Set-DreamSkinActiveThemeMediaOpacity -Opacity ([double]$Percent / 100) `
      -StateRoot $StateRoot
    [pscustomobject]@{
      action = $Action
      percent = $Percent
      reveal = Get-DreamSkinThemeMediaOpacity -Theme $result.Theme
    } | ConvertTo-Json -Depth 5
  }
  'ListThemes' {
    Initialize-DreamSkinManagerThemeStore
    $themes = @(
      Get-DreamSkinSavedThemes -StateRoot $StateRoot -SkipImageMetadata |
        ForEach-Object {
          [pscustomobject]@{
            id = $_.Id
            name = $_.Name
            mediaType = $_.MediaType
          }
        }
    )
    [pscustomobject]@{
      action = $Action
      themes = $themes
    } | ConvertTo-Json -Depth 5
  }
  'SaveTheme' {
    if (-not $Name) { throw 'SaveTheme requires -Name.' }
    Initialize-DreamSkinManagerThemeStore
    ConvertTo-DreamSkinManagerThemeResult -Action $Action `
      -LoadedTheme (Save-DreamSkinCurrentTheme -Name $Name -StateRoot $StateRoot) |
      ConvertTo-Json -Depth 5
  }
  'UseTheme' {
    if (-not $ThemeId) { throw 'UseTheme requires -ThemeId.' }
    Initialize-DreamSkinManagerThemeStore
    $matches = @(
      Get-DreamSkinSavedThemes -StateRoot $StateRoot -SkipImageMetadata |
        Where-Object { $_.Id -ceq $ThemeId }
    )
    if ($matches.Count -ne 1) { throw "Saved theme was not found: $ThemeId" }
    ConvertTo-DreamSkinManagerThemeResult -Action $Action `
      -LoadedTheme (Use-DreamSkinSavedTheme -ThemeDirectory $matches[0].Path -StateRoot $StateRoot -SkipImageArchive) |
      ConvertTo-Json -Depth 5
  }
  'ReadTheme' {
    # Previewing a saved background must not change active-theme or pause state.
    if (-not $ThemeId) { throw 'ReadTheme requires -ThemeId.' }
    $matches = @(
      Get-DreamSkinSavedThemes -StateRoot $StateRoot -SkipImageMetadata |
        Where-Object { $_.Id -ceq $ThemeId }
    )
    if ($matches.Count -ne 1) { throw "Saved theme was not found: $ThemeId" }
    ConvertTo-DreamSkinManagerThemeResult -Action $Action `
      -LoadedTheme (Read-DreamSkinTheme -ThemeDirectory $matches[0].Path) |
      ConvertTo-Json -Depth 5
  }
  'ListWallpaperEngine' {
    $items = @(
      Get-DreamSkinWallpaperEngineProjects -SteamLibraryPath $SteamLibraryPath |
        ForEach-Object {
          [pscustomobject]@{
            workshopId = $_.WorkshopId
            name = $_.Name
            workshopRoot = $_.WorkshopRoot
            projectDirectory = $_.ProjectDirectory
            relativePath = $_.RelativePath
            mediaPath = $_.MediaPath
            mediaType = $_.MediaType
            length = $_.Length
          }
        }
    )
    [pscustomobject]@{
      action = $Action
      items = $items
    } | ConvertTo-Json -Depth 5
  }
  'UseWallpaperEngine' {
    if (-not $Path) { throw 'UseWallpaperEngine requires -Path.' }
    Initialize-DreamSkinManagerThemeStore
    $applyArguments = if (Test-Path -LiteralPath $Path -PathType Leaf) {
      @{ MediaPath = $Path }
    } else {
      @{ ProjectDirectory = $Path }
    }
    ConvertTo-DreamSkinManagerThemeResult -Action $Action `
      -LoadedTheme (Set-DreamSkinActiveWallpaperEngineTheme @applyArguments -Theme $null `
        -Name $Name -StateRoot $StateRoot) |
      ConvertTo-Json -Depth 5
  }
  'UseSceneStream' {
    if (-not $Path -or -not $StreamUrl) {
      throw 'UseSceneStream requires -Path and -StreamUrl.'
    }
    Initialize-DreamSkinManagerThemeStore
    ConvertTo-DreamSkinManagerThemeResult -Action $Action `
      -LoadedTheme (Set-DreamSkinActiveSceneStreamTheme -ScenePath $Path `
        -StreamUrl $StreamUrl -Name $Name -StateRoot $StateRoot) |
      ConvertTo-Json -Depth 5
  }
  'Pause' {
    Set-DreamSkinPaused -Paused $true -StateRoot $StateRoot | Out-Null
    [pscustomobject]@{ action = $Action; paused = $true } | ConvertTo-Json
  }
  'Resume' {
    Set-DreamSkinPaused -Paused $false -StateRoot $StateRoot | Out-Null
    [pscustomobject]@{ action = $Action; paused = $false } | ConvertTo-Json
  }
  'Status' {
    $active = $null
    if (Test-Path -LiteralPath $paths.Active -PathType Container) {
      try {
        $active = Read-DreamSkinTheme -ThemeDirectory $paths.Active -SkipImageMetadata
      } catch {
        $active = $null
      }
    }
    [pscustomobject]@{
      action = $Action
      paused = Test-DreamSkinPaused -StateRoot $StateRoot
      activeTheme = if ($null -ne $active) { $active.Theme.name } else { $null }
      mediaPath = if ($null -ne $active) { $active.MediaPath } else { $null }
      mediaType = if ($null -ne $active) { $active.MediaType } else { $null }
      reveal = if ($null -ne $active) {
        Get-DreamSkinThemeMediaOpacity -Theme $active.Theme
      } else { [double]1 }
    } | ConvertTo-Json -Depth 5
  }
}
