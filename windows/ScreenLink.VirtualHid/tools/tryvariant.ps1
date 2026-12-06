<#
    tryvariant.ps1 —— 快速试验：patch 一个未签名 .sys → 签名 → sc create → sc start → 报告结果。
    不走 PnP / DriverStore，循环很快。

    用法：
        powershell -ExecutionPolicy Bypass -File tools\tryvariant.ps1 `
            -Base probe\out\probe0.sys -Name v1 -Set @{ DllCharacteristics = 0x2160 }
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string] $Base,
    [Parameter(Mandatory=$true)][string] $Name,
    [hashtable] $Set = @{},
    [switch] $FixSectionChars,
    [switch] $FixZeroRaw,
    [switch] $StripDebugDir,
    [switch] $StripLoadConfig,
    [switch] $StripRelocDir,
    [string[]] $RemoveSection = @(),
    [string] $CacheDir = "$env:TEMP\screenlink-wdk",
    [switch] $Keep
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root = "D:\Screen\windows\ScreenLink.VirtualHid"
$tools = Join-Path $root "tools"
$work = Join-Path $env:TEMP "screenlink-variants"
New-Item -ItemType Directory -Force -Path $work | Out-Null

$patched = Join-Path $work "$Name.sys"
$patchArgs = @("-In", $Base, "-Out", $patched, "-Quiet")
if ($Set.Count -gt 0) { $patchArgs += "-Set"; $patchArgs += $Set }
if ($FixSectionChars) { $patchArgs += "-FixSectionChars" }
if ($FixZeroRaw)      { $patchArgs += "-FixZeroRaw" }
if ($StripDebugDir)   { $patchArgs += "-StripDebugDir" }
if ($StripLoadConfig) { $patchArgs += "-StripLoadConfig" }
if ($StripRelocDir)   { $patchArgs += "-StripRelocDir" }
if ($RemoveSection.Count -gt 0) { $patchArgs += "-RemoveSection"; $patchArgs += $RemoveSection }

& powershell -ExecutionPolicy Bypass -File (Join-Path $tools "pepatch.ps1") @patchArgs | Out-Null
if (-not (Test-Path $patched)) { throw "patch 失败" }

$pfx = Join-Path $root "out\ScreenLinkVirtualHid.pfx"
$signtool = Get-ChildItem $CacheDir -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -like "*x64*" } | Select-Object -First 1 -ExpandProperty FullName
& $signtool sign /fd sha256 /f $pfx /p screenlink /a $patched 2>&1 | Out-Null

$svc = "slv_$Name"
& sc.exe delete $svc 2>&1 | Out-Null
Start-Sleep -Milliseconds 300
& sc.exe create $svc type= kernel start= demand error= normal binPath= "$patched" 2>&1 | Out-Null
$startOut = (& sc.exe start $svc 2>&1 | Out-String)
$q = (& sc.exe query $svc 2>&1 | Out-String)

$state = "?"
if ($q -match 'STATE\s+:\s+(\d+)\s+(\S+)') { $state = $Matches[2] }
$code = "?"
if ($q -match 'WIN32_EXIT_CODE\s+:\s+(\d+)') { $code = $Matches[1] }

if ($startOut -match 'StartService FAILED (\d+)') {
    $res = "FAIL($($Matches[1]))"
} elseif ($startOut -match 'StartService SUCCESS') {
    $res = "OK"
} else {
    $res = "?" + ($startOut -replace "`r`n"," ")
}

Write-Host ("{0,-16} {1,-12} state={2,-10} win32={3,-6} {4}" -f $Name, $res, $state, $code, ($Set.Keys -join ","))

if (-not $Keep) {
    & sc.exe stop $svc 2>&1 | Out-Null
    & sc.exe delete $svc 2>&1 | Out-Null
}
return $res
