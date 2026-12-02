[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$Root)

$ErrorActionPreference = 'Stop'
# Execute the real entry points with all OS, process, network and write
# boundaries replaced. These fixtures never inspect or launch the user's app.
$commonAst = [System.Management.Automation.Language.Parser]::ParseFile(
  (Join-Path $Root 'scripts\common-windows.ps1'), [ref]$null, [ref]$null)
foreach ($name in @('Assert-DreamSkinPort', 'Test-DreamSkinPathEqual', 'Test-DreamSkinCommandLineToken')) {
  $definition = $commonAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
  }, $true)
  if ($null -eq $definition) { throw "Missing fixture helper: $name" }
  . ([scriptblock]::Create($definition.Extent.Text))
}

function Read-FixtureEntryPoint {
  param([string]$Name, [int]$ExpectedImports)
  $source = [System.IO.File]::ReadAllText((Join-Path $Root "scripts\$Name"))
  $imports = '(?m)^\.\s+\(Join-Path \$PSScriptRoot ''(?:common-windows|theme-windows|localization-windows)\.ps1''\)\r?\n'
  if ([regex]::Matches($source, $imports).Count -ne $ExpectedImports) {
    throw "The fixture could not isolate runtime imports: $Name"
  }
  $source = [regex]::Replace($source, $imports, '')
  $source = $source.Replace('$Injector = Join-Path $PSScriptRoot ''injector.mjs''',
    '$Injector = ''D:\fixture\scripts\injector.mjs''')
  $source = $source.Replace('(Split-Path -Parent $PSScriptRoot)', '''D:\fixture''')
  if ($source.Contains('$PSScriptRoot')) { throw "Unisolated runtime import: $Name" }
  return [scriptblock]::Create($source)
}
$managerBlock = Read-FixtureEntryPoint -Name 'manager-command.ps1' -ExpectedImports 2
$startBlock = Read-FixtureEntryPoint -Name 'start-dream-skin.ps1' -ExpectedImports 3

function Reset-Fixture {
  $script:codex = [pscustomobject]@{
    Executable = 'C:\Program Files\WindowsApps\OpenAI.Codex_fixture\app\ChatGPT.exe'
    PackageRoot = 'C:\Program Files\WindowsApps\OpenAI.Codex_fixture'
    PackageFullName = 'OpenAI.Codex_fixture'; PackageFamilyName = 'OpenAI.Codex_fixture'
    AppUserModelId = 'OpenAI.Codex_fixture!App'; Version = '26.1120.6357.0'
  }
  $script:started = [DateTime]::new(2026, 12, 1, 0, 0, 0, [DateTimeKind]::Utc)
  $script:state = [pscustomobject]@{
    port = 9447; injectorPid = 4242; injectorStartedAt = $script:started.ToString('o')
    injectorPath = 'D:\fixture\scripts\injector.mjs'; nodePath = 'D:\fixture\node.exe'
    browserId = 'fixture-browser'; codexExe = $script:codex.Executable
    codexPackageRoot = $script:codex.PackageRoot
  }
  $script:watcher = [pscustomobject]@{ Id = 4242; HasExited = $false; StartTime = $script:started }
  $script:watcher | Add-Member -MemberType ScriptMethod -Name Dispose -Value {}
  $script:daemon = [pscustomobject]@{ Id = 5252; HasExited = $false }
  $script:daemon | Add-Member -MemberType ScriptMethod -Name WaitForExit -Value {
    param([int]$Milliseconds)
    return $this.HasExited
  }
  $script:watcherProcess = [pscustomobject]@{
    ProcessId = 4242; ExecutablePath = 'D:\fixture\node.exe'
    CommandLine = '"D:\fixture\node.exe" "D:\fixture\scripts\injector.mjs" --watch --port 9447 --browser-id fixture-browser'
  }
  # The child has no debugging flag, just like real Chromium subprocesses.
  # Keep mode must not mistake either of these pre-existing PIDs for strays.
  $script:processes = @(
    [pscustomobject]@{ ProcessId = 101; CommandLine = 'ChatGPT.exe --remote-debugging-port=9447' },
    [pscustomobject]@{ ProcessId = 102; CommandLine = 'ChatGPT.exe --type=renderer' }
  )
  $script:protectedPids = @(101, 102)
  $script:cdpReady = $true; $script:watcherPresent = $true; $script:stateRegistered = $true
  $script:stateUnreadable = $false; $script:verifyPasses = $true; $script:loseConnection = $false
  $script:loseConnectionOnIdentityRead = 0; $script:clearProcessesOnConnectionLoss = $false
  $script:replaceIdentityOnRead = 0; $script:browserId = 'fixture-browser'
  $script:pendingAppearance = $false
  $script:processReads = 0; $script:appearOnProcessRead = 0; $script:identityReads = 0
  $script:lastProbePort = 0; $script:writes = 0; $script:launches = 0; $script:reopens = 0
  $script:clientStops = 0; $script:unsafeStops = 0; $script:activationCalls = 0
  $script:onceCalls = 0; $script:removeCalls = 0; $script:verifyCalls = 0
  $script:daemonStarts = 0; $script:daemonStops = 0; $script:lockReleased = $false
  $script:clockTicks = 0; $script:result = $null; $script:stoppedPids = @()
}

