# MSI 与 ZIP 共用的发布负载规则。此文件必须以 UTF-8 BOM 保存，兼容 Windows PowerShell 5.1。

# 禁止目录：名称按任意层级匹配。
# ⚠️ 这几个名字是 ScreenLink 的**运行数据**目录，装进 MSI 等于把用户数据
#    塞进新装的机器（甚至可能把别人的配置带过去）。
$forbiddenDirectories = @(
    'logs',
    'logs-archive',
    'recv',
    'received'
)
$forbiddenDirectoryPatterns = @('*.WebView2*')

# 禁止文件：运行数据、日志、配置、凭据材料与私钥。
#
# ⚠️ **不能**一刀切禁 *.json —— .NET 的 deps.json / runtimeconfig.json 是
#    程序**运行必需**的（少了它程序起不来）。要禁的是运行数据那几个具体文件名。
$forbiddenFilePatterns = @(
    '*.log',
    '*.db',
    '*.db-wal',
    '*.db-shm',
    '*.sqlite',
    '*.sqlite3',
    '*.csv',
    '*.pfx',
    '*.p12',
    '*.key',
    '*.pem',
    'adbkey*',
    'known_hosts*'
)

# 运行数据的确切文件名（配置 / 配对记录 / 日志索引）。
$forbiddenFileNames = @(
    'screenlink.json',
    'ui.json',
    'paired-tablets.json'
)

# 例外：这些是**程序内容**，不是运行数据。
$allowedFiles = @(
    'screenlink.ico'
)

# 缺少任何一项都会导致目标机器不可用。
$requiredItems = @(
    'ScreenLink.exe',
    'ScreenLink.Agent.exe',
    'ScreenLink.Service.exe',
    'ScreenLink.Windows.Core.dll'
)
$requiredFilePatterns = @(
    'ScreenLink.Windows.Core.dll',
    # adb 三个文件缺一不可（缺 AdbWinUsbApi.dll 时 adb 起得来但认不到设备）
    'adb.exe',
    'AdbWinApi.dll',
    'AdbWinUsbApi.dll'
)

# adb 这几项是**相对负载根目录**的固定路径（要精确校验，不能只靠通配符）。
$requiredRelativeFiles = @(
    'tools\platform-tools\adb.exe',
    'tools\platform-tools\AdbWinApi.dll',
    'tools\platform-tools\AdbWinUsbApi.dll'
)

function Test-ForbiddenReleaseDirectory([string]$name) {
    if ($forbiddenDirectories -contains $name) {
        return $true
    }
    foreach ($pattern in $forbiddenDirectoryPatterns) {
        if ($name -like $pattern) {
            return $true
        }
    }
    return $false
}

function Test-ForbiddenReleaseFile([string]$name) {
    if ($forbiddenFileNames -contains $name) {
        return $true
    }
    foreach ($pattern in $forbiddenFilePatterns) {
        if ($name -like $pattern) {
            return $true
        }
    }
    return $false
}

function Get-ReleasePayloadProblems([string]$rootPath) {
    $problems = New-Object System.Collections.Generic.List[string]
    $root = (Resolve-Path $rootPath).Path.TrimEnd('\')

    foreach ($dir in Get-ChildItem $root -Directory -Recurse -Force) {
        $relative = $dir.FullName.Substring($root.Length + 1)
        if (Test-ForbiddenReleaseDirectory $dir.Name) {
            $problems.Add("目录 $relative")
        }
    }

    foreach ($file in Get-ChildItem $root -File -Recurse -Force) {
        $relative = $file.FullName.Substring($root.Length + 1)
        if ($allowedFiles -contains $relative) {
            continue
        }
        if (Test-ForbiddenReleaseFile $file.Name) {
            $problems.Add("文件 $relative")
        }
    }
    return $problems
}

function Get-ReleasePayloadMissingItems([string]$rootPath) {
    $missing = New-Object System.Collections.Generic.List[string]
    foreach ($item in $requiredItems) {
        if (-not (Test-Path (Join-Path $rootPath $item))) {
            $missing.Add($item)
        }
    }
    foreach ($pattern in $requiredFilePatterns) {
        if (-not (Get-ChildItem $rootPath -Filter $pattern -File -Recurse -ErrorAction SilentlyContinue)) {
            $missing.Add("*$pattern")
        }
    }
    # 精确路径的那几项（adb 的三个文件）
    foreach ($rel in $requiredRelativeFiles) {
        if (-not (Test-Path (Join-Path $rootPath $rel) -PathType Leaf)) {
            $missing.Add($rel)
        }
    }
    return $missing
}
