<#
    matrix.ps1 —— 在 probe0.sys（未签名）上做 DllCharacteristics × ImageBase 矩阵，
    每个组合：patch → sign → sc create → sc start。
#>
[CmdletBinding()]
param(
    [string] $Base = "$env:TEMP\probe0-unsigned.sys",
    [string] $CacheDir = "$env:TEMP\screenlink-wdk"
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root  = "D:\Screen\windows\ScreenLink.VirtualHid"
$tools = Join-Path $root "tools"
$work  = Join-Path $env:TEMP "screenlink-matrix"
New-Item -ItemType Directory -Force -Path $work | Out-Null

$pepatch  = Join-Path $tools "pepatch.ps1"
$pfx      = Join-Path $root "out\ScreenLinkVirtualHid.pfx"
$signtool = Get-ChildItem $CacheDir -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -like "*x64*" } | Select-Object -First 1 -ExpandProperty FullName

function Try-One {
    param([string]$Name, [hashtable]$Set = @{})
    $patched = Join-Path $work "$Name.sys"
    if (Test-Path $patched) { Remove-Item $patched -Force }
    $a = @{ In = $Base; Out = $patched; Quiet = $true }
    if ($Set.Count -gt 0) { $a["Set"] = $Set }
    & $pepatch @a | Out-Null
    if (-not (Test-Path $patched)) { Write-Host ("{0,-26} PATCH-FAIL" -f $Name); return }
    & $signtool sign /fd sha256 /f $pfx /p screenlink /a $patched 2>&1 | Out-Null

    $svc = "slvx_$Name"
    & sc.exe stop $svc 2>&1 | Out-Null
    & sc.exe delete $svc 2>&1 | Out-Null
    Start-Sleep -Milliseconds 250
    & sc.exe create $svc type= kernel start= demand error= normal binPath= "$patched" 2>&1 | Out-Null
    $o = (& sc.exe start $svc 2>&1 | Out-String)
    $q = (& sc.exe query $svc 2>&1 | Out-String)
    $res = "??"
    if ($o -match 'FAILED (\d+)')      { $res = "FAIL " + $Matches[1] }
    elseif ($o -match 'SUCCESS')       { $res = "SUCCESS" }
    elseif ($q -match 'STATE\s+:\s+4') { $res = "SUCCESS" }
    $desc = ($Set.Keys | Sort-Object | ForEach-Object { "$_=0x$('{0:X}' -f [uint64]$Set[$_])" }) -join " "
    Write-Host ("{0,-26} {1,-10} {2}" -f $Name, $res, $desc)
    & sc.exe stop $svc 2>&1 | Out-Null
    & sc.exe delete $svc 2>&1 | Out-Null
}

$dlls = [ordered]@{
    "8160" = 0x8160
    "A160" = 0xA160
    "0160" = 0x0160
    "2160" = 0x2160
    "0060" = 0x0060
    "0140" = 0x0140
    "0040" = 0x0040
    "0000" = 0x0000
}
$ibs = [ordered]@{ "ib4m" = 0x400000; "ib1c" = 0x1C0000000 }

foreach ($dk in $dlls.Keys) {
    foreach ($ik in $ibs.Keys) {
        $n = "d$dk`_$ik"
        try { Try-One -Name $n -Set @{ DllCharacteristics = $dlls[$dk]; ImageBase = $ibs[$ik] } }
        catch { Write-Host ("{0,-26} ERROR {1}" -f $n, $_.Exception.Message) }
    }
}