function Get-DreamSkinCodexInstall { return $script:codex }
function Get-DreamSkinRegisteredCodexInstalls { return @($script:codex) }
function Get-DreamSkinCodexInstallFromState {
  param([object]$State)
  if ($null -ne $State -and $script:stateRegistered) { return $script:codex }
  return $null
}
function Get-DreamSkinCodexStatePathCandidate { param([object]$State); return $null }
function Get-DreamSkinCodexProcesses {
  param([object]$Codex)
  $script:processReads++
  if ($script:appearOnProcessRead -gt 0 -and $script:processReads -eq $script:appearOnProcessRead) {
    $script:processes = @([pscustomobject]@{ ProcessId = 101; CommandLine = 'ChatGPT.exe' })
  }
  return $script:processes
}
function Get-DreamSkinVerifiedCdpIdentityForAnyRegistered {
  param([int]$Port)
  $script:lastProbePort = $Port
  if ($script:cdpReady) {
    return [pscustomobject]@{ Identity = [pscustomobject]@{ BrowserId = $script:browserId }; Codex = $script:codex }
  }
  return $null
}
function Get-DreamSkinVerifiedCdpIdentity {
  param([int]$Port, [object]$Codex)
  $script:identityReads++
  if (($script:loseConnection -and $script:identityReads -ge 2) -or
    ($script:loseConnectionOnIdentityRead -gt 0 -and $script:identityReads -ge $script:loseConnectionOnIdentityRead)) {
    $script:cdpReady = $false
    if ($script:clearProcessesOnConnectionLoss) { $script:processes = @() }
  }
  if ($script:replaceIdentityOnRead -gt 0 -and $script:identityReads -ge $script:replaceIdentityOnRead) {
    $script:browserId = 'replacement-browser'
  }
  if ($script:cdpReady) { return [pscustomobject]@{ BrowserId = $script:browserId } }
  return $null
}
function Read-DreamSkinState {
  param([string]$Path)
  if ($script:stateUnreadable) { throw 'Fixture state is unreadable.' }
  return $script:state
}
function Get-Process {
  [CmdletBinding()] param([int]$Id)
  if ($Id -ne 4242) { throw 'The fixture attempted to inspect an unexpected PID.' }
  if ($script:watcherPresent) { return $script:watcher }
  return $null
}
function Get-CimInstance {
  [CmdletBinding()] param([string]$ClassName, [string]$Filter)
  if ($ClassName -ne 'Win32_Process' -or $Filter -ne 'ProcessId = 4242') {
    throw 'The fixture attempted an unexpected OS query.'
  }
  return $script:watcherProcess
}
function Get-DreamSkinProcessExecutablePath { param([object]$ProcessInfo); return $ProcessInfo.ExecutablePath }
function Get-DreamSkinThemePaths {
  param([string]$StateRoot)
  return [pscustomobject]@{
    Root = $StateRoot; Active = (Join-Path $StateRoot 'active-theme'); PauseFile = (Join-Path $StateRoot 'paused')
  }
}
function Enter-DreamSkinOperationLock { param([int]$TimeoutMilliseconds); return 'fixture-lock' }
function Exit-DreamSkinOperationLock { param([object]$Mutex); $script:lockReleased = $true }
function Get-DreamSkinNodeRuntime { return [pscustomobject]@{ Path = 'D:\fixture\node.exe'; Version = '22.23.1' } }
function Resolve-DreamSkinLanguage { param([string]$StateRoot); return 'en' }
function Test-DreamSkinRemoteSession { return $false }
function Ensure-DreamSkinManagedDirectory { param([string]$Path, [string]$Root); $script:writes++ }
function Initialize-DreamSkinThemeStore {
  param([string]$SkillRoot, [string]$StateRoot)
  $script:writes++
  return Get-DreamSkinThemePaths -StateRoot $StateRoot
}
function Resolve-DreamSkinConfigPaths {
  param([string]$StateRoot, [switch]$BindBackup)
  $script:writes++
  return [pscustomobject]@{ ConfigPath = 'D:\fixture\config.toml'; BackupPath = 'D:\fixture\backup.toml' }
}
function Test-DreamSkinPaused { param([string]$StateRoot); return $false }
function Test-DreamSkinPendingAppearanceTransaction { param([string]$BackupPath); return $script:pendingAppearance }
function Test-DreamSkinPortAvailable { param([int]$Port); return $true }
function Get-DreamSkinActiveThemeAppearance { param([string]$ThemeDirectory); return 'none' }
function Stop-DreamSkinRecordedInjector { param([object]$State); $script:writes++; return $true }
function Set-DreamSkinPaused { param([bool]$Paused, [string]$StateRoot); $script:writes++ }
function Start-DreamSkinCodexForDebugging {
  param([object]$Codex, [string[]]$Arguments, [int]$Port, [int[]]$PreserveProcessIds)
  $script:launches++
  $script:cdpReady = $true
  $script:processes = @([pscustomobject]@{ ProcessId = 909; CommandLine = "ChatGPT.exe --remote-debugging-port=$Port" })
  return [pscustomobject]@{ ProcessId = 909; Strategy = 'direct-store-executable' }
}
function Stop-DreamSkinCodex {
  param([object]$Codex, [int[]]$PreserveProcessIds, [switch]$AllowForce)
  $script:clientStops++
  $targets = @($script:processes | Where-Object { $PreserveProcessIds -notcontains $_.ProcessId })
  foreach ($target in $targets) {
    $script:stoppedPids += $target.ProcessId
    if ($script:protectedPids -contains $target.ProcessId) { $script:unsafeStops++ }
  }
  $script:processes = @($script:processes | Where-Object { $PreserveProcessIds -contains $_.ProcessId })
  $script:cdpReady = $false
}
function Start-DreamSkinCodex { param([object]$Codex); $script:reopens++; return 606 }
function Start-DreamSkinDetachedNodeDaemon {
  param([string]$NodePath, [object[]]$ArgumentList, [string]$StdoutPath, [string]$StderrPath)
  $script:daemonStarts++
  return $script:daemon
}
function Get-DreamSkinProcessStartedAt { param([int]$ProcessId); return $script:started.ToString('o') }
function Write-DreamSkinState { param([string]$Path, [object]$State); $script:writes++ }
function Write-DreamSkinUtf8FileAtomically { param([string]$Path, [string]$Content); $script:writes++ }
function Invoke-DreamSkinCodexWindowActivation { param([object]$Codex); $script:activationCalls++; return $true }
function Invoke-DreamSkinNative {
  param([string]$FilePath, [object[]]$ArgumentList, [switch]$DiscardStderr)
  if ($ArgumentList -contains '--verify') {
    $script:verifyCalls++
    return [pscustomobject]@{ ExitCode = $(if ($script:verifyPasses) { 0 } else { 2 }); Output = @('{"pass":false}') }
  }
  if ($ArgumentList -contains '--once') {
    $script:onceCalls++
    return [pscustomobject]@{ ExitCode = 2; Output = @('{"pass":false}') }
  }
  if ($ArgumentList -contains '--remove') {
    $script:removeCalls++
    return [pscustomobject]@{ ExitCode = 0; Output = @() }
  }
  throw 'Unexpected fixture native command.'
}
function New-DreamSkinStartException {
  param([string]$Category, [string]$Message, [System.Exception]$InnerException)
  $exception = [System.InvalidOperationException]::new($Message)
  $exception.Data['DreamSkinStartCategory'] = $Category
  return $exception
}
function Get-DreamSkinStartFailureCategory {
  param([System.Exception]$Exception, [string]$FallbackCategory)
  if ($Exception.Data['DreamSkinStartCategory']) { return $Exception.Data['DreamSkinStartCategory'] }
  return $FallbackCategory
}
function Write-DreamSkinStartResult {
  param([string]$StateRoot, [string]$Token, [string]$Outcome, [string]$Category, [string]$AppearanceRecovery)
  $script:result = [pscustomobject]@{ Outcome = $Outcome; Category = $Category }
}
function Get-Date { $script:clockTicks++; return $script:started.AddSeconds(120 * $script:clockTicks) }
function Start-Sleep { param([int]$Milliseconds, [int]$Seconds) }
function Start-Process { throw 'Real process launching is forbidden in this fixture.' }
function Stop-Process {
  [CmdletBinding()] param([object]$InputObject, [int]$Id, [switch]$Force)
  if ($Id -gt 0 -or $null -eq $InputObject -or $InputObject.Id -ne 5252) {
    $script:unsafeStops++
    throw 'Only the fixture-owned watcher can be stopped directly.'
  }
  $InputObject.HasExited = $true
  $script:daemonStops++
}
function Remove-Item {
  [CmdletBinding()] param([string]$Path, [string]$LiteralPath, [switch]$Force)
  if ($Path -eq 'Env:CODEX_DREAM_SKIN_POSTER') { return }
  if ([System.IO.Path]::GetFileName($LiteralPath) -cne 'state.json') { throw 'Unexpected fixture deletion.' }
  $script:writes++
}
function Write-Host { param([Parameter(ValueFromRemainingArguments = $true)][object[]]$Object) }

