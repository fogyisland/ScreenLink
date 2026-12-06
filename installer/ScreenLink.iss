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
#define AppVersion     "1.0.0"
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
Name: "hiddriver"; Description: "安装虚拟 HID 驱动（可在 Windows 登录界面打字；不装则用 SendInput）"; \
    GroupDescription: "可选组件"; Flags: unchecked

[Files]
; 发布产物（build-installer.ps1 负责准备 staging\）
Source: "staging\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; 可选的虚拟 HID 驱动包（没有就跳过）
Source: "staging\vhf\*"; DestDir: "{app}\vhf"; Flags: ignoreversion recursesubdirs createallsubdirs; \
    Tasks: hiddriver; Check: VhfFilesExist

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

function VhfFilesExist: Boolean;
begin
  Result := FileExists(ExpandConstant('{src}\staging\vhf\screenlinkvhfumdf.inf'));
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
  end;
end;

{ 卸载前确认：服务还在跑的话先停 }
function InitializeUninstall: Boolean;
begin
  Result := True;
end;
