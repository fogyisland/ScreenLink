; ScreenLink 安装器（Inno Setup 6）
;
; 目标：把"开发机脚本安装"变成**真正的产品安装包**——
;   * 装到 Program Files（不是解压到某个目录）
;   * 注册/启动 Windows 服务，带失败自动重启
;   * 开始菜单 + 桌面快捷方式
;   * 卸载时干净地删服务、删文件（**保留**用户的配置和日志）
;   * 虚拟 HID 驱动做成**可选组件**（默认不选）——
;     没装驱动时程序自动降级成 SendInput，并在界面上说明
;
; 编译：installer\build-installer.ps1（会先 publish 产物，再调 ISCC）

#define AppName        "ScreenLink"
; 版本号由 build-installer.ps1 从 ScreenLink.Windows.csproj 的 <Version> 读出来，
; 通过 /DAppVersion=... 传进来（和 MSI 共用同一个来源，别在这里手改）。
#ifndef AppVersion
  #define AppVersion   "0.0.0"
#endif
#define AppPublisher   "ScreenLink"
#define AppExe         "ScreenLink.exe"
#define ServiceExe     "ScreenLink.Service.exe"
#define ServiceName    "ScreenLink"

[Setup]
AppId={{8C1B7A9E-6D42-4F3B-9E77-2A5C8D6F1B04}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=output
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
SetupIconFile=staging\screenlink.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; 只允许 64 位 Windows（x64 / ARM64 都算 x64compatible）
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
CloseApplications=yes
; 不用 AppMutex：静默安装时它会弹确认框并默认取消（EAbort）
; 关掉正在运行的进程由 ssInstall 钩子里的 taskkill 负责
RestartApplications=no
VersionInfoVersion={#AppVersion}

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "vdddriver"; Description: "安装虚拟显示器驱动（将平板作为独立扩展副屏，推荐）"; \
    GroupDescription: "可选组件"
Name: "hiddriver"; Description: "安装虚拟 HID 驱动（可在 Windows 登录界面打字；不装则用 SendInput）"; \
    GroupDescription: "可选组件"; Flags: unchecked

[Files]
; 发布产物（build-installer.ps1 负责准备 staging\，若存在 staging\vhf\ 也会一并打包到 {app}\vhf\，
; 以便用户在界面上随时点击「安装驱动」，不再依赖安装时勾选项或失效的运行期 {src}\staging 检查）
Source: "staging\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; 旧版（VHF 时代）的驱动包残留。
; 目录名 vhf 一直沿用，但里面的文件名从 ScreenLinkVhfUmdf.* 改成了
; ScreenLinkHidUmdf.* —— 升级安装只覆盖同名文件，**不会删旧名字的文件**，
; 于是 {app}\vhf 里会同时躺着两套。功能上不影响（代码只找
; screenlinkhidumdf.inf），但会白占空间，也让人误以为还在用旧驱动。
Type: files; Name: "{app}\vhf\ScreenLinkVhfUmdf.dll"
Type: files; Name: "{app}\vhf\ScreenLinkVhfUmdf.cat"
Type: files; Name: "{app}\vhf\screenlinkvhfumdf.inf"

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; \
    Flags: nowait postinstall skipifsilent

; 卸载时把没被 Inno 记在册的残留文件也清掉
[UninstallDelete]
; 整个程序目录清掉（含旧版本残留的文件）
Type: filesandordirs; Name: "{app}"

[Code]
var
  ServiceInstalled: Boolean;

(* 安装虚拟 HID 驱动。

  ⚠️ 必须**真的调用安装逻辑**，不能只复制文件：
     mshidumdf 路线的驱动要进 DriverStore 并生成 Root\ScreenLinkHid 设备节点，
     只把 .dll/.inf/.cat 拷到应用目录的 vhf 子目录什么也不会发生
     （旧版本就是这样，所以虚拟 HID 永远"装了但不生效"）。

  这里调的是**程序自己的安装入口**（ScreenLink.exe --install-hid-worker）：
     * 不用 devcon —— 它不是系统自带工具，要为它单独再分发 1 MB，
       而且 WDK 授权对再分发有限制；
     * 安装器本来就在管理员身份下跑，所以直接调 worker 分支，
       不会再弹一次 UAC（那一整套适配在 VirtualHidDriverInstaller 里）。
     详见 windows\ScreenLink.Windows.Core\Input\VirtualHidDriverInstaller.cs 的注释。

  worker 把结果写进临时文件（第一行 OK / FAIL），这里只读回来记进安装日志。 *)
procedure InstallHidDriver;
var
  Res: Integer;
  Exe: String;
  OutFile: String;
  ResultText: AnsiString;
begin
  Exe := ExpandConstant('{app}\ScreenLink.exe');
  if not FileExists(Exe) then
  begin
    Log('虚拟 HID：找不到 ScreenLink.exe，跳过安装');
    Exit;
  end;

  OutFile := ExpandConstant('{tmp}\screenlink-hid-install.txt');
  DeleteFile(OutFile);

  Res := 0;
  Exec(Exe, '--install-hid-worker --out "' + OutFile + '"',
       ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Res);

  if FileExists(OutFile) then
  begin
    ResultText := '';
    if not LoadStringFromFile(OutFile, ResultText) then
      ResultText := '(读取结果文件失败)';
    Log('虚拟 HID：安装结果 = ' + ResultText);
    DeleteFile(OutFile);
  end
  else
    Log('虚拟 HID：安装退出码 = ' + IntToStr(Res) + '（没有结果文件）');
end;

(* 卸载虚拟 HID 设备 + 驱动包。

  同样交给程序自己的入口（--install-hid-worker --remove）：
  它会先删设备节点、再循环删 DriverStore 里的每一份驱动包。
  pnputil 直接被这里调用的话，--remove-device 在某些机器上会
  报 "Cannot disable critical system device"，SetupAPI 路线不会。 *)
procedure RemoveHidDriver;
var
  Res: Integer;
  Exe: String;
  OutFile: String;
begin
  Exe := ExpandConstant('{app}\ScreenLink.exe');
  if not FileExists(Exe) then
  begin
    Log('虚拟 HID：找不到 ScreenLink.exe，跳过卸载');
    Exit;
  end;

  OutFile := ExpandConstant('{tmp}\screenlink-hid-remove.txt');
  DeleteFile(OutFile);

  Res := 0;
  Exec(Exe, '--install-hid-worker --remove --out "' + OutFile + '"',
       ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Res);
  Log('虚拟 HID：卸载退出码 = ' + IntToStr(Res));
  DeleteFile(OutFile);
end;

(* 自动安装内置的虚拟显示器驱动（IddCx / MttVDD，由 ScreenLink.exe --install-vdd-worker 执行）。
   安装器本身已具备管理员权限，因此不会再次弹出 UAC。 *)
procedure InstallVddDriver;
var
  Res: Integer;
  Exe: String;
  OutFile: String;
  ResultText: AnsiString;
begin
  Exe := ExpandConstant('{app}\ScreenLink.exe');
  if not FileExists(Exe) then Exit;

  OutFile := ExpandConstant('{tmp}\screenlink-vdd-install.txt');
  DeleteFile(OutFile);

  Res := 0;
  Exec(Exe, '--install-vdd-worker --out "' + OutFile + '"',
       ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Res);

  if FileExists(OutFile) then
  begin
    ResultText := '';
    if not LoadStringFromFile(OutFile, ResultText) then
      ResultText := '(读取结果文件失败)';
    Log('虚拟显示器驱动：安装结果 = ' + ResultText);
    DeleteFile(OutFile);
  end
  else
    Log('虚拟显示器驱动：安装退出码 = ' + IntToStr(Res));
end;

(* 卸载时清理虚拟显示器设备节点与驱动包。 *)
procedure RemoveVddDriver;
var
  Res: Integer;
  Exe: String;
  OutFile: String;
begin
  Exe := ExpandConstant('{app}\ScreenLink.exe');
  if not FileExists(Exe) then Exit;

  OutFile := ExpandConstant('{tmp}\screenlink-vdd-remove.txt');
  DeleteFile(OutFile);

  Res := 0;
  Exec(Exe, '--install-vdd-worker --remove --out "' + OutFile + '"',
       ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Res);
  Log('虚拟显示器驱动：卸载退出码 = ' + IntToStr(Res));
  DeleteFile(OutFile);
end;

{ 安装完：注册服务（自动启动 + 失败重启）并启动它 }
procedure CurStepChanged(CurStep: TSetupStep);
var
  Cmd: String;
  Res: Integer;
begin
  { ssInstall 发生在**复制文件之前**：正在运行的服务会锁住
    ScreenLink.Service.exe，直接覆盖会失败（安装器退出码 5）。所以先停服务，
    再把还活着的 Agent / 界面程序也结束掉（它们同样锁着自己的 exe）。 }
  if CurStep = ssInstall then
  begin
    Exec(ExpandConstant('{sys}\sc.exe'), 'stop {#ServiceName}', '', SW_HIDE,
         ewWaitUntilTerminated, Res);
    Sleep(2000);
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM ScreenLink.Agent.exe',
         '', SW_HIDE, ewWaitUntilTerminated, Res);
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM ScreenLink.exe',
         '', SW_HIDE, ewWaitUntilTerminated, Res);
    Sleep(1000);
  end;

  if CurStep = ssPostInstall then
  begin
    { 先把可能残留的旧服务删掉 }
    Exec(ExpandConstant('{sys}\sc.exe'), 'delete {#ServiceName}', '', SW_HIDE,
         ewWaitUntilTerminated, Res);

    Cmd := 'create {#ServiceName} binPath= "' + ExpandConstant('{app}\') + '{#ServiceExe}" start= auto DisplayName= "ScreenLink 副屏投屏服务"';
    Exec(ExpandConstant('{sys}\sc.exe'), Cmd, '', SW_HIDE, ewWaitUntilTerminated, Res);
    Exec(ExpandConstant('{sys}\sc.exe'),
         'description {#ServiceName} "把 Windows 画面投送到安卓平板；平板触摸可回传操作 Windows。"',
         '', SW_HIDE, ewWaitUntilTerminated, Res);
    Exec(ExpandConstant('{sys}\sc.exe'),
         'failure {#ServiceName} reset= 86400 actions= restart/5000/restart/10000/restart/30000',
         '', SW_HIDE, ewWaitUntilTerminated, Res);
    Exec(ExpandConstant('{sys}\sc.exe'), 'config {#ServiceName} start= auto', '',
         SW_HIDE, ewWaitUntilTerminated, Res);

    ServiceInstalled := True;
    Exec(ExpandConstant('{sys}\sc.exe'), 'start {#ServiceName}', '', SW_HIDE,
         ewWaitUntilTerminated, Res);

    { 用户勾了"安装虚拟显示器驱动"则在安装过程中全自动静默安装（默认勾选） }
    if WizardIsTaskSelected('vdddriver') then
      InstallVddDriver;

    { 用户勾了"安装虚拟 HID 驱动"才装（默认不勾） }
    if WizardIsTaskSelected('hiddriver') then
      InstallHidDriver;
  end;
end;

{ 卸载：先禁用服务（否则失败重启策略会把刚停掉的服务又拉起来），再停、
       结束 Agent / 界面程序（它们锁着 exe），最后删服务 }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Res: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    Exec(ExpandConstant('{sys}\sc.exe'), 'config {#ServiceName} start= disabled', '',
         SW_HIDE, ewWaitUntilTerminated, Res);
    Exec(ExpandConstant('{sys}\sc.exe'), 'stop {#ServiceName}', '', SW_HIDE,
         ewWaitUntilTerminated, Res);
    Sleep(2000);
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM ScreenLink.Agent.exe', '',
         SW_HIDE, ewWaitUntilTerminated, Res);
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM ScreenLink.exe', '',
         SW_HIDE, ewWaitUntilTerminated, Res);
    Sleep(1000);
    Exec(ExpandConstant('{sys}\sc.exe'), 'delete {#ServiceName}', '', SW_HIDE,
         ewWaitUntilTerminated, Res);

    (* 装了虚拟 HID 的话一并清掉（先删设备再删驱动包，顺序不能反）。

       ⚠️ 这一步必须在应用目录里的文件还在的时候做 ——
          usUninstall 阶段文件尚未删除（Inno 在 usUninstall 之后才清目录），
          所以 ScreenLink.exe 还能调。RemoveHidDriver 里已有 FileExists 兜底。 *)
    RemoveHidDriver;
    RemoveVddDriver;
  end;
end;

{ 卸载前确认：服务还在跑的话先停 }
function InitializeUninstall: Boolean;
begin
  Result := True;
end;
