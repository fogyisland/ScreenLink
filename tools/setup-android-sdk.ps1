$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# 仓库根目录 = 本脚本所在目录的上一级（tools/ 的上一级）。
# ⚠️ 不要写死绝对路径：换一台机器 / 换个目录位置就跑不动了。
$repo  = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$root  = Join-Path $repo 'tools'
$sdk   = Join-Path $root 'android-sdk'

Write-Host "[1/6] extracting cmdline-tools..."
if (Test-Path "$sdk\cmdline-tools\latest") { Write-Host "  already extracted" }
else {
  New-Item -ItemType Directory -Force -Path "$sdk\cmdline-tools" | Out-Null
  Expand-Archive -Path "$root\cmdline-tools.zip" -DestinationPath "$sdk\cmdline-tools" -Force
  Move-Item "$sdk\cmdline-tools\cmdline-tools" "$sdk\cmdline-tools\latest" -Force
}

Write-Host "[2/6] extracting platform-tools (adb)..."
if (Test-Path "$root\platform-tools\adb.exe") { Write-Host "  already extracted" }
else {
  Expand-Archive -Path "$root\platform-tools.zip" -DestinationPath $root -Force
}

$env:JAVA_HOME = (Get-ChildItem 'C:\Program Files\Eclipse Adoptium' -Directory | Select-Object -First 1).FullName
$sdkm = "$sdk\cmdline-tools\latest\bin\sdkmanager.bat"
Write-Host "[3/6] JAVA_HOME=$env:JAVA_HOME"

Write-Host "[4/6] accepting licenses..."
$yes = (1..30 | ForEach-Object { 'y' }) -join "`n"
$yes | & $sdkm --sdk_root="$sdk" --licenses 2>&1 | Select-Object -Last 3

Write-Host "[5/6] installing packages..."
& $sdkm --sdk_root="$sdk" "platform-tools" "platforms;android-35" "platforms;android-34" "build-tools;35.0.0" 2>&1 | Select-Object -Last 6

Write-Host "[6/6] verifying..."
& "$root\platform-tools\adb.exe" version

# 写一份 local.properties，让 Gradle 找得到 SDK（路径按仓库相对位置算，别写死盘符）。
# 这份文件**不应该进版本库**（android/.gitignore 已经把它排除了）——
# 每台机器的 SDK 位置都不一样。
$lp = Join-Path $repo 'android\local.properties'
$esc = ($sdk -replace '\\', '\\')
Set-Content -Path $lp -Value "sdk.dir=$esc" -Encoding UTF8
Write-Host "wrote $lp"
Write-Host "DONE"
