#ifndef MyAppVersion
  #define MyAppVersion "2.0.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\publish"
#endif

[Setup]
AppId={{8E6F492D-35A4-4C9A-9D5E-7C6B5102E775}
AppName=MaxsunLight 铭瑄桌面灯控
AppVersion={#MyAppVersion}
AppVerName=MaxsunLight 铭瑄桌面灯控 v{#MyAppVersion}
AppPublisher=AimeeAngelia
AppPublisherURL=https://github.com/AimeeAngelia/MaxsunLight
AppSupportURL=https://github.com/AimeeAngelia/MaxsunLight/issues
AppUpdatesURL=https://github.com/AimeeAngelia/MaxsunLight/releases
DefaultDirName={localappdata}\Programs\MaxsunLight
DefaultGroupName=MaxsunLight 铭瑄桌面灯控
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
SetupIconFile=..\Resources\app.ico
UninstallDisplayIcon={app}\MaxsunLight.exe
UninstallDisplayName=MaxsunLight 铭瑄桌面灯控
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
OutputDir=..\artifacts
OutputBaseFilename=MaxsunLight-Setup-v{#MyAppVersion}-win-x64

[Languages]
Name: "default"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式 (&D)"; GroupDescription: "附加选项:"
Name: "autostart"; Description: "开机自动启动并静默驻留系统托盘 (&A)"; GroupDescription: "附加选项:"; Flags: checkedonce

[Files]
Source: "{#PublishDir}\MaxsunLight.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\MsIo64_ENE.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\MaxsunLight 铭瑄桌面灯控"; Filename: "{app}\MaxsunLight.exe"
Name: "{autodesktop}\MaxsunLight 铭瑄桌面灯控"; Filename: "{app}\MaxsunLight.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "MaxsunLight"; ValueData: """{app}\MaxsunLight.exe"" --minimized"; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\MaxsunLight.exe"; Description: "立即运行 MaxsunLight 铭瑄桌面灯控"; Flags: nowait postinstall skipifsilent

[Code]
procedure StopRunningMaxsunLight();
var
  ResultCode: Integer;
begin
  Exec('taskkill.exe', '/F /IM MaxsunLight.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningMaxsunLight();
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  StopRunningMaxsunLight();
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'MaxsunLight');
  end;
end;