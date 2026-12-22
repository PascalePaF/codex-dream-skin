[CmdletBinding()]
param([Parameter(Mandatory = $true)][object]$Package)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\scripts\common-windows.ps1')

$main = '<Application Id="App" Executable="app/ChatGPT.exe" EntryPoint="Windows.FullTrustApplication" />'
$alias = '<Application Id="Skydive" Executable="app\ChatGPT.exe" EntryPoint="Windows.FullTrustApplication" u:Parameters="--open-skydive" />'
$other = '<Application Id="Helper" Executable="app/resources/helper.exe" />'
function Test-RegisteredClient {
  param([string]$Case, [string]$Entries, [bool]$Expected)
  [xml]$manifest = '<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:u="http://schemas.microsoft.com/appx/manifest/uap/windows10/10"><Applications>' +
    $Entries + '</Applications></Package>'
  $result = ConvertTo-DreamSkinCodexInstall -Package $Package -Manifest $manifest
  if ($Expected) {
    if ($null -eq $result -or $result.AppUserModelId -cne "$($Package.PackageFamilyName)!App" -or
        $result.Executable -ine (Join-Path $Package.InstallLocation 'app\ChatGPT.exe')) {
      throw "Did not identify the primary ChatGPT application: $Case"
    }
  } elseif ($null -ne $result) { throw "Unexpected client accepted: $Case" }
  Write-Output "PASS registered client: $Case"
}
Test-RegisteredClient 'single main' $main $true
Test-RegisteredClient 'shared executable' ($main + $alias + $other) $true
Test-RegisteredClient 'reversed manifest order' ($alias + $other + $main) $true
Test-RegisteredClient 'secondary only' $alias $false
Test-RegisteredClient 'duplicate main' ($main + $main) $false
Test-RegisteredClient 'unrecognized second client' ($main + $alias.Replace('Skydive','Other')) $false
Test-RegisteredClient 'unrecognized arguments' ($main + $alias.Replace('--open-skydive','--other')) $false
Test-RegisteredClient 'missing argument namespace' ($main + $alias.Replace('u:Parameters','Parameters')) $false
Test-RegisteredClient 'main has launch arguments' ($main.Replace('/>', 'u:Parameters="--other" />') + $alias) $false
Test-RegisteredClient 'wrong entry point' ($main + $alias.Replace('Windows.FullTrustApplication','Other')) $false
Test-RegisteredClient 'three candidates' ($main + $alias + $alias) $false
Test-RegisteredClient 'wrong main path' ($main.Replace('app/', 'other/') + $alias) $false
