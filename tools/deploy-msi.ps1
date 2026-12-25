# deploy-msi.ps1 —— 把 artifacts 里的 MSI 装到本机（整机安装）
#
# 用法（**管理员** PowerShell 里跑，或者双击让它自己提权）：
#   powershell -ExecutionPolicy Bypass -File tools\deploy-msi.ps1
#   powershell -ExecutionPolicy Bypass -File tools\deploy-msi.ps1 -Msi "路径\ScreenLink-1.0.0-win-x64-zh-CN.msi"
#
# 做的事：
#   1. 停服务（普通用户也能停 —— 服务启动时已经把启停权限给了当前登录用户）
#   2. 跑 MSI（同版本 = 维护/修复；文件全部重写）
#   3. 清掉配置里的 AgentPath（装完应该用安装目录里的那份）
#   4. 起服务 + 自检
param(
    [string]$Msi = '',
    [switch]$NoElevate
)

$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$repo = Split-Path -Parent $PSScriptRoot
if (-not $Msi) {
    $cand = Get-ChildItem (Join-Path $repo 'artifacts') -Filter '*.msi' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $cand) { Write-Host 'artifacts 里没有 .msi，先跑 installer\build-msi.ps1'; exit 1 }
    $Msi = $cand.FullName
}
Write-Host "安装包: $Msi"