function Assert-Fixture {
  param([bool]$Condition, [string]$Message)
  if (-not $Condition) { throw $Message }
}
function Read-FixtureConnection {
  $result = & $managerBlock -Action ConnectionStatus -StateRoot 'D:\fixture\state' | ConvertFrom-Json
  Assert-Fixture ($script:writes -eq 0 -and $script:unsafeStops -eq 0 -and $script:launches -eq 0) 'ConnectionStatus mutated application state.'
  Assert-Fixture ($result.endpointReady -is [bool] -and $result.watcherRunning -is [bool] -and $result.codexRunning -is [bool]) 'ConnectionStatus did not return boolean flags.'
  return $result
}
function Invoke-FixtureKeepStart {
  param([hashtable]$Extra = @{})
  try {
    & $startBlock -KeepExistingCodex -ResultToken ('a' * 32) @Extra
    return $null
  } catch { return $_.Exception }
}
function Invoke-FixtureAttachStart {
  param([hashtable]$Extra = @{})
  try {
    & $startBlock -AttachOnly -ResultToken ('b' * 32) @Extra
    return $null
  } catch { return $_.Exception }
}
function Assert-ExistingSessionPreserved {
  Assert-Fixture ($script:launches -eq 0 -and $script:reopens -eq 0 -and $script:clientStops -eq 0 -and
    $script:unsafeStops -eq 0 -and $script:activationCalls -eq 0 -and $script:onceCalls -eq 0) 'Keep mode acted on an existing Codex session.'
}

