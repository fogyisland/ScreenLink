# 构建 Android 端（Kotlin/Gradle）
# 用法: powershell -File tools\build-android.ps1
param(
    [string]$Config = "debug"
)

$ErrorActionPreference = 'Stop'

$root = Split-Path $PScriptRoot -Parent
$javaHome = 'C:\Program Files\Eclipse Adoptium\jdk-21.0.13.10002-hotspot'

if (Test-Path $javaHome) { $env:JAVA_HOME = $javaHome }
$env:PATH = "$env:JAVA_HOME\bin;$env:PATH"

Set-Location "$root\android"

Write-Host "==> gradlew assemble$($Config.Substring(0,1).ToUpper() + $Config.Substring(1))"
& ".\gradlew.bat" "assemble$($Config.Substring(0,1).ToUpper() + $Config.Substring(1))" --no-daemon

$apk = "$root\android\app\build\outputs\apk\$Config\app-$Config.apk"
if (Test-Path $apk) {
    Write-Host "==> 完成: $apk"
} else {
    Write-Host "==> 未找到 APK，请检查构建日志"
}
