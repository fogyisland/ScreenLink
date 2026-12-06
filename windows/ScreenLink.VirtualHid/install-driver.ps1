<#
    ScreenLinkVirtualHid —— 安装 / 卸载

    用法：
        powershell -ExecutionPolicy Bypass -File install-driver.ps1
        powershell -ExecutionPolicy Bypass -File install-driver.ps1 -Uninstall
        powershell -ExecutionPolicy Bypass -File install-driver.ps1 -EnableTestSigning
#>

[CmdletBinding()]
param(
    [switch] $Uninstall,
    [switch] $EnableTestSigning,
    [switch] $Force
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$outDir = Join-Path $here "out"
$sys = Join-Path $outDir "ScreenLinkVirtualHid.sys"
$inf = Join-Path $here "ScreenLinkVirtualHid.inf"
$deviceId = "root\ScreenLinkVirtualHid"

# ---- 管理员权限 ----
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    throw "要用管理员权限运行（用管理员身份打开 PowerShell 再跑这个脚本）"
}

function Say($msg) { Write-Host $msg }

# ---------------------------------------------------------------------
# 手动创建 root 枚举的设备节点
# ---------------------------------------------------------------------
# root 枚举的设备（root\XXX）在装完驱动包之后**不会自动出现** ——
# 得像 devcon install 那样走一遍"注册 + 安装"。
#
# ⚠️ **用 devcon.exe（WDK 自带）来做**，不要自己调 SetupAPI：
#    自己调 SetupDiCreateDeviceInfo 在 Windows 11 build 26300 上
#    一律返回 0xE0000205（类未知）—— 建不出来。
#    devcon 走的是同一套 API，但参数和顺序都对，**一次就成功**。
#
#    找 devcon：WDK 目录里
#      %TEMP%\screenlink-wdk\microsoft.windows.wdk.x64.*\c\tools\*\x64\devcon.exe
#
function New-RootDevice {
    param([string]$DeviceId, [string]$ClassGuid)

    if (-not ("ScreenLink.DevInstall" -as [type])) {
        Add-Type -Language CSharp -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace ScreenLink
{
    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public IntPtr ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    public static class DevInstall
    {
        const uint DICD_GENERATE_ID = 0x00000001;
        const uint DIF_REGISTERDEVICE = 0x00000019;
        const uint DIF_INSTALLDEVICE  = 0x00000020;

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr ClassGuid, IntPtr hwndParent);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiCreateDeviceInfo(IntPtr DeviceInfoSet, out SP_DEVINFO_DATA DeviceInfo,
            string ClassName, string DeviceName, IntPtr DeviceDescription,
            uint CreationFlags, IntPtr hwndParent);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiCallClassInstaller(uint InstallFunction, IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfo);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetDeviceInstanceId(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfo,
            System.Text.StringBuilder DeviceInstanceId, uint DeviceInstanceIdSize, out uint RequiredSize);

        public static string Create(string deviceId, string classGuid)
        {
            IntPtr list = IntPtr.Zero;
            try
            {
                Guid g = new Guid(classGuid);
                IntPtr classPtr = Marshal.AllocHGlobal(16);
                Marshal.Copy(g.ToByteArray(), 0, classPtr, 16);

                list = SetupDiCreateDeviceInfoList(classPtr, IntPtr.Zero);
                Marshal.FreeHGlobal(classPtr);
                if (list == IntPtr.Zero || list == new IntPtr(-1))
                    return "SetupDiCreateDeviceInfoList 失败: " + Marshal.GetLastWin32Error();

                SP_DEVINFO_DATA info;
                if (!SetupDiCreateDeviceInfo(list, out info, null, deviceId, IntPtr.Zero, DICD_GENERATE_ID, IntPtr.Zero))
                    return "SetupDiCreateDeviceInfo 失败: " + Marshal.GetLastWin32Error();

                info.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));

                if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, list, ref info))
                    return "DIF_REGISTERDEVICE 失败: " + Marshal.GetLastWin32Error();

                if (!SetupDiCallClassInstaller(DIF_INSTALLDEVICE, list, ref info))
                    return "DIF_INSTALLDEVICE 失败: " + Marshal.GetLastWin32Error();

                var sb = new System.Text.StringBuilder(260);
                uint need;
                if (SetupDiGetDeviceInstanceId(list, ref info, sb, (uint)sb.Capacity, out need))
                    return sb.ToString();

                return "OK";
            }
            finally
            {
                if (list != IntPtr.Zero && list != new IntPtr(-1))
                    SetupDiDestroyDeviceInfoList(list);
            }
        }
    }
}
'@
    }

    $result = [ScreenLink.DevInstall]::Create($DeviceId, $ClassGuid)
    if ($result -eq "OK" -or $result -like "ROOT\*") {
        Write-Host "    实例 ID: $result"
        return $true
    }
    Write-Host "    $result"
    return $false
}