Reset-Fixture
$status = Read-FixtureConnection
Assert-Fixture ($status.endpointReady -and $status.watcherRunning -and $status.codexRunning -and $status.port -eq 9447 -and $script:lastProbePort -eq 9447) 'A verified connection and watcher were not recognized.'
Reset-Fixture
$script:watcherPresent = $false
$status = Read-FixtureConnection
Assert-Fixture ($status.endpointReady -and -not $status.watcherRunning) 'A missing watcher was reported as running.'
Reset-Fixture
$script:watcher.StartTime = $script:started.AddSeconds(1)
Assert-Fixture (-not (Read-FixtureConnection).watcherRunning) 'A recycled watcher PID was trusted.'
Reset-Fixture
$script:state.browserId = 'stale-browser'
Assert-Fixture (-not (Read-FixtureConnection).watcherRunning) 'A stale browser identity was trusted.'
Reset-Fixture
$script:watcherProcess.ExecutablePath = 'D:\other\node.exe'
Assert-Fixture (-not (Read-FixtureConnection).watcherRunning) 'A different node executable was trusted.'
Reset-Fixture
$script:watcherProcess.CommandLine = $script:watcherProcess.CommandLine.Replace('--watch', '--once')
Assert-Fixture (-not (Read-FixtureConnection).watcherRunning) 'A one-shot injector was trusted as a watcher.'
Reset-Fixture
$script:stateRegistered = $false
Assert-Fixture (-not (Read-FixtureConnection).watcherRunning) 'An unregistered saved Codex identity was trusted.'
Reset-Fixture
$script:cdpReady = $false
$status = Read-FixtureConnection
Assert-Fixture (-not $status.endpointReady -and -not $status.watcherRunning -and $status.codexRunning) 'An ordinary running client was not reported as waiting for connection.'
Reset-Fixture
$script:stateUnreadable = $true
$status = Read-FixtureConnection
Assert-Fixture ($status.port -eq 9335 -and -not $status.watcherRunning -and $script:lastProbePort -eq 9335) 'Unreadable state did not fall back safely to the default port.'
Reset-Fixture
$script:state = $null
$status = Read-FixtureConnection
Assert-Fixture ($status.endpointReady -and -not $status.watcherRunning -and $status.port -eq 9335) 'Missing state did not preserve discovery of a verified endpoint.'
Reset-Fixture
$launcher = & $managerBlock -Action LauncherInfo -StateRoot 'D:\fixture\state' | ConvertFrom-Json
Assert-Fixture ($launcher.appUserModelId -ceq $script:codex.AppUserModelId -and $launcher.executable -ceq $script:codex.Executable -and $script:writes -eq 0) 'LauncherInfo did not return the registered application identity read-only.'

