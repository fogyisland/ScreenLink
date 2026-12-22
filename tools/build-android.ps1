# 构建 Android 端（统一调用 D:\packageAPK 工具链）
# 用法: powershell -ExecutionPolicy Bypass -File tools\build-android.ps1 [debug|release]
param(
    [ValidateSet('debug', 'release')]
    [string]$Config = "debug",
    [switch]$Test,
    [switch]$Install,
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root = Split-Path $PScriptRoot -Parent
$androidDir = Join-Path $root 'android'
$packager = 'D:\packageAPK\package-apk.ps1'

if (-not (Test-Path $packager)) {
    throw "找不到统一安卓打包工具: $packager"
}

$argsMap = @{
    ProjectDir = $androidDir
    BuildType  = $Config
}
if ($Test)    { $argsMap['Test']    = $true }
if ($Install) { $argsMap['Install'] = $true }
if ($Offline) { $argsMap['Offline'] = $true }

& $packager @argsMap
exit $LASTEXITCODE
