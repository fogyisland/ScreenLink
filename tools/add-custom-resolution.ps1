<#
    add-custom-resolution.ps1 —— 给物理显示器加自定义分辨率（EDID 覆盖）

    为什么需要
    ----------
    「原始分辨率」的上限 = **Windows 桌面有多少像素**。
    平板是 3048×2032，而物理显示器的 EDID 只声明 1920×1080，
    所以平板「1:1」只能显示 1920×1072（占屏宽 63%，其余全是黑边）。

    做法：往显示器的 EDID 里加详细时序（Detailed Timing Descriptor），
    再把改好的 EDID 写成注册表里的 EDID_OVERRIDE —— Windows 会照它列模式。
    （CRU 用的就是这一招。）

    ⚠️ 风险：加进去的模式**显示器不一定真的能显示**。
       这台机器的显示器 EDID 声明的最大像素时钟是 170 MHz：
         2560×1440@60 → 241.7 MHz   超规格，物理屏很可能黑屏
         2560×1440@30 → 120.8 MHz   规格内
       黑屏时平板照样有画面（采集读的是显存，不经过显示器）；
       用远程桌面（RDP）打开设置窗口把分辨率切回 1920×1080 即可，
       或者跑本脚本的 -Rollback。

    用法
    ----
        powershell -ExecutionPolicy Bypass -File tools\add-custom-resolution.ps1 -List
        powershell -ExecutionPolicy Bypass -File tools\add-custom-resolution.ps1 -Apply -Restart
        powershell -ExecutionPolicy Bypass -File tools\add-custom-resolution.ps1 -Rollback -Restart

    必须**以管理员身份**运行（要写 HKLM）。
#>

