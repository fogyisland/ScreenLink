<#
    bisect.ps1 —— 在**同一个 PowerShell 会话**里跑一批 PE 头字段变体，
    每个变体：patch → sign → sc create → sc start → 报告。
    （不用 -File 传 hashtable，避免参数转换问题）
#>
[CmdletBinding()]
param(
    [string] $Base = "$env:TEMP\probe0-unsigned.sys",
    [string] $Only,
    [string] $CacheDir = "$env:TEMP\screenlink-wdk"
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root  = "D:\Screen\windows\ScreenLink.VirtualHid"
$tools = Join-Path $root "tools"
$work  = Join-Path $env:TEMP "screenlink-variants"
New-Item -ItemType Directory -Force -Path $work | Out-Null

$pepatch = Join-Path $tools "pepatch.ps1"
$pfx     = Join-Path $root "out\ScreenLinkVirtualHid.pfx"
$signtool = Get-ChildItem $CacheDir -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -like "*x64*" } | Select-Object -First 1 -ExpandProperty FullName

function Invoke-Variant {
    param(
        [string] $Name,
        [hashtable] $Set = @{},
        [switch] $FixSectionChars,
        [switch] $FixZeroRaw,
        [switch] $StripDebugDir,
        [switch] $StripLoadConfig,
        [switch] $StripRelocDir,
        [string[]] $RemoveSection = @(),
        [switch] $Keep
    )
    $patched = Join-Path $work "$Name.sys"
    if (Test-Path $patched) { Remove-Item $patched -Force }

    $a = @{ In = $Base; Out = $patched; Quiet = $true }
    if ($Set.Count -gt 0)        { $a["Set"] = $Set }
    if ($FixSectionChars)        { $a["FixSectionChars"] = $true }
    if ($FixZeroRaw)             { $a["FixZeroRaw"] = $true }
    if ($StripDebugDir)          { $a["StripDebugDir"] = $true }
    if ($StripLoadConfig)        { $a["StripLoadConfig"] = $true }
    if ($StripRelocDir)          { $a["StripRelocDir"] = $true }
    if ($RemoveSection.Count -gt 0) { $a["RemoveSection"] = $RemoveSection }

    & $pepatch @a | Out-Null
    if (-not (Test-Path $patched)) { Write-Host ("{0,-18} PATCH-FAIL" -f $Name); return }

    & $signtool sign /fd sha256 /f $pfx /p screenlink /a $patched 2>&1 | Out-Null

    $svc = "slv_$Name"
    & sc.exe delete $svc 2>&1 | Out-Null
    Start-Sleep -Milliseconds 250
    & sc.exe create $svc type= kernel start= demand error= normal binPath= "$patched" 2>&1 | Out-Null
    $startOut = (& sc.exe start $svc 2>&1 | Out-String)
    $q        = (& sc.exe query $svc 2>&1 | Out-String)

    $res = "??"
    if ($startOut -match 'StartService FAILED (\d+)') { $res = "FAIL " + $Matches[1] }
    elseif ($startOut -match 'StartService SUCCESS')  { $res = "SUCCESS" }

    $desc = ($Set.Keys | Sort-Object | ForEach-Object { "$_=0x$('{0:X}' -f [uint64]$Set[$_])" }) -join " "
    $flags = @()
    if ($FixSectionChars) { $flags += "FixSecChar" }
    if ($FixZeroRaw)      { $flags += "FixZeroRaw" }
    if ($StripDebugDir)   { $flags += "NoDebug" }
    if ($StripLoadConfig) { $flags += "NoLoadCfg" }
    if ($StripRelocDir)   { $flags += "NoReloc" }
    if ($RemoveSection.Count -gt 0) { $flags += ("Del:" + ($RemoveSection -join "+")) }
    if ($flags.Count -gt 0) { $desc = $desc + "  [" + ($flags -join ",") + "]" }

    Write-Host ("{0,-18} {1,-10} {2}" -f $Name, $res, $desc)

    if (-not $Keep) {
        & sc.exe stop $svc 2>&1 | Out-Null
        & sc.exe delete $svc 2>&1 | Out-Null
    }
}

$variants = [ordered]@{
    "base"        = @{}
    "dll_wdm"     = @{ Set = @{ DllCharacteristics = 0xA160 } }
    "dll_nots"    = @{ Set = @{ DllCharacteristics = 0x0160 } }
    "dll_msvc"    = @{ Set = @{ DllCharacteristics = 0x2160 } }
    "imgbase"     = @{ Set = @{ ImageBase = 0x1C0000000 } }
    "filealign"   = @{ Set = @{ FileAlignment = 0x1000; SizeOfHeaders = 0x1000 } }
    "fchar_sys"   = @{ Set = @{ FileCharacteristics = 0x1022 } }
    "nodebug"     = @{ StripDebugDir = $true }
    "zeroraw"     = @{ FixZeroRaw = $true }
    "ver10"       = @{ Set = @{ OSMajor = 10; OSMinor = 0; SubMajor = 10; SubMinor = 0; ImageMajor = 10; ImageMinor = 0; LinkerMajor = 14; LinkerMinor = 38 } }
    "stack"       = @{ Set = @{ StackReserve = 0x40000; StackCommit = 0x1000 } }
    "sub0"        = @{ Set = @{ Subsystem = 0 } }
    "all"         = @{ Set = @{ DllCharacteristics = 0x2160; ImageBase = 0x1C0000000; FileAlignment = 0x1000; SizeOfHeaders = 0x1000; OSMajor=10; OSMinor=0; SubMajor=10; SubMinor=0; LinkerMajor=14; LinkerMinor=38; StackReserve=0x40000 }; FixZeroRaw = $true }
}

foreach ($k in $variants.Keys) {
    if ($Only -and $Only -ne $k) { continue }
    $v = $variants[$k]
    $p = @{ Name = $k }
    foreach ($kk in $v.Keys) { $p[$kk] = $v[$kk] }
    try { Invoke-Variant @p } catch { Write-Host ("{0,-18} ERROR {1}" -f $k, $_.Exception.Message) }
}
