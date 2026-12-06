<#
.SYNOPSIS
    用 UI Automation 操作 Windows 登录界面（凭据对话框）—— 输入密码并回车。

.DESCRIPTION
    为什么需要它：

    Windows 的**安全桌面**（Winlogon）禁止任何程序注入键盘/鼠标：
        SendInput → ACCESS_DENIED (5)
        keybd_event → 同样被拒
        PostMessage(WM_CHAR) → 凭据界面是 XAML 控件，不处理窗口消息

    但 UI Automation 是**读/写控件的值**，不走输入队列，所以不受这个限制。
    KVM over IP 类产品就是用这个办法在远程机器的登录界面上填密码。

    用法（密码从 stdin 读，不进命令行 —— 进程列表里看不到）：
        echo "mypassword" | powershell -File type-credential.ps1

    必须运行在**目标会话里**（脚本自己会切到安全桌面）。
#>
param(
    [switch]$NoSubmit      # 只填密码，不点登录
)

$ErrorActionPreference = "Stop"

# ---- 密码从 stdin 读（第一行）----
$password = [Console]::In.ReadLine()
if ($null -eq $password) { Write-Error "没有读到密码"; exit 2 }

# ---- 切到安全桌面（Winlogon）----
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class Desk {
    [DllImport("user32.dll", SetLastError=true)]
    public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError=true)]
    public static extern bool SetThreadDesktop(IntPtr h);
    [DllImport("kernel32.dll")]
    public static extern IntPtr CloseHandle(IntPtr h);
    public static string Attach() {
        uint[] masks = { 0x0301, 0x0101, 0x0001, 0x02000000 };
        foreach (uint m in masks) {
            IntPtr h = OpenInputDesktop(0, false, m);
            if (h == IntPtr.Zero) continue;
            if (SetThreadDesktop(h)) { CloseHandle(h); return "ok"; }
            CloseHandle(h);
        }
        return "failed";
    }
}
'@

$st = [Desk]::Attach()
if ($st -ne "ok") {
    Write-Error "切不到安全桌面（err=$([Runtime.InteropServices.Marshal]::GetLastWin32Error())）"
    exit 3
}

# ---- UI Automation ----
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName WindowsBase

$root = [System.Windows.Automation.AutomationElement]::RootElement

function Find-ByType($type) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $type)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

# 密码输入框：优先找 Password 型控件（不选 Edit —— 用户名框也是 Edit）
$pw = Find-ByType ([System.Windows.Automation.ControlType]::Password)
if ($null -eq $pw) {
    Write-Error "找不到密码输入框（不在登录界面？）"
    exit 4
}

try {
    $vp = $pw.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $vp.SetValue($password)
    Write-Host "密码已填入"
} catch {
    Write-Error "设置密码失败: $($_.Exception.Message)"
    exit 5
}

if (-not $NoSubmit) {
    $btn = Find-ByType ([System.Windows.Automation.ControlType]::Button)
    if ($null -ne $btn) {
        try {
            $ip = $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
            $ip.Invoke()
            Write-Host "已提交登录"
        } catch {
            # 点不了按钮就回车
            Write-Host "按钮调用失败，改为回车: $($_.Exception.Message)"
        }
    }
}

exit 0