[CmdletBinding()]
param(
    [switch] $List,
    [switch] $Apply,
    [switch] $Rollback,
    [switch] $Restart,
    [switch] $WriteEdidToo,                        # 连 EDID 本体一起改（驱动直接读注册表时需要）
    [string] $Monitor = "",                       # 显示器实例 ID 片段；留空 = 自动挑
    [int]    $Width = 2560,
    [int]    $Height = 1440,
    [int[]]  $Rates = @(60, 30),
    [string] $BackupDir = "$env:ProgramData\ScreenLink\edid-backup"
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

# ---------------------------------------------------------------------
# EDID 工具
# ---------------------------------------------------------------------

function Get-MonitorKeys {
    <#  已连接（Status=OK）的显示器 + 它的 Device Parameters 注册表路径。 #>
    Get-PnpDevice -Class Monitor -ErrorAction SilentlyContinue |
        Where-Object { $_.Status -eq 'OK' -and $_.InstanceId -notlike 'DISPLAY\DEFAULT_MONITOR*' } |
        ForEach-Object {
            [pscustomobject]@{
                Name       = $_.FriendlyName
                InstanceId = $_.InstanceId
                Key        = "HKLM:\SYSTEM\CurrentControlSet\Enum\$($_.InstanceId)\Device Parameters"
            }
        }
}

function Get-Edid([string] $Key, [string] $Name) {
    $p = Get-ItemProperty -Path $Key -ErrorAction SilentlyContinue
    if (-not $p) { return $null }
    $v = $p.$Name
    if ($v -is [byte[]] -and $v.Length -ge 128) { return $v }
    return $null
}

function Test-FreeSlot([byte[]] $Edid, [int] $Off) {
    <#  槽位为空：前 3 字节全 0，且第 4 字节是 0x00 或 0x10（哑描述符）。 #>
    if ($Off + 17 -ge $Edid.Length) { return $false }
    return ($Edid[$Off] -eq 0 -and $Edid[$Off + 1] -eq 0 -and $Edid[$Off + 2] -eq 0 -and
            ($Edid[$Off + 3] -eq 0x00 -or $Edid[$Off + 3] -eq 0x10))
}

function Get-DescriptorType([byte[]] $Edid, [int] $Off) {
    if ($Edid[$Off] -eq 0 -and $Edid[$Off + 1] -eq 0 -and $Edid[$Off + 2] -eq 0) { return $Edid[$Off + 3] }
    return -1     # 是详细时序
}

function Get-ExistingModes([byte[]] $Edid) {
    <#  EDID 里已经有的模式（"宽x高@Hz"），用来避免重复添加。 #>
    $list = @()
    foreach ($off in 54, 72, 90, 108) {
        if ($off + 17 -ge $Edid.Length) { continue }
        if ((Get-DescriptorType $Edid $off) -ne -1) { continue }
        $d = $Edid[$off..($off + 17)]
        $clk = ((([int]$d[1]) -shl 8) -bor [int]$d[0]) * 10
        $ha = [int]$d[2] -bor ((([int]$d[4]) -band 0xF0) -shl 4)
        $hb = [int]$d[3] -bor ((([int]$d[4]) -band 0x0F) -shl 8)
        $va = [int]$d[5] -bor ((([int]$d[7]) -band 0xF0) -shl 4)
        $vb = [int]$d[6] -bor ((([int]$d[7]) -band 0x0F) -shl 8)
        $ht = $ha + $hb; $vt = $va + $vb
        if ($ht -le 0 -or $vt -le 0) { continue }
        $hz = [int][math]::Round($clk * 1000 / ($ht * $vt))
        $list += "{0}x{1}@{2}" -f $ha, $va, $hz
    }
    return $list
}

function New-CvtRbTiming {
    <#
        生成一条 CVT-RB v2（Reduced Blanking）详细时序。
        固定消隐：水平 48+32+80 = 160，垂直 3+5+33 = 41。
        像素时钟 = (宽+160) × (高+41) × 刷新率。
    #>
    param([int] $W, [int] $H, [int] $Hz)

    $hFront = 48; $hSync = 32; $hBack = 80
    $vFront = 3;  $vSync = 5;  $vBack = 33
    $hBlank = $hFront + $hSync + $hBack
    $vBlank = $vFront + $vSync + $vBack
    $hTotal = $W + $hBlank
    $vTotal = $H + $vBlank

    $clock10k = [int][math]::Round(($hTotal * $vTotal * $Hz) / 10000.0)

    $b = New-Object byte[] 18
    $b[0]  = $clock10k -band 0xFF
    $b[1]  = ($clock10k -shr 8) -band 0xFF
    $b[2]  = $W -band 0xFF
    $b[3]  = $hBlank -band 0xFF
    $b[4]  = ((($W -shr 8) -band 0xF) -shl 4) -bor (($hBlank -shr 8) -band 0xF)
    $b[5]  = $H -band 0xFF
    $b[6]  = $vBlank -band 0xFF
    $b[7]  = ((($H -shr 8) -band 0xF) -shl 4) -bor (($vBlank -shr 8) -band 0xF)
    $b[8]  = $hFront -band 0xFF
    $b[9]  = $hSync -band 0xFF
    $b[10] = ($vFront -band 0xF) -bor (($vSync -band 0xF) -shl 4)
    $b[11] = ((($hFront -shr 8) -band 0x3) -shl 6) -bor ((($hSync -shr 8) -band 0x3) -shl 4) -bor
             ((($vFront -shr 4) -band 0x3) -shl 2) -bor (($vSync -shr 4) -band 0x3)
    # 0x18 = 非隔行 + 数字分离同步；0xC0 = 水平/垂直同步都是正极性（CVT-RB 的要求）
    $b[12] = 0x18
    $b[13] = 0xC0
    # 14~16：图像物理尺寸（mm）。原 EDID 这里就是 0，保持一致，免得 Windows 改 DPI 缩放
    $b[14] = 0; $b[15] = 0; $b[16] = 0
    $b[17] = 0

    [pscustomobject]@{
        Bytes     = $b
        ClockMHz  = [math]::Round($clock10k / 100.0, 1)
        HTotal    = $hTotal
        VTotal    = $vTotal
        Text      = "{0}x{1}@{2}Hz  像素时钟 {3} MHz  消隐 {4}/{5}" -f $W, $H, $Hz, [math]::Round($clock10k / 100.0, 1), $hBlank, $vBlank
    }
}

function Set-EdidChecksum([byte[]] $Edid) {
    $sum = 0
    for ($i = 0; $i -lt 127; $i++) { $sum += $Edid[$i] }
    $Edid[127] = (256 - ($sum % 256)) % 256
    return $Edid
}

function Show-Edid([byte[]] $Edid, [string] $Tag) {
    "  ── $Tag（$($Edid.Length) 字节）"
    foreach ($off in 54, 72, 90, 108) {
        if ($off + 17 -ge $Edid.Length) { continue }
        $d = $Edid[$off..($off + 17)]
        if ($d[0] -eq 0 -and $d[1] -eq 0) {
            $t = $d[3]
            $nm = switch ($t) {
                0xFD { "范围限制" } 0xFC { "名称" } 0xFF { "厂商名" } 0xFE { "文本" }
                0xFB { "色彩" } 0xFA { "标准时序" } 0x10 { "（空）" } 0x00 { "（空）" }
                default { "描述符 0x{0:X2}" -f $t }
            }
            $extra = ""
            if ($t -eq 0xFD) {
                $extra = "  垂直 {0}~{1} Hz，水平 {2}~{3} kHz，最大像素时钟 {4} MHz" -f $d[5], $d[6], $d[7], $d[8], ($d[9] * 10)
            }
            "     偏移 {0,3}: {1}{2}" -f $off, $nm, $extra
        }
        else {
            # ⚠️ 必须先转成 int：PowerShell 的 -shl 会按**左操作数**的类型算，
            #    [byte]0x3A -shl 8 会溢出成 0（像素时钟就显示成 0.02 MHz 了）。
            $clk = ((([int]$d[1]) -shl 8) -bor [int]$d[0]) * 10
            $ha = [int]$d[2] -bor ((([int]$d[4]) -band 0xF0) -shl 4)
            $hb = [int]$d[3] -bor ((([int]$d[4]) -band 0x0F) -shl 8)
            $va = [int]$d[5] -bor ((([int]$d[7]) -band 0xF0) -shl 4)
            $vb = [int]$d[6] -bor ((([int]$d[7]) -band 0x0F) -shl 8)
            $ht = $ha + $hb; $vt = $va + $vb
            $hz = if ($ht -gt 0 -and $vt -gt 0) { [math]::Round($clk * 1000 / ($ht * $vt), 1) } else { 0 }
            "     偏移 {0,3}: {1}x{2}  ≈{3} Hz  像素时钟 {4} MHz" -f $off, $ha, $va, $hz, ($clk / 1000)
        }
    }
}

# ---------------------------------------------------------------------
# 主流程
# ---------------------------------------------------------------------

$isAdmin = ([Security.Principal.WindowsPrincipal] `
        [Security.Principal.WindowsIdentity]::GetCurrent()
    ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if (-not $isAdmin) { throw "必须以管理员身份运行（要写 HKLM 注册表）" }

$monitors = @(Get-MonitorKeys)
if ($monitors.Count -eq 0) { throw "找不到已连接的显示器（Status=OK 且不是 DEFAULT_MONITOR）" }

$target = if ($Monitor) {
    $monitors | Where-Object { $_.InstanceId -like "*$Monitor*" } | Select-Object -First 1
}
else { $monitors[0] }

if (-not $target) {
    "可选的显示器："
    $monitors | ForEach-Object { "  · $($_.InstanceId)   $($_.Name)" }
    throw "没有匹配 -Monitor '$Monitor' 的显示器"
}

"═══ 目标显示器 ═══"
"  名称: $($target.Name)"
"  实例: $($target.InstanceId)"
"  注册表: $($target.Key)"
""

$edid = Get-Edid $target.Key "EDID"
if (-not $edid) { throw "读不到原始 EDID：$($target.Key)" }
$override = Get-Edid $target.Key "EDID_OVERRIDE"

Show-Edid $edid "当前生效的原始 EDID"
if ($override) { Show-Edid $override "已存在的 EDID_OVERRIDE" }
""

if ($List) { exit 0 }

# ---------------- 回滚 ----------------
if ($Rollback) {
    "═══ 回滚 ═══"
    $safeName = ($target.InstanceId -replace '[\\/:]', '_')
    $bakFile = Join-Path $BackupDir "$safeName.original-edid.bin"

    if (Get-ItemProperty -Path $target.Key -Name EDID_OVERRIDE -ErrorAction SilentlyContinue) {
        Remove-ItemProperty -Path $target.Key -Name EDID_OVERRIDE -Force
        "  已删除 EDID_OVERRIDE"
    }
    else { "  本来就没有 EDID_OVERRIDE" }

    if (Test-Path $bakFile) {
        $orig = [System.IO.File]::ReadAllBytes($bakFile)
        New-ItemProperty -Path $target.Key -Name "EDID" -PropertyType Binary -Value $orig -Force | Out-Null
        "  已用备份还原 EDID 本体（$($orig.Length) 字节）"
    }
    else { "  没有 EDID 备份（EDID 本体没被改过）" }

    if ($Restart) {
        "  重启显示器设备让改动生效…"
        & pnputil /restart-device "$($target.InstanceId)" 2>&1 | ForEach-Object { "    $_" }
    }
    exit 0
}

if (-not $Apply) { throw "请指定 -List / -Apply / -Rollback 之一" }

# ---------------- 备份 ----------------
New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null
$safe = ($target.InstanceId -replace '[\\/:]', '_')
$bakEdid = Join-Path $BackupDir "$safe.original-edid.bin"
$bakMeta = Join-Path $BackupDir "$safe.txt"

if (-not (Test-Path $bakEdid)) {
    [System.IO.File]::WriteAllBytes($bakEdid, $edid)
    "═══ 已备份原始 EDID ═══"
    "  $bakEdid"
}
else { "═══ 备份已存在（保留最初的原始 EDID）═══" }
Set-Content -Path $bakMeta -Value @(
    "显示器: $($target.Name)"
    "实例: $($target.InstanceId)"
    "注册表: $($target.Key)"
    "备份时间: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
    "回滚: powershell -ExecutionPolicy Bypass -File tools\add-custom-resolution.ps1 -Rollback -Restart -Monitor `"$($target.InstanceId)`""
) -Encoding UTF8
""

# ---------------- 改 EDID ----------------
# 以"已有的覆盖"为基底（保留之前加过的模式），没有就基于原始 EDID
$new = New-Object byte[] $edid.Length
[Array]::Copy($(if ($override) { $override } else { $edid }), $new, $edid.Length)

# 1) 干掉「范围限制」描述符（它会按最大像素时钟过滤掉我们加的模式）。
#    这台机器的原始 EDID 里那条本身就是坏的（min > max），Windows 多半直接忽略，
#    但保险起见换成空描述符。
$rangeOff = -1
foreach ($off in 54, 72, 90, 108) {
    if ((Get-DescriptorType $new $off) -eq 0xFD) { $rangeOff = $off; break }
}
if ($rangeOff -ge 0) {
    for ($i = 0; $i -lt 18; $i++) { $new[$rangeOff + $i] = 0 }
    $new[$rangeOff + 3] = 0x10      # 哑描述符
    "  已把偏移 $rangeOff 的「范围限制」描述符清空（不再按像素时钟过滤模式）"
}

# 2) 往空槽位里塞新时序
$free = @(54, 72, 90, 108 | Where-Object { Test-FreeSlot $new $_ })
# 偏移 54 是原生时序，不能占
$free = $free | Where-Object { $_ -ne 54 }

$added = @()
$existing = Get-ExistingModes $new
"  已有模式: $($existing -join ', ')"
foreach ($hz in $Rates) {
    $t = New-CvtRbTiming -W $Width -H $Height -Hz $hz
    $key = "{0}x{1}@{2}" -f $Width, $Height, $hz
    if ($existing -contains $key) {
        "  = $key 已存在，跳过"
        continue
    }
    if ($free.Count -eq 0) {
        "  ⚠️ 没有空槽位了，跳过 $($t.Text)"
        continue
    }
    $off = $free[0]
    $free = $free[1..($free.Count - 1)]
    [Array]::Copy($t.Bytes, 0, $new, $off, 18)
    $added += $t
    "  + 偏移 $off ← $($t.Text)"
}

if ($added.Count -eq 0) {
    "  （没有新增模式：想要的模式 EDID 里已经有了）"
}

$new = Set-EdidChecksum $new

"═══ 新的 EDID ═══"
Show-Edid $new "即将写入 EDID_OVERRIDE"
""

# ---------------- 写入 ----------------
New-ItemProperty -Path $target.Key -Name "EDID_OVERRIDE" -PropertyType Binary -Value $new -Force | Out-Null
"═══ 已写入 EDID_OVERRIDE ═══"
"  $($target.Key)\EDID_OVERRIDE （$($new.Length) 字节）"
""

if ($WriteEdidToo) {
    # 有些显卡驱动（这台机器的 Intel 驱动就开了 ReadEDIDFromRegistry=1）
    # **直接读注册表里的 EDID**，根本不看 EDID_OVERRIDE —— 只写覆盖等于白写。
    # 原始 EDID 已经备份过，所以这里可以放心把改好的内容也写进 EDID 本体。
    New-ItemProperty -Path $target.Key -Name "EDID" -PropertyType Binary -Value $new -Force | Out-Null
    "═══ 已同时改写 EDID 本体（-WriteEdidToo）═══"
    "  $($target.Key)\EDID （$($new.Length) 字节）"
    "  原始值备份在: $bakEdid"
    ""
}

if ($Restart) {
    "═══ 重启显示器设备让改动生效 ═══"
    & pnputil /restart-device "$($target.InstanceId)" 2>&1 | ForEach-Object { "    $_" }
    ""
}

"═══ 下一步 ═══"
"  1. 打开设置窗口「显示分辨率」卡片，看下拉框里有没有 $($Width)x$($Height)"
"     （代理每 10 秒上报一次可用模式，等 10~20 秒）"
"  2. 选一个模式点「应用」"
"     · $($Width)x$($Height)@30  像素时钟约 121 MHz  —— 在显示器声明的 170 MHz 之内，最稳"
"     · $($Width)x$($Height)@60  像素时钟约 242 MHz  —— 超规格，物理屏可能黑屏"
"  3. 物理屏黑屏时：用远程桌面（RDP）打开设置窗口切回 1920x1080，"
"     或跑：powershell -ExecutionPolicy Bypass -File tools\add-custom-resolution.ps1 -Rollback -Restart"