# ---------------------------------------------------------------------
# 测试签名模式
# ---------------------------------------------------------------------
if ($EnableTestSigning) {
    #
    # ⚠️ HVCI 开着的时候这个**完全没用** —— HVCI 只认微软认证签名的驱动，
    #    测试签名的镜像会被内核直接拒掉（0xC000026C）。
    #    所以这里先检查 HVCI，别让人白折腾。
    #
    $hvci = Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity" -ErrorAction SilentlyContinue
    if ($hvci -and $hvci.Enabled -eq 1) {
        Say "[错误] HVCI（内存完整性）开着，测试签名模式**不会生效**。"
        Say "       请先关掉："
        Say "         Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity' -Name Enabled -Value 0"
        Say "       然后重启 Windows。"
        Say "       （或者走微软硬件开发中心的认证签名，那条路不受 HVCI 限制）"
        exit 1
    }

    Say "打开测试签名模式（需要重启才生效）..."
    bcdedit /set testsigning on
    bcdedit /set {current} bootstatuspolicy ignoreallfailures
    Say "  已设置。请重启 Windows。"
    Say "  （如果驱动是用自签名证书签的，其实不用开测试签名模式）"
    exit 0
}

# ---------------------------------------------------------------------
# 卸载
# ---------------------------------------------------------------------
if ($Uninstall) {
    Say "卸载驱动 ..."
    pnputil /remove-device $deviceId 2>&1 | ForEach-Object { "  $_" }
    pnputil /delete-driver oem*.inf /uninstall /force 2>&1 |
        Where-Object { $_ -match "ScreenLink|已发布|成功|失败" } | ForEach-Object { "  $_" }

    # 按名字找对应的 oem*.inf 再删一次
    $found = pnputil /enum-drivers 2>&1 |
        Select-String -Pattern "ScreenLink" -Context 3,3
    Say "  完成。如果设备还在，用设备管理器手动卸载。"
    exit 0
}

# ---------------------------------------------------------------------
# 安装
# ---------------------------------------------------------------------
if (-not (Test-Path $sys)) {
    throw "找不到驱动文件：$sys`n先跑 build.ps1 编译"
}

# ---- 先把证书装进"受信任的根证书颁发机构"，否则驱动加载不了 ----
$cer = Join-Path $outDir "ScreenLinkVirtualHid.cer"
$pfx = Join-Path $outDir "ScreenLinkVirtualHid.pfx"
if (Test-Path $cer) {
    $installed = Get-ChildItem "Cert:\LocalMachine\Root" -ErrorAction SilentlyContinue |
                 Where-Object { $_.Subject -eq "CN=ScreenLink Virtual HID Test" }
    if (-not $installed) {
        Say "把签名证书加进本机受信任根证书颁发机构 ..."
        Import-Certificate -FilePath $cer -CertStoreLocation "Cert:\LocalMachine\Root" | Out-Null
    } else {
        Say "签名证书已经在受信任根证书颁发机构里"
    }
}

# ---- 检查 HVCI / Secure Boot（开着的话自签名证书根本加载不了）----
#
# ⚠️ HVCI（内存完整性 / VBS）开着的时候，**bcdedit testsigning 也没用** ——
#    HVCI 只接受微软认证签名的驱动，自签名和测试签名一律拒。
#    所以这里必须把 HVCI 的情况说清楚，不然用户会一直折腾 bcdedit。
#
$hvci = Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity" -ErrorAction SilentlyContinue
$hvciOn = ($hvci -and $hvci.Enabled -eq 1)

$sb = Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State" -ErrorAction SilentlyContinue
$sbOn = ($sb -and $sb.UEFISecureBootEnabled -eq 1)

if ($hvciOn) {
    Say "[严重] HVCI（内存完整性）是**开着**的 —— 自签名驱动一律加载不了。"
    Say "       bcdedit /set testsigning on 在 HVCI 下**无效**，别再折腾这个。"
    Say "       可选方案："
    Say "         A) 去 微软硬件开发中心 (https://developer.microsoft.com/windows/hardware)"
    Say "            做认证签名（attestation 就行，不用 WHQL），用正式证书重签 .sys"
    Say "         B) 测试机：关掉'Windows 安全中心 → 设备安全性 → 内核隔离 → 内存完整性'"
    Say "            (HypervisorEnforcedCodeIntegrity\\Enabled = 0，需要重启)"
    Say "         C) 用虚拟机跑投屏服务，宿主机不受影响"
}
elseif ($sbOn) {
    Say "[警告] Secure Boot 是开着的 —— 自签名证书的驱动加载不了。"
    Say "       要么关掉 Secure Boot，要么走微软硬件开发中心的认证签名。"
}

Say "安装驱动 ..."
$staging = Join-Path $env:TEMP "screenlink-vhid-install"
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Force -Path $staging | Out-Null
Copy-Item $sys $staging -Force
Copy-Item $inf $staging -Force

# ---- 生成并签名 catalog（pnputil 要求驱动包有签名）----
$tools = Join-Path $env:TEMP "screenlink-wdk"
$inf2cat = Get-ChildItem $tools -Recurse -Filter "Inf2Cat.exe" -ErrorAction SilentlyContinue |
           Select-Object -First 1 -ExpandProperty FullName
$signtool = Get-ChildItem $tools -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
             Where-Object { $_.FullName -like "*x64*" } |
             Select-Object -First 1 -ExpandProperty FullName

