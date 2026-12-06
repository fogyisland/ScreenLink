<#
    objdump-coff.ps1 —— 列出 COFF 目标文件 (.obj/.lib 成员) 的节表 + 符号，
    用来定位 LLD 生成的奇怪节（.retplne / _guard_c / _guard_d / memset_）。
#>
[CmdletBinding()]
param([Parameter(Mandatory=$true,Position=0)][string]$Path)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$b = [System.IO.File]::ReadAllBytes((Resolve-Path $Path).Path)
if ($b.Length -lt 20) { throw "太小" }
$machine = [BitConverter]::ToUInt16($b,0)
if ($machine -ne 0x8664 -and $machine -ne 0x14c) {
    Write-Host "不是 COFF obj (machine=0x$('{0:X4}' -f $machine))，可能是归档 (.lib) —— 用 -Lib 模式"
}
$nsec = [BitConverter]::ToUInt16($b,2)
$symPtr = [BitConverter]::ToUInt32($b,8)
$nsym = [BitConverter]::ToUInt32($b,12)
$optSize = [BitConverter]::ToUInt16($b,16)
$chars = [BitConverter]::ToUInt16($b,18)

Write-Host ("FILE {0}" -f $Path)
Write-Host ("  Machine 0x{0:X4}  Sections {1}  OptHdrSize {2}  Characteristics 0x{3:X4}" -f $machine,$nsec,$optSize,$chars)

$secStart = 20 + $optSize
# 字符串表在符号表之后
$strTabOff = $symPtr + $nsym * 18
$strTabSize = 0
if ($strTabOff -gt 0 -and $strTabOff + 4 -le $b.Length) { $strTabSize = [BitConverter]::ToUInt32($b,$strTabOff) }

function Get-Str([int]$off) {
    $sb = New-Object System.Text.StringBuilder
    $i = $strTabOff + $off
    while ($i -lt $b.Length -and $b[$i] -ne 0) { [void]$sb.Append([char]$b[$i]); $i++ }
    $sb.ToString()
}

Write-Host "  节表:"
Write-Host "    Name             VSize      VAddr      RawSize    RawPtr     Char       Relocs  Lines"
for ($i=0; $i -lt $nsec; $i++) {
    $o = $secStart + $i*40
    $rawName = [System.Text.Encoding]::ASCII.GetString($b, $o, 8)
    $name = $rawName.TrimEnd([char]0)
    if ($name -match '^/(\d+)$') { $name = "/" + (Get-Str ([int]$Matches[1])) }
    $vsize = [BitConverter]::ToUInt32($b,$o+8)
    $vaddr = [BitConverter]::ToUInt32($b,$o+12)
    $rawsize = [BitConverter]::ToUInt32($b,$o+16)
    $rawptr = [BitConverter]::ToUInt32($b,$o+20)
    $relptr = [BitConverter]::ToUInt32($b,$o+24)
    $lineptr = [BitConverter]::ToUInt32($b,$o+28)
    $nrel = [BitConverter]::ToUInt16($b,$o+32)
    $nline = [BitConverter]::ToUInt16($b,$o+34)
    $ch = [BitConverter]::ToUInt32($b,$o+36)
    $flags = @()
    if ($ch -band 0x20) { $flags += "CODE" }
    if ($ch -band 0x40) { $flags += "IDATA" }
    if ($ch -band 0x80) { $flags += "UDATA" }
    if ($ch -band 0x200) { $flags += "INFO" }
    if ($ch -band 0x1000) { $flags += "COMDAT" }
    if ($ch -band 0x2000000) { $flags += "DISCARD" }
    if ($ch -band 0x20000000) { $flags += "X" }
    if ($ch -band 0x40000000) { $flags += "R" }
    if ($ch -band 0x80000000) { $flags += "W" }
    if ($flags.Count -eq 0) { $flags = @("***0***") }
    Write-Host ("    {0,-16} 0x{1:X8} 0x{2:X8} 0x{3:X8} 0x{4:X8} 0x{5:X8} {6,-6} {7}" -f $name,$vsize,$vaddr,$rawsize,$rawptr,$ch,($flags -join "|"),$nrel)
}

# 符号
Write-Host "  符号 (前 200):"
for ($i=0; $i -lt $nsym -and $i -lt 200; $i++) {
    $o = $symPtr + $i*18
    $nameRaw = [System.Text.Encoding]::ASCII.GetString($b,$o,8)
    if ($nameRaw.Substring(0,4) -eq "`0`0`0`0") {
        $off = [BitConverter]::ToUInt32($b,$o+4)
        $nm = Get-Str $off
    } else { $nm = $nameRaw.TrimEnd([char]0) }
    $val = [BitConverter]::ToUInt32($b,$o+8)
    $sec = [BitConverter]::ToInt16($b,$o+12)
    $ty = [BitConverter]::ToUInt16($b,$o+14)
    $sc = [BitConverter]::ToByte($b,$o+16)
    $st = [BitConverter]::ToByte($b,$o+17)
    $secName = if ($sec -gt 0 -and $sec -le $nsec) { $b[0] } else { "" }
    if ($sec -gt 0 -and $sec -le $nsec) {
        $so = $secStart + ($sec-1)*40
        $sn = [System.Text.Encoding]::ASCII.GetString($b,$so,8).TrimEnd([char]0)
        if ($sn -match '^/(\d+)$') { $sn = "/" + (Get-Str ([int]$Matches[1])) }
    } else { $sn = "(abs/ext)" }
    Write-Host ("    {0,-40} val 0x{1:X6} sec {2,3} ({3,-12}) type {4} class {5} st {6}" -f $nm,$val,$sec,$sn,$ty,$sc,$st)
}