# ---- 需要管理员：MSI 要往 Program Files 里写文件、并注册服务 ----
$id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$isAdmin = (New-Object System.Security.Principal.WindowsPrincipal($id)).IsInRole(
    [System.Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    if ($NoElevate) { Write-Host '需要管理员权限'; exit 1 }
    Write-Host '需要管理员权限 —— 弹 UAC，请在弹窗里点「是」'
    $self = $MyInvocation.MyCommand.Path
    Start-Process -FilePath 'powershell.exe' `
        -ArgumentList '-ExecutionPolicy', 'Bypass', '-File', "`"$self`"", '-Msi', "`"$Msi`"", '-NoElevate' `
        -Verb RunAs -Wait
    exit $LASTEXITCODE
}

# ---- 1. 停服务 ----
Write-Host '[1/4] 停服务...'
(& sc.exe stop ScreenLink 2>&1) | Select-Object -First 2 | ForEach-Object { Write-Host "  $_" }

# ⚠️⚠️ 必须等**服务彻底消失**（不只是 Stopped），否则后面会踩 Error 1920：
#
#    ① `sc stop` 之后服务进程可能还在收尾（它有些常驻线程退不干净）；
#    ② 卸载旧包时 MSI 会 `sc delete` 这个服务 —— 只要**进程还在**，
#       SCM 里它就处于"**已标记为删除**"状态；
#    ③ 紧接着装新包 → MSI 的 ServiceInstall 要建**同名**服务 →
#       服务名还被占着 → **Error 1920** → 整个安装回滚（装完等于没装）。
#
#    （2026-12-25 实测踩过：MSI 那边等了 79 秒还是 1920。）
function Wait-ServiceGone([int]$TimeoutSec = 90) {
    # ⚠️ **不能只看 `sc query`**：SCM 里"已标记为删除"的服务，
    #    `sc query` 返回 1060（看着像"没装"），但**注册表键还在**、
    #    服务名还占着 → 装同名服务会报 Error 1920。
    #    可靠的判据是注册表键（要等进程退出、最后一个句柄关闭，SCM 才删它）。
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
        if (-not (Test-Path 'HKLM:\SYSTEM\CurrentControlSet\Services\ScreenLink')) { return $true }
        $q = (& sc.exe query ScreenLink 2>&1) | Out-String
        if ($LASTEXITCODE -ne 0 -or $q -match '1060') {
            # sc 说没了，但注册表键还在 → 还是"标记删除中"，不能算完
            if (-not (Test-Path 'HKLM:\SYSTEM\CurrentControlSet\Services\ScreenLink')) { return $true }
        }
        Start-Sleep -Seconds 2
    }
    return $false
}

if (-not (Wait-ServiceGone 15)) {
    # 服务进程赖着不走（它有些常驻线程退不干净，SCM 要等很久才强杀）。
    # 我们马上要卸载它 —— 直接杀，别等。
    Write-Host '  服务进程还没退干净，杀掉（否则卸载时它会变成"已标记删除"、名字还占着）'
    Get-Process -Name 'ScreenLink.Service' -ErrorAction SilentlyContinue |
        ForEach-Object { try { $_.Kill() } catch { } }
    Get-Process -Name 'ScreenLink.Agent' -ErrorAction SilentlyContinue |
        ForEach-Object { try { $_.Kill() } catch { } }
    if (-not (Wait-ServiceGone 30)) {
        Write-Host '  ⚠️ 服务注册项还在，继续装可能会报 1920'
    } else {
        Write-Host '  服务已彻底消失'
    }
} else {
    Write-Host '  服务已停止'
}

# ---- 2. 装 ----
Write-Host '[2/4] 安装（同版本 = 维护/修复，文件全部重写）...'
$log = Join-Path $env:TEMP 'screenlink-msi-install.log'

function Get-InstalledScreenLink {
    $codes = New-Object System.Collections.Generic.List[string]
    foreach ($root in @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
                        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall')) {
        Get-ChildItem $root -ErrorAction SilentlyContinue | ForEach-Object {
            $pp = Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue
            if ($pp.DisplayName -like 'ScreenLink*' -and $pp.PSChildName -like '{*') {
                $codes.Add($pp.PSChildName)
            }
        }
    }
    return $codes
}

function Invoke-Msi([string[]]$msiArgs) {
    # ⚠️ 参数别叫 $args —— 那是 PowerShell 的自动变量（脚本实参），会冲突
    $p = Start-Process msiexec.exe -ArgumentList $msiArgs -Wait -PassThru
    return $p.ExitCode
}

$code = Invoke-Msi @('/i', "`"$Msi`"", 'ALLUSERS=1', '/qn', '/l*v', "`"$log`"")

# ⚠️ **1638 = "已安装了此产品的其它版本"**。
#
#    原因：WiX v6 每次构建都生成**随机**的 PackageCode（钉不住 ——
#    `Package/@PackageCode` 属性不存在、`@Id` 只收标识符、预处理变量被忽略），
#    而 Windows Installer 是按 PackageCode 认包的。
#    → 重新构建过的同版本包，直接装会被拒。
#
#    处理：先卸载旧的产品，再装新的。
if ($code -eq 1638) {
    Write-Host '  1638（这个包和已安装的不是同一个包 —— PackageCode 变了）→ 先卸载再装'
    foreach ($c in (Get-InstalledScreenLink)) {
        Write-Host "  卸载 $c ..."
        $uc = Invoke-Msi @('/x', $c, '/qn')
        Write-Host "    msiexec /x 退出码 = $uc"
    }
    # ⚠️ 卸载完**必须等服务彻底消失**：
    #    卸载时 MSI 会 `sc delete` 服务，但只要服务进程还在，
    #    SCM 里它就还是"已标记为删除" → 紧接着装新包会报 Error 1920。
    Write-Host '  等服务彻底消失...'
    if (-not (Wait-ServiceGone 60)) {
        Write-Host '  ⚠️ 服务还没消失（杀掉进程再等）'
        Get-Process -Name 'ScreenLink.Service' -ErrorAction SilentlyContinue |
            ForEach-Object { try { $_.Kill() } catch { } }
        [void](Wait-ServiceGone 30)
    } else {
        Write-Host '  服务已彻底消失'
    }
    $code = Invoke-Msi @('/i', "`"$Msi`"", 'ALLUSERS=1', '/qn', '/l*v', "`"$log`"")
}

Write-Host "  msiexec 退出码 = $code"
if ($code -ne 0) {
    Write-Host '  安装失败，日志尾部：'
    Get-Content $log -Tail 30 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "    $_" }
    exit $code
}

# ---- 3. 清掉临时指过去的 AgentPath（装完应该用安装目录里的那份）----
Write-Host '[3/4] 清掉配置里的 AgentPath 覆盖...'
$cfg = Join-Path $env:ProgramData 'ScreenLink\screenlink.json'
if (Test-Path $cfg) {
    try {
        $c = [System.IO.File]::ReadAllText($cfg) | ConvertFrom-Json
        if ($c.PSObject.Properties.Name -contains 'AgentPath' -and $c.AgentPath) {
            Write-Host "  原来指向: $($c.AgentPath)"
            $c.AgentPath = ''
            [System.IO.File]::WriteAllText($cfg, ($c | ConvertTo-Json -Depth 6),
                (New-Object System.Text.UTF8Encoding($false)))
            Write-Host '  已清空（下次启动用安装目录里的 Agent）'
        } else { Write-Host '  没有 AgentPath 覆盖，不用动' }
    } catch { Write-Host "  读配置失败: $($_.Exception.Message)" }
}

# ---- 4. 起服务 + 自检 ----
Write-Host '[4/4] 启动服务并自检...'
(& sc.exe start ScreenLink 2>&1) | Select-Object -First 2 | ForEach-Object { Write-Host "  $_" }
Start-Sleep -Seconds 15
Write-Host "  服务状态 = $((Get-Service ScreenLink).Status)"
Write-Host "  adb 就位 = $(Test-Path (Join-Path $env:ProgramFiles 'ScreenLink\tools\platform-tools\adb.exe'))"
$hf = Join-Path $env:ProgramData 'ScreenLink\agent-health.txt'
if (Test-Path $hf) {
    try {
        $h = [System.IO.File]::ReadAllText($hf) | ConvertFrom-Json
        Write-Host "  链路: Transport=$($h.Transport) Link=$($h.LinkConnected) Fps=$($h.Fps) 拓扑=$($h.DisplayTopology)"
    } catch { }
}
$ag = @(Get-Process ScreenLink.Agent -ErrorAction SilentlyContinue)
Write-Host "  Agent 进程数 = $($ag.Count)"

Write-Host ''
Write-Host '完成。'
