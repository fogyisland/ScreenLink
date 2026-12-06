<#
    pepatch.ps1 —— PE 后处理工具（只改头字段 / 节特性 / 文件布局，不动代码）。

    重要：必须在**签名之前**运行（signtool 会重算 CheckSum 并追加签名）。

    用法：
        powershell -ExecutionPolicy Bypass -File tools\pepatch.ps1 -In a.sys -Out b.sys `
            -Set @{ DllCharacteristics = 0x2160; ImageBase = 0x1C0000000 } -FixSectionChars
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string] $In,
    [Parameter(Mandatory=$true)][string] $Out,
    [hashtable] $Set = @{},
    [switch] $FixSectionChars,
    [switch] $FixZeroRaw,
    [switch] $StripDebugDir,
    [switch] $StripLoadConfig,
    [switch] $StripRelocDir,
    [string[]] $RemoveSection = @(),
    [switch] $Quiet
)

$ErrorActionPreference = "Stop"

function U16([byte[]]$b,[int]$o) { [BitConverter]::ToUInt16($b,$o) }
function U32([byte[]]$b,[int]$o) { [BitConverter]::ToUInt32($b,$o) }
function U64([byte[]]$b,[int]$o) { [BitConverter]::ToUInt64($b,$o) }
function SetU16([byte[]]$b,[int]$o,[uint16]$v) { $x=[BitConverter]::GetBytes($v); [Array]::Copy($x,0,$b,$o,2) }
function SetU32([byte[]]$b,[int]$o,[uint32]$v) { $x=[BitConverter]::GetBytes($v); [Array]::Copy($x,0,$b,$o,4) }
function SetU64([byte[]]$b,[int]$o,[uint64]$v) { $x=[BitConverter]::GetBytes($v); [Array]::Copy($x,0,$b,$o,8) }
function AlignUp([uint64]$v,[uint64]$a) { if ($a -eq 0) { return $v }; return [uint64]([Math]::Ceiling([double]$v / [double]$a) * [double]$a) }

$src = (Resolve-Path $In).Path
$dst = $Out
$b = [System.IO.File]::ReadAllBytes($src)

# ---------- 剥离已有签名（否则改完再签会残留旧签名） ----------
$lfanew = [int](U32 $b 0x3C)
$optOff0 = $lfanew + 24
$ddOff0 = $optOff0 + 112                 # DataDirectory[0]
$secDirOff = $ddOff0 + 4*8               # index 4 = SECURITY
$secOff = [int](U32 $b $secDirOff)
$secSize = [int](U32 $b ($secDirOff+4))
if ($secOff -ne 0 -and $secSize -ne 0) {
    if (-not $Quiet) { Write-Host ("  剥离已有签名 @0x{0:X} len 0x{1:X}" -f $secOff,$secSize) }
    $newLen = $secOff
    $nb = New-Object byte[] $newLen
    [Array]::Copy($b,0,$nb,0,$newLen)
    $b = $nb
    SetU32 $b $secDirOff 0
    SetU32 $b ($secDirOff+4) 0
}

$lfanew = [int](U32 $b 0x3C)
$fhOff  = $lfanew + 4
$optOff = $lfanew + 24
$optSize = [int](U16 $b ($lfanew+20))
$nsec = [int](U16 $b ($fhOff+2))
$secTableOff = $optOff + $optSize
$ddCount = [int](U32 $b ($optOff+108))
$ddOff = $optOff + 112

if (-not $Quiet) { Write-Host ("  lfanew=0x{0:X} optSize=0x{1:X} nsec={2} ddCount={3}" -f $lfanew,$optSize,$nsec,$ddCount) }

# ---------- 读节表 ----------
$secs = @()
for ($i=0; $i -lt $nsec; $i++) {
    $o = $secTableOff + $i*40
    $nm = ([System.Text.Encoding]::ASCII.GetString($b,$o,8)).TrimEnd([char]0)
    $secs += [pscustomobject]@{
        Index=$i; HdrOff=$o; Name=$nm
        VS=(U32 $b ($o+8));  VA=(U32 $b ($o+12))
        RS=(U32 $b ($o+16)); RP=(U32 $b ($o+20))
        Char=(U32 $b ($o+36))
        Data=$null
        NewRP=[uint32]0; NewRS=[uint32]0
    }
}

# ---------- 读原始数据 ----------
foreach ($s in $secs) {
    if ($s.RS -gt 0 -and $s.RP -lt $b.Length) {
        $len = [int][Math]::Min([int64]$s.RS, [int64]($b.Length - $s.RP))
        $d = New-Object byte[] $len
        [Array]::Copy($b, [int]$s.RP, $d, 0, $len)
        $s.Data = $d
    } else { $s.Data = (New-Object byte[] 0) }
}

# ---------- 可选：删节 ----------
if ($RemoveSection.Count -gt 0) {
    $keep = $secs | Where-Object { $RemoveSection -notcontains $_.Name }
    if ($keep.Count -ne $secs.Count) {
        if (-not $Quiet) { Write-Host ("  删除节: {0}" -f (($secs | Where-Object { $RemoveSection -contains $_.Name }).Name -join ",")) }
        $secs = @($keep)
        $nsec = $secs.Count
        SetU16 $b ($fhOff+2) ([uint16]$nsec)
        # 清掉被删节头残留
        for ($i=$nsec; $i -lt 40; $i++) {
            $o = $secTableOff + $i*40
            if ($o + 40 -le $b.Length) { for ($k=0;$k -lt 40;$k++){ $b[$o+$k]=0 } }
        }
        for ($i=0; $i -lt $nsec; $i++) { $secs[$i].HdrOff = $secTableOff + $i*40 }
        # 重新写节名
        for ($i=0; $i -lt $nsec; $i++) {
            $o = $secTableOff + $i*40
            for ($k=0;$k -lt 8;$k++){ $b[$o+$k]=0 }
            $nb2 = [System.Text.Encoding]::ASCII.GetBytes($secs[$i].Name)
            [Array]::Copy($nb2,0,$b,$o,[Math]::Min(8,$nb2.Length))
        }
        # 重新编号 Index
        for ($i=0; $i -lt $nsec; $i++) { $secs[$i].Index = $i }
    }
}

# ---------- 可选：修节特性 ----------
if ($FixSectionChars) {
    foreach ($s in $secs) {
        if ($s.Char -eq 0) {
            $isCode = $s.Name -match 'retplne|guard|text|INIT|PAGE|code'
            $s.Char = if ($isCode) { 0x60000020 } else { 0x40000040 }
            if (-not $Quiet) { Write-Host ("  节 [{0}] 特性 0 -> 0x{1:X8}" -f $s.Name,$s.Char) }
        }
        # W+X 不允许
        if (($s.Char -band 0x20000000) -and ($s.Char -band 0x80000000)) {
            $s.Char = $s.Char -band 0xDFFFFFFF
            if (-not $Quiet) { Write-Host ("  节 [{0}] 去掉 W+X -> 0x{1:X8}" -f $s.Name,$s.Char) }
        }
    }
}

# ---------- 头字段 ----------
$fhChar = U16 $b ($fhOff+18)
$dllChar = U16 $b ($optOff+70)
$imageBase = U64 $b ($optOff+24)
$secAlign = U32 $b ($optOff+32)
$fileAlign = U32 $b ($optOff+36)
$sizeOfImage = U32 $b ($optOff+56)
$sizeOfHeaders = U32 $b ($optOff+60)
$entry = U32 $b ($optOff+16)
$baseOfCode = U32 $b ($optOff+20)
$subsystem = U16 $b ($optOff+68)

foreach ($k in $Set.Keys) {
    $v = $Set[$k]
    switch ($k) {
        "FileCharacteristics" { $fhChar = [uint16]$v }
        "DllCharacteristics"  { $dllChar = [uint16]$v }
        "ImageBase"            { $imageBase = [uint64]$v }
        "SectionAlignment"     { $secAlign = [uint32]$v }
        "FileAlignment"        { $fileAlign = [uint32]$v }
        "SizeOfHeaders"        { $sizeOfHeaders = [uint32]$v }
        "AddressOfEntryPoint"  { $entry = [uint32]$v }
        "BaseOfCode"           { $baseOfCode = [uint32]$v }
        "Subsystem"            { $subsystem = [uint16]$v }
        "SizeOfImage"          { $sizeOfImage = [uint32]$v }
        "LinkerMajor"          { $b[$optOff+2] = [byte]$v }
        "LinkerMinor"          { $b[$optOff+3] = [byte]$v }
        "OSMajor"              { SetU16 $b ($optOff+40) ([uint16]$v) }
        "OSMinor"              { SetU16 $b ($optOff+42) ([uint16]$v) }
        "ImageMajor"           { SetU16 $b ($optOff+44) ([uint16]$v) }
        "ImageMinor"           { SetU16 $b ($optOff+46) ([uint16]$v) }
        "SubMajor"             { SetU16 $b ($optOff+48) ([uint16]$v) }
        "SubMinor"             { SetU16 $b ($optOff+50) ([uint16]$v) }
        "StackReserve"         { SetU64 $b ($optOff+72) ([uint64]$v) }
        "StackCommit"          { SetU64 $b ($optOff+80) ([uint64]$v) }
        "HeapReserve"          { SetU64 $b ($optOff+88) ([uint64]$v) }
        "HeapCommit"           { SetU64 $b ($optOff+96) ([uint64]$v) }
        "LoaderFlags"          { SetU32 $b ($optOff+104) ([uint32]$v) }
        default { throw "未知字段 $k" }
    }
    if (-not $Quiet) { Write-Host ("  设置 {0} = 0x{1:X}" -f $k,([uint64]$v)) }
}

# ---------- 可选：清数据目录 ----------
if ($StripDebugDir)    { SetU32 $b ($ddOff+6*8) 0;  SetU32 $b ($ddOff+6*8+4) 0;  if(-not $Quiet){Write-Host "  清 DEBUG 目录"} }
if ($StripRelocDir)    { SetU32 $b ($ddOff+5*8) 0;  SetU32 $b ($ddOff+5*8+4) 0;  if(-not $Quiet){Write-Host "  清 BASERELOC 目录"} }
if ($StripLoadConfig)  { SetU32 $b ($ddOff+10*8) 0; SetU32 $b ($ddOff+10*8+4) 0; if(-not $Quiet){Write-Host "  清 LOAD_CONFIG 目录"} }

# ---------- 重新布局 ----------
$hdrEnd = $secTableOff + $nsec*40
$newHdrSize = [uint32](AlignUp ([uint64][Math]::Max([uint64]$sizeOfHeaders,[uint64]$hdrEnd)) ([uint64]$fileAlign))

$outStream = New-Object System.IO.MemoryStream
$hdrBuf = New-Object byte[] $newHdrSize
[Array]::Copy($b, 0, $hdrBuf, 0, [Math]::Min($b.Length, [int]$newHdrSize))
$outStream.Write($hdrBuf, 0, $hdrBuf.Length)

$cur = [uint64]$newHdrSize
foreach ($s in $secs) {
    $rawLen = [uint64]$s.Data.Length
    if ($rawLen -eq 0 -and $s.VS -gt 0 -and $FixZeroRaw) {
        $s.Data = (New-Object byte[] ([int](AlignUp ([uint64]$s.VS) ([uint64]$fileAlign))))
        $rawLen = [uint64]$s.Data.Length
        if (-not $Quiet) { Write-Host ("  节 [{0}] 补零原始数据 0x{1:X}" -f $s.Name,$rawLen) }
    }
    $aligned = AlignUp $rawLen ([uint64]$fileAlign)
    # 注意：SizeOfRawData == 0 时 PointerToRawData 必须为 0，
    # 否则内核 Code Integrity 会拒绝（STATUS_INVALID_IMAGE_HASH / Win32 577）
    if ($aligned -eq 0) { $s.NewRP = [uint32]0 } else { $s.NewRP = [uint32]$cur }
    $s.NewRS = [uint32]$aligned
    $pad = New-Object byte[] ([int]($aligned - $rawLen))
    $outStream.Write($s.Data, 0, $s.Data.Length)
    if ($pad.Length -gt 0) { $outStream.Write($pad, 0, $pad.Length) }
    $cur += $aligned
}

$outBytes = $outStream.ToArray()
$outStream.Dispose()

# ---------- 写回节头 ----------
for ($i=0; $i -lt $nsec; $i++) {
    $s = $secs[$i]
    $o = $secTableOff + $i*40
    SetU32 $outBytes ($o+16) $s.NewRS
    SetU32 $outBytes ($o+20) $s.NewRP
    SetU32 $outBytes ($o+36) $s.Char
    # VirtualSize / VirtualAddress 保持
}

# SizeOfCode / SizeOfInitData / SizeOfUninitData
$szCode=0; $szInit=0; $szUninit=0
foreach ($s in $secs) {
    if ($s.Char -band 0x20) { $szCode += $s.NewRS }
    elseif ($s.Char -band 0x40) { $szInit += $s.NewRS }
    elseif ($s.Char -band 0x80) { $szUninit += $s.VS }
}
SetU32 $outBytes ($optOff+4)  ([uint32]$szCode)
SetU32 $outBytes ($optOff+8)  ([uint32]$szInit)
SetU32 $outBytes ($optOff+12) ([uint32]$szUninit)

SetU16 $outBytes ($fhOff+18) $fhChar
SetU16 $outBytes ($optOff+70) $dllChar
SetU64 $outBytes ($optOff+24) $imageBase
SetU32 $outBytes ($optOff+32) $secAlign
SetU32 $outBytes ($optOff+36) $fileAlign
SetU32 $outBytes ($optOff+56) $sizeOfImage
SetU32 $outBytes ($optOff+60) $newHdrSize
SetU32 $outBytes ($optOff+16) $entry
SetU32 $outBytes ($optOff+20) $baseOfCode
SetU16 $outBytes ($optOff+68) $subsystem

# ---------- CheckSum ----------
$csOff = $optOff + 64
SetU32 $outBytes $csOff 0
[uint64]$sum = 0
$n = $outBytes.Length
$i = 0
while ($i + 1 -lt $n) {
    $w = [uint32]$outBytes[$i] -bor ([uint32]$outBytes[$i+1] -shl 8)
    $sum += $w
    $sum = ($sum -band 0xFFFF) + ($sum -shr 16)
    $i += 2
}
if ($i -lt $n) { $sum += [uint32]$outBytes[$i]; $sum = ($sum -band 0xFFFF) + ($sum -shr 16) }
$sum = ($sum -band 0xFFFF) + ($sum -shr 16)
$sum += [uint64]$n
SetU32 $outBytes $csOff ([uint32]($sum -band 0xFFFFFFFF))

[System.IO.File]::WriteAllBytes($dst, $outBytes)
if (-not $Quiet) { Write-Host ("  -> {0}  ({1} 字节)" -f $dst, $outBytes.Length) }