Reset-Fixture
$script:cdpReady = $false
$native = & $managerBlock -Action NativeClientInfo -StateRoot 'D:\fixture\state' | ConvertFrom-Json
Assert-Fixture ($native.codexRunning -and @($native.executables).Count -eq 1 -and
  $native.executables[0] -ceq $script:codex.Executable -and $script:writes -eq 0) 'Native wallpaper discovery depended on CDP or changed client state.'
Assert-ExistingSessionPreserved
Reset-Fixture
$script:processes = @()
$native = & $managerBlock -Action NativeClientInfo -StateRoot 'D:\fixture\state' | ConvertFrom-Json
Assert-Fixture (-not $native.codexRunning -and @($native.executables).Count -eq 1 -and
  $script:writes -eq 0) 'Native wallpaper discovery started a closed client.'
Assert-ExistingSessionPreserved

$originalLocalAppData = $env:LOCALAPPDATA
$env:LOCALAPPDATA = 'D:\fixture\local'
try {
  foreach ($conflict in @('RestartExisting', 'PromptRestart')) {
    Reset-Fixture
    $failure = Invoke-FixtureKeepStart -Extra @{ $conflict = $true }
    Assert-Fixture ($null -ne $failure -and $failure.Message -like '*cannot be combined*' -and $script:writes -eq 0) 'Keep mode accepted incompatible restart flags.'
    Assert-ExistingSessionPreserved
  }
  Reset-Fixture
  $script:cdpReady = $false
  $failure = Invoke-FixtureKeepStart
  Assert-Fixture ($null -ne $failure -and $failure.Message -like 'CODEX_CONNECTION_REQUIRED:*' -and
    $script:result.Category -eq 'cdp-endpoint-unavailable' -and $script:writes -eq 0 -and $script:lockReleased) 'An ordinary running client was not preserved before startup side effects.'
  Assert-ExistingSessionPreserved

  Reset-Fixture
  $failure = Invoke-FixtureKeepStart
  Assert-Fixture ($null -eq $failure -and $script:daemonStarts -eq 1 -and $script:daemonStops -eq 0 -and
    $script:result.Outcome -eq 'success' -and $script:lockReleased -and $script:lastProbePort -eq 9447) 'A live connection could not attach a watcher using its saved port.'
  Assert-ExistingSessionPreserved

  Reset-Fixture
  $script:verifyPasses = $false
  $failure = Invoke-FixtureKeepStart
  Assert-Fixture ($null -ne $failure -and $failure.Message -like 'Dream Skin verification failed.*' -and
    $script:daemonStops -eq 1 -and $script:removeCalls -eq 1 -and $script:lockReleased) 'Failed attachment did not clean up only its own watcher and injection.'
  Assert-ExistingSessionPreserved

  Reset-Fixture
  $script:loseConnection = $true
  $failure = Invoke-FixtureKeepStart
  Assert-Fixture ($null -ne $failure -and $failure.Message -like 'CODEX_CONNECTION_REQUIRED:*') 'A lost endpoint incorrectly authorized a new client launch.'
  Assert-ExistingSessionPreserved

  Reset-Fixture
  $script:processes = @(); $script:cdpReady = $false; $script:appearOnProcessRead = 4
  $failure = Invoke-FixtureKeepStart
  Assert-Fixture ($null -ne $failure -and $failure.Message -like 'CODEX_CONNECTION_REQUIRED:*') 'A client opened during launch preparation was not preserved.'
  Assert-ExistingSessionPreserved

  Reset-Fixture
  $script:processes = @(); $script:cdpReady = $false
  $failure = Invoke-FixtureKeepStart
  Assert-Fixture ($null -eq $failure -and $script:launches -eq 1 -and $script:daemonStarts -eq 1 -and
    $script:clientStops -eq 0 -and $script:unsafeStops -eq 0) 'Keep mode could not start Codex when no client was running.'

  Reset-Fixture
  $script:processes = @(); $script:cdpReady = $false; $script:verifyPasses = $false
  $failure = Invoke-FixtureKeepStart
  Assert-Fixture ($null -ne $failure -and $script:launches -eq 1 -and $script:clientStops -eq 1 -and
    $script:stoppedPids.Count -eq 1 -and $script:stoppedPids[0] -eq 909 -and
    $script:unsafeStops -eq 0 -and $script:daemonStops -eq 1) 'New-client rollback did not stay within its newly launched process.'

  foreach ($conflict in @('RestartExisting', 'PromptRestart')) {
    Reset-Fixture
    $failure = Invoke-FixtureAttachStart -Extra @{ $conflict = $true }
    Assert-Fixture ($null -ne $failure -and $failure.Message -like '*AttachOnly cannot be combined*' -and
      $script:writes -eq 0 -and $script:daemonStarts -eq 0) 'Attach-only mode accepted a restart option.'
    Assert-ExistingSessionPreserved
  }

  Reset-Fixture
  $script:processes = @(); $script:cdpReady = $false
  $failure = Invoke-FixtureAttachStart
  Assert-Fixture ($null -ne $failure -and $failure.Message -like 'CODEX_CONNECTION_REQUIRED:*' -and
    $script:result.Category -eq 'cdp-endpoint-unavailable' -and $script:writes -eq 0 -and
    $script:daemonStarts -eq 0 -and $script:lockReleased) 'Attach-only mode attempted to start a closed client.'
  Assert-ExistingSessionPreserved

  Reset-Fixture
  $script:cdpReady = $false
  $failure = Invoke-FixtureAttachStart -Extra @{ KeepExistingCodex = $false }
  Assert-Fixture ($null -ne $failure -and $failure.Message -like 'CODEX_CONNECTION_REQUIRED:*' -and
    $script:writes -eq 0 -and $script:daemonStarts -eq 0 -and $script:lockReleased) 'Attach-only mode changed an ordinary running client or allowed KeepExistingCodex=false to weaken it.'
  Assert-ExistingSessionPreserved

  Reset-Fixture
  $failure = Invoke-FixtureAttachStart
  Assert-Fixture ($null -eq $failure -and $script:daemonStarts -eq 1 -and $script:daemonStops -eq 0 -and
    $script:result.Outcome -eq 'success' -and $script:lockReleased -and $script:lastProbePort -eq 9447) 'Attach-only mode could not attach to the verified existing session.'
  Assert-ExistingSessionPreserved
  $attachIdentityProbeCount = $script:identityReads
  Assert-Fixture ($attachIdentityProbeCount -ge 6) 'Attach-only startup did not revalidate across its critical boundaries.'

  # Lose the endpoint at every successful-start identity probe. Also remove all
  # client PIDs, reproducing the race that Keep mode treats as a cold launch.
  for ($lossRead = 1; $lossRead -le $attachIdentityProbeCount; $lossRead++) {
    Reset-Fixture
    $script:loseConnectionOnIdentityRead = $lossRead
    $script:clearProcessesOnConnectionLoss = $true
    $failure = Invoke-FixtureAttachStart
    Assert-Fixture ($null -ne $failure -and $failure.Message -like 'CODEX_CONNECTION_REQUIRED:*' -and
      $script:result.Category -eq 'cdp-endpoint-unavailable' -and $script:lockReleased) "Attach-only mode accepted endpoint loss at identity probe $lossRead."
    Assert-Fixture ($script:daemonStarts -eq $script:daemonStops) "Attach-only endpoint-loss rollback leaked its watcher at identity probe $lossRead."
    Assert-ExistingSessionPreserved
  }

  Reset-Fixture
  $script:replaceIdentityOnRead = 2
  $failure = Invoke-FixtureAttachStart
  Assert-Fixture ($null -ne $failure -and $failure.Message -like 'CODEX_CONNECTION_REQUIRED:*' -and
    $script:daemonStarts -eq 0) 'Attach-only mode silently adopted a different browser session.'
  Assert-ExistingSessionPreserved

  Reset-Fixture
  $script:pendingAppearance = $true
  $failure = Invoke-FixtureAttachStart
  Assert-Fixture ($null -ne $failure -and $failure.Message -like 'CODEX_CONNECTION_REQUIRED:*' -and
    $script:daemonStarts -eq 0) 'Attach-only mode attempted restart-based appearance recovery.'
  Assert-ExistingSessionPreserved

  Reset-Fixture
  $script:verifyPasses = $false
  $failure = Invoke-FixtureAttachStart
  Assert-Fixture ($null -ne $failure -and $failure.Message -like 'Dream Skin verification failed.*' -and
    $script:daemonStops -eq 1 -and $script:removeCalls -eq 1 -and $script:lockReleased) 'Attach-only verification failure did not clean up only its own watcher and skin.'
  Assert-ExistingSessionPreserved
} finally {
  $env:LOCALAPPDATA = $originalLocalAppData
}

Write-Output 'PASS: read-only live connection identity, launcher identity, preserved-session startup, and attach-only endpoint-loss fixtures.'
