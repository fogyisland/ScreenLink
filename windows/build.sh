#!/usr/bin/env bash
# 构建 Windows 端（.NET 8 WPF）
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
DOTNET="${DOTNET:-/c/Program Files/dotnet/dotnet.exe}"

cd "$ROOT/windows"

echo "==> 构建 ScreenLink.Windows.Core"
"$DOTNET" build ScreenLink.Windows.Core/ScreenLink.Windows.Core.csproj -c Release -v q --nologo

echo "==> 构建 ScreenLink.Windows (WPF)"
"$DOTNET" build ScreenLink.Windows/ScreenLink.Windows.csproj -c Release -v q --nologo

echo "==> 发布（自包含单文件，便于直接运行）"
"$DOTNET" publish ScreenLink.Windows/ScreenLink.Windows.csproj \
    -c Release -r win-x64 --self-contained false \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -o "$ROOT/windows/publish" -v q --nologo

# 生产里真正干活的是 Service（Session 0 常驻）和 Agent（交互式会话里的采集代理）。
# 以前这两个只有 tools/install-service.ps1 会发布，build.sh 不管 ——
# 两条发布路径容易产出不一致的产物（改了代码忘了跑 install-service.ps1
# 就会部署到一个旧版本的 Service/Agent）。
# 所以这里也发一份，参数和上面那个工程**完全一致**。
echo "==> 发布 ScreenLink.Service"
"$DOTNET" publish ScreenLink.Service/ScreenLink.Service.csproj \
    -c Release -r win-x64 --self-contained false \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -o "$ROOT/windows/publish" -v q --nologo

echo "==> 发布 ScreenLink.Agent"
"$DOTNET" publish ScreenLink.Agent/ScreenLink.Agent.csproj \
    -c Release -r win-x64 --self-contained false \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -o "$ROOT/windows/publish" -v q --nologo

# 把 adb.exe 随程序一起分发：Windows 端需要它建立 USB 隧道
ADB_SRC="$ROOT/tools/platform-tools"
if [ -d "$ADB_SRC" ]; then
    echo "==> 复制 adb 到发布目录"
    mkdir -p "$ROOT/windows/publish/tools/platform-tools"
    cp -r "$ADB_SRC/." "$ROOT/windows/publish/tools/platform-tools/"
fi

echo "==> 完成：$ROOT/windows/publish/ScreenLink.exe"
