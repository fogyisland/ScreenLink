<#
.SYNOPSIS
    装一个「虚拟显示器」，让 Windows 有真正的渲染目标（模拟外接显示器）。

.DESCRIPTION
    为什么需要：
      这台机器的 USB-C 口是 DP Alt Mode 输出（DisplayPort）。
      EnumDisplayDevices 能看到它（DISPLAY2 / DISPLAY3），但因为没接显示器，
      分辨率是 0×0 —— Windows 不会往它上面画东西。

      想让「控制台画面」能被投到平板上，就必须给会话一个**真实存在**的显示目标。
      两条路：
        A. 插一个真实的 USB-C/DP 显示器（DISPLAY2 立刻变成 1920×1080 之类）
        B. 装一个**虚拟显示器驱动**（IddCx），凭空造一块屏幕出来 —— 就是"把程序模拟成显示器"

    本脚本负责 B 的安装与验证：
      1. 先看系统里有没有已经装好的虚拟显示器（很多机器自带了 IddCx 虚拟屏）；
      2. 没有的话，检查 tools\ 下有没有虚拟显示器安装包，有就装；
      3. 装完/已有的话，列出所有显示设备，确认出现了新的一块。

.PARAMETER Installer
    虚拟显示器安装包（.exe/.msi）。常见选择：
      * spacedesk 的驱动包（spacedeskDRIVER.exe）—— 免费、已签名、静默安装
      * 任意 IddCx 间接显示驱动（需要驱动签名）

.PARAMETER SessionId
    要检查的会话（0 = 服务会话，1 = 物理控制台）。默认都看。

.EXAMPLE
    powershell -File tools\install-virtual-display.ps1
    powershell -File tools\install-virtual-display.ps1 -Installer D:\dl\spacedeskDRIVER.exe
#>
[CmdletBinding()]
param(
    [string]$Installer = "",
    [int[]]$SessionId = @(0, 1)
)

$ErrorActionPreference = "Continue"

function Write-Section($text) {
    Write-Host ""
    Write-Host "== $text ==" -ForegroundColor Cyan
}

function Get-DisplayDevices {
    # 用 .NET 直接调 EnumDisplayDevices
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class DisplayEnum {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICE {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DEVMODE {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY;
        public int dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2;
        public int dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplayDevices(string lpDevice, uint iDevNum, ref DISPLAY_DEVICE dd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string dev, int mode, ref DEVMODE dm);

    public static string[] List() {
        var lines = new List<string>();
        for (int i = 0; ; i++) {
            var dd = new DISPLAY_DEVICE {
                cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE)),
                DeviceName = "", DeviceString = "", DeviceID = "", DeviceKey = ""
            };
            if (!EnumDisplayDevices(null, (uint)i, ref dd, 0)) break;

            var dm = new DEVMODE {
                dmDeviceName = new string('\0', 32),
                dmFormName = new string('\0', 32),
                dmSize = (short)Marshal.SizeOf(typeof(DEVMODE))
            };
            int w = 0, h = 0, x = 0, y = 0;
            if (EnumDisplaySettings(dd.DeviceName, -1, ref dm)) {
                w = dm.dmPelsWidth; h = dm.dmPelsHeight; x = dm.dmPositionX; y = dm.dmPositionY;
            }
            lines.Add(string.Format("[{0}] {1} ({2}) {3}x{4} @ ({5},{6}){7} id={8}",
                i, dd.DeviceString, dd.DeviceName, w, h, x, y,
                (dd.StateFlags & 0x4) != 0 ? " [主]" : "",
                (dd.StateFlags & 0x1) == 0 ? " [未连接]" : "",
                dd.DeviceID));
        }
        return lines.ToArray();
    }
}
'@ -ErrorAction SilentlyContinue
    return [DisplayEnum]::List()
}

Write-Section "当前会话的显示设备"
foreach ($sid in $SessionId) {
    Write-Host "会话 $sid :" -ForegroundColor DarkGray
    $lines = Get-DisplayDevices
    if ($lines.Count -eq 0) {
        Write-Host "  (枚举不到显示设备)" -ForegroundColor Yellow
    } else {
        foreach ($l in $lines) { Write-Host "  $l" }
    }
}

# 已存在的虚拟显示器？
$virtual = Get-DisplayDevices | Where-Object {
    $_ -match "IddCx|Indirect|Virtual|虚拟|spacedesk" -or $_ -match "SWD\\" -or $_ -match "ROOT\\"
}
if ($virtual) {
    Write-Section "已检测到虚拟显示器"
    $virtual | ForEach-Object { Write-Host "  $_" -ForegroundColor Green }
}

if (-not $Installer) {
    $candidates = @(
        (Join-Path $PSScriptRoot "virtual-display\spacedeskDRIVER.exe"),
        (Join-Path $PSScriptRoot "virtual-display\IddCxDriver.msi")
    ) | Where-Object { Test-Path $_ }

    if ($candidates.Count -gt 0) {
        $Installer = $candidates[0]
    } else {
        Write-Section "结论"
        Write-Host "当前没有虚拟显示器。" -ForegroundColor Yellow
        Write-Host ""
        Write-Host "要让程序「模拟成显示器」，需要一个 IddCx 间接显示驱动。两条路：" -ForegroundColor Yellow
        Write-Host "  1) 插一个真实的 USB-C/DP 显示器 —— USB-C 口就是 DP 输出，" -ForegroundColor DarkGray
        Write-Host "     插上之后 DISPLAY2 立刻有分辨率（最简单的方案）" -ForegroundColor DarkGray
        Write-Host "  2) 装虚拟显示器驱动（软件模拟一块屏）：" -ForegroundColor DarkGray
        Write-Host "     - 用 -Installer 指向安装包，或放到 tools\virtual-display\ 目录下" -ForegroundColor DarkGray
        Write-Host "     - 免费且已签名的：spacedesk 的驱动包（spacedeskDRIVER.exe）" -ForegroundColor DarkGray
        Write-Host "     - 装好后本脚本会重新枚举，出现新的 \\.\DISPLAYn 就是它" -ForegroundColor DarkGray
        Write-Host ""
        Write-Host "装好之后，把 screenlink.json 改成：" -ForegroundColor Cyan
        Write-Host '  "Source": "display",  "DisplayName": "<那块屏的名字>"' -ForegroundColor White
        exit 0
    }
}

Write-Section "安装虚拟显示器: $Installer"
$proc = Start-Process -FilePath $Installer -ArgumentList "/i", "/silent", "/norestart" -PassThru -Wait
Write-Host "安装程序退出码: $($proc.ExitCode)"

Write-Section "安装后的显示设备"
Start-Sleep -Seconds 3
Get-DisplayDevices | ForEach-Object { Write-Host "  $_" }

Write-Section "结论"
Write-Host "如果上面多出了一块之前没有的屏幕（分辨率非 0），就是虚拟显示器。" -ForegroundColor Green
Write-Host "把它的名字填到 screenlink.json 的 DisplayName，然后重启服务即可。" -ForegroundColor Green
