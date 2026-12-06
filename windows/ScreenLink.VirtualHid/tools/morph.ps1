<#
    morph.ps1 —— 反向二分：拿一个**能起来**的微软驱动（errdev.sys），
    每次只把它的一个头字段改成我们工具链产生的值，看哪一个字段会让它挂掉。
#>
[CmdletBinding()]
param(
    [string] $Ref = "C:\Windows\System32\drivers\errdev.sys",
    [string] $Only,
    [string] $CacheDir = "$env:TEMP\screenlink-wdk"
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root  = "D:\Screen\windows\ScreenLink.VirtualHid"
$tools = Join-Path $root "tools"
$work  = Join-Path $env:TEMP "screenlink-morph"
New-Item -ItemType Directory -Force -Path $work | Out-Null

$pepatch  = Join-Path $tools "pepatch.ps1"
$pfx      = Join-Path $root "out\ScreenLinkVirtualHid.pfx"
$signtool = Get-ChildItem $CacheDir -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -like "*x64*" } | Select-Object -First 1 -ExpandProperty FullName

function Invoke-Morph {
    param([string]$Name, [hashtable]$Set = @{}, [switch]$StripDebugDir, [switch]$StripLoadConfig, [switch]$StripRelocDir, [switch]$FixZeroRaw, [switch]$FixSectionChars)
    $patched = Join-Path $work "$Name.sys"
    if (Test-Path $patched) { Remove-Item $patched -Force }
    $a = @{ In = $Ref; Out = $patched; Quiet = $true }
    if ($Set.Count -gt 0)     { $a["Set"] = $Set }
    if ($StripDebugDir)       { $a["StripDebugDir"] = $true }
    if ($StripLoadConfig)     { $a["StripLoadConfig"] = $true }
    if ($StripRelocDir)       { $a["StripRelocDir"] = $true }
    if ($FixZeroRaw)          { $a["FixZeroRaw"] = $true }
    if ($FixSectionChars)     { $a["FixSectionChars"] = $true }
    & $pepatch @a | Out-Null
    if (-not (Test-Path $patched)) { Write-Host ("{0,-16} PATCH-FAIL" -f $Name); return }

    & $signtool sign /fd sha256 /f $pfx /p screenlink /a $patched 2>&1 | Out-Null

    $svc = "slvm_$Name"
    & sc.exe stop $svc 2>&1 | Out-Null
    & sc.exe delete $svc 2>&1 | Out-Null
    Start-Sleep -Milliseconds 250
    & sc.exe create $svc type= kernel start= demand error= normal binPath= "$patched" 2>&1 | Out-Null
    $o = (& sc.exe start $svc 2>&1 | Out-String)
    $q = (& sc.exe query $svc 2>&1 | Out-String)
    $res = "??"
    if ($o -match 'FAILED (\d+)') { $res = "FAIL " + $Matches[1] }
    elseif ($o -match 'SUCCESS')  { $res = "SUCCESS" }
    elseif ($q -match 'STATE\s+:\s+4') { $res = "SUCCESS" }
    $desc = ($Set.Keys | Sort-Object | ForEach-Object { "$_=0x$('{0:X}' -f [uint64]$Set[$_])" }) -join " "
    Write-Host ("{0,-16} {1,-10} {2}" -f $Name, $res, $desc)
    & sc.exe stop $svc 2>&1 | Out-Null
    & sc.exe delete $svc 2>&1 | Out-Null
}

$variants = [ordered]@{
    "ref"          = @{}
    "fa200"        = @{ Set = @{ FileAlignment = 0x200; SizeOfHeaders = 0x400 } }
    "ib4m"         = @{ Set = @{ ImageBase = 0x400000 } }
    "dll8160"      = @{ Set = @{ DllCharacteristics = 0x8160 } }
    "dll2160"      = @{ Set = @{ DllCharacteristics = 0x2160 } }
    "os60"         = @{ Set = @{ OSMajor=6; OSMinor=0; ImageMajor=0; ImageMinor=0; SubMajor=6; SubMinor=0 } }
    "linker140"    = @{ Set = @{ LinkerMajor = 14; LinkerMinor = 0 } }
    "stack"        = @{ Set = @{ StackReserve = 0x1000000; StackCommit = 0x1000 } }
    "noreloc"      = @{ StripRelocDir = $true }
    "nodebug"      = @{ StripDebugDir = $true }
    "noloadcfg"    = @{ StripLoadConfig = $true }
    "allhdr"       = @{ Set = @{ FileAlignment=0x200; SizeOfHeaders=0x400; ImageBase=0x400000; DllCharacteristics=0x8160; OSMajor=6; OSMinor=0; ImageMajor=0; ImageMinor=0; SubMajor=6; SubMinor=0; LinkerMajor=14; LinkerMinor=0; StackReserve=0x1000000; StackCommit=0x1000 } }
}

foreach ($k in $variants.Keys) {
    if ($Only -and $Only -ne $k) { continue }
    $v = $variants[$k]; $p = @{ Name = $k }
    foreach ($kk in $v.Keys) { $p[$kk] = $v[$kk] }
    try { Invoke-Morph @p } catch { Write-Host ("{0,-16} ERROR {1}" -f $k, $_.Exception.Message) }
}
