# ScreenLink 安装包

两种安装包，产物不同、用法不同：

| | `build-installer.ps1`（Inno Setup） | `build-msi.ps1`（WiX v6） |
|---|---|---|
| 产物 | `installer\output\ScreenLink-Setup-1.0.0.exe` | `artifacts\ScreenLink-1.0.0-win-x64.msi`（+ `-zh-CN`） |
| 格式 | EXE（Inno 自解压） | Windows Installer 包 |
| 安装范围 | 整台计算机（管理员） | **当前用户** 或 **整台计算机**（可选） |
| 语言 | 中文 / English（安装向导内切换） | 中文包 / 英文包（各出一个） |
| 品牌 UI | Inno 原生向导 | 与 InnerConnect 同款品牌向导（深蓝侧栏 + 卡片） |

## MSI 安装器

```powershell
# 全量构建（publish → 剔除运行数据 → WiX 编译 → msiexec /a 校验 → sha256）
powershell -ExecutionPolicy Bypass -File installer\build-msi.ps1

# 复用已发布的产物，只重编包
powershell -ExecutionPolicy Bypass -File installer\build-msi.ps1 -SkipPublish
```

产物：

```
artifacts\ScreenLink-1.0.0-win-x64.msi          英文版
artifacts\ScreenLink-1.0.0-win-x64-zh-CN.msi    中文版
artifacts\*.msi.sha256                           校验文件
```

### 依赖

- **WiX 6**：`dotnet tool install --global wix --version 6.0.2`
- **.NET 8 SDK**
- **Python + Pillow**（只用来生成品牌位图；产物已在 `installer\assets` 里，缺了才会调）
- **adb**（USB 模式必需，四个文件：`adb.exe` / `AdbWinApi.dll` / `AdbWinUsbApi.dll` / `NOTICE.txt`）
  放到仓库 `tools\platform-tools\`（该目录被 `.gitignore` 忽略，clone 下来要自己放），
  或设环境变量 `SCREENLINK_PLATFORM_TOOLS`，或构建时传 `-PlatformToolsDir`。
  缺了构建会**直接失败**（必需文件检查）。
- **signtool**（可选，只在 `-Sign` 时需要）

### 安装向导的四个页面

1. **欢迎** —— 品牌页，说明这个产品做什么
2. **许可协议** —— 双语 RTF（`installer\assets\License.*.rtf`）
3. **安装选项** —— 当前用户 / 整台计算机、桌面快捷方式，以及（整机安装时）两个可选驱动：
   虚拟显示器（默认勾）和虚拟 HID（默认不勾）
4. **确认配置** —— 摘要（范围 / 目录 / 数据目录 / 快捷方式）

已经装过同版本 → 直接进**维护页**（修复 / 卸载）；装了旧版本 → `MajorUpgrade` 升级。

### 两个容易踩的坑

1. **服务程序不能进通用 harvest**。
   MSI 的 `ServiceInstall` 必须和它的二进制在**同一个组件**里（否则算不出 ImagePath），
   而 `<Files Include="$(PayloadDir)\**" />` 在 WiX v6 上**不支持 Exclude**。
   → 构建脚本把 `ScreenLink.Service.exe` **移出**负载目录，源路径用 `$(ServiceExePath)` 单独传。

2. **装之前要顶掉旧版留下的同名服务**。
   旧版（Inno / 手工 `sc create`）装出来的服务 MSI 接管不了，`ServiceInstall` 会直接 1073。
   → 有个延迟自定义动作：`[INSTALLFOLDER]ScreenLink.exe --service-control remove`，
   排在 `InstallFiles` 之后、`InstallServices` 之前。

### 文案改哪里

**只改 `Strings.zh-CN.wxl` / `Strings.en-US.wxl`**。
构建时 `tools\apply_strings.py` 会把它们替换进 `.wxs`；少一个 key 脚本直接失败，
不会出现"向导没标题"这种问题。

改完记得重编：

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-msi.ps1 -SkipPublish
```

### 代码签名（可选）

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-msi.ps1 -Sign -PfxPath cert.pfx -PfxPassword ***
powershell -ExecutionPolicy Bypass -File installer\build-msi.ps1 -Sign -CertThumbprint <SHA1>
```

不传 `-Sign` 就不签，并明确打印"（未签名）"。