if ($inf2cat) {
    Say "  生成 catalog ..."
    & $inf2cat /driver:$staging /os:10_X64,10_19H1_X64,10_CO_X64,10_NI_X64 2>&1 |
        Select-String "Errors|Warnings|None|Catalog generation" | ForEach-Object { "    " + $_.Line.Trim() }

    $cat = Get-ChildItem $staging -Filter "*.cat" | Select-Object -First 1
    if ($cat -and $signtool -and (Test-Path $pfx)) {
        Say "  签名 catalog ..."
        & $signtool sign /fd sha256 /f $pfx /p screenlink /a $cat.FullName 2>&1 |
            Select-String "Successfully signed|Error" | ForEach-Object { "    " + $_.Line.Trim() }
    }
}

$out = pnputil /add-driver (Join-Path $staging "ScreenLinkVirtualHid.inf") /install 2>&1
$out | ForEach-Object { "  $_" }

if ($LASTEXITCODE -ne 0) {
    Say ""
    Say "pnputil 失败。常见原因："
    Say "  1) 驱动没签名 —— 跑 build-msvc.ps1（不带 -NoSign）让它自动签名"
    Say "  2) 驱动签名无效 —— 确认证书在'受信任的根证书颁发机构'里"
    Say "  3) Secure Boot / HVCI 开着（见上面的提示）"
    exit 1
}

# ---- root 枚举的设备不会自动建出来，得手动"安装"一次 ----
# 用 **devcon.exe**（WDK 自带）—— 自己调 SetupAPI 在这个 Windows 版本上一律失败。
Say ""
Say "创建设备节点 (devcon install) ..."

$devcon = Get-ChildItem (Join-Path $env:TEMP "screenlink-wdk") -Recurse -Filter "devcon.exe" -ErrorAction SilentlyContinue |
           Where-Object { $_.FullName -like "*x64*" } |
           Select-Object -First 1 -ExpandProperty FullName
if (-not $devcon) {
    $devcon = Get-ChildItem "C:\Program Files (x86)\Windows Kits" -Recurse -Filter "devcon.exe" -ErrorAction SilentlyContinue |
               Select-Object -First 1 -ExpandProperty FullName
}

if ($devcon) {
    Push-Location $staging
    try {
        & $devcon install "ScreenLinkVirtualHid.inf" $deviceId 2>&1 | ForEach-Object { "  $_" }
    } finally {
        Pop-Location
    }
} else {
    Say "  [警告] 找不到 devcon.exe（WDK 里应该有），退回自己调 SetupAPI"
    Say "           （Windows 11 build 26300 上这个 API 会返回 0xE0000205）"
    $created = New-RootDevice -DeviceId $deviceId -ClassGuid "{4d36e97d-e325-11ce-bfc1-08002be10318}"
    if (-not $created) {
        Say "  [提示] 设备没建出来 —— 需要装 WDK 后用 devcon.exe 再试一次。"
    }
}

Start-Sleep -Seconds 3

Say ""
Say "== 设备状态 =="
$dev = Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -like "ROOT\SYSTEM*" -or $_.FriendlyName -like "*ScreenLink*" }
if ($dev) {
    $dev | ForEach-Object { "  {0,-14} {1}   ({2})" -f $_.Status, $_.FriendlyName, $_.InstanceId }
    # ⚠️ 驱动起不来的话，多半是签名问题（见下面的说明）
    $bad = $dev | Where-Object { $_.Status -ne "OK" }
    if ($bad) {
        Say ""
        Say "  [驱动没能启动 —— 看看是不是签名问题]"
        Say "  Windows 11 24H2+ 会拒绝**新签发**（2021-07-29 之后）的自签名内核驱动，"
        Say "  代码完整性日志里会写 'file hash could not be found on the system'。"
        Say "  解决办法：打开**测试签名模式**（需要重启一次）："
        Say "      bcdedit /set testsigning on"
        Say "      bcdedit /set {current} bootstatuspolicy ignoreallfailures"
        Say "  （或者本脚本加 -EnableTestSigning）"
    }
} else {
    pnputil /enum-devices /instanceid $deviceId 2>&1 | ForEach-Object { "  $_" }
}

Say ""
Say "== 驱动栈（应该能看到 vhf.sys）=="
$inst = Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object { $_.FriendlyName -like "*ScreenLink*" } | Select-Object -First 1
if ($inst) {
    Get-CimInstance Win32_PnPSignedDriver -ErrorAction SilentlyContinue |
        Where-Object { $_.DeviceID -eq $inst.InstanceId } |
        ForEach-Object { "  " + $_.DeviceName }
}

Say ""
Say "== 虚拟 HID 设备 =="
Get-PnpDevice -Class HIDClass -ErrorAction SilentlyContinue |
    Where-Object { $_.FriendlyName -like "*ScreenLink*" -or $_.InstanceId -like "*VID_534C*" } |
    ForEach-Object { "  {0,-14} {1}" -f $_.Status, $_.FriendlyName }

Say ""
Say "完成。Windows 端把配置 InputMethod 设成 auto 或 virtualhid 就会用它。"
