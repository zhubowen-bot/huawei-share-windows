#define MyAppName "华为分享"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "Huawei Share interoperability project"
#define MyAppExeName "HuaweiShare.exe"
#define MyAppId "{{8F4C2B71-5D2A-4B7E-9C31-6F0A1D2E3B44}"
; NOTE: the experimental IExplorerCommand shell extension (src\LumiShare.ShellExt)
; crashed Explorer on this Windows build and was removed. Menu integration now
; uses only classic shell verbs (old menu) plus a "SendTo" shortcut, which shows
; in the always-visible 发送到 submenu of the Windows 11 compact menu.

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\HuaweiShare
DefaultGroupName=华为分享
DisableProgramGroupPage=yes
PrivilegesRequired=admin
OutputDir=..\dist
OutputBaseFilename=HuaweiShare-Setup-{#MyAppVersion}
SetupIconFile=..\src\LumiShare.App\Assets\HuaweiShare.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no
MinVersion=10.0.17763

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加图标："; Flags: unchecked
Name: "autostart"; Description: "开机自动启动（推荐，常驻发现）"; GroupDescription: "启动："
Name: "shellmenu"; Description: "添加资源管理器右键“发送到华为分享”"; GroupDescription: "系统集成："

[Files]
Source: "..\dist\publish\HuaweiShare.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\src\LumiShare.App\Assets\HuaweiShare.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\UserGuide.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\Protocol.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\华为分享"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\使用说明"; Filename: "{app}\UserGuide.md"
Name: "{group}\卸载华为分享"; Filename: "{uninstallexe}"
Name: "{autodesktop}\华为分享"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon
; 发送到 (SendTo) submenu entry: Explorer appends the selected files to the
; shortcut arguments, so "--send" here yields: HuaweiShare.exe --send <files...>
Name: "{userappdata}\Microsoft\Windows\SendTo\华为分享"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--send"; Tasks: shellmenu

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "HuaweiShare"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Tasks: autostart; Flags: uninsdeletevalue
; Classic static verbs serve the "Show more options" menu. The Windows 11
; compact menu entry is the SendTo shortcut in [Icons] above (发送到 submenu),
; which needs no in-proc code and cannot destabilize Explorer.
Root: HKLM; Subkey: "Software\Classes\*\shell\HuaweiShare"; ValueType: string; ValueName: ""; ValueData: "发送到华为分享"; Tasks: shellmenu; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\*\shell\HuaweiShare"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName}"; Tasks: shellmenu; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\*\shell\HuaweiShare\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --send ""%1"""; Tasks: shellmenu; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\shell\HuaweiShare"; ValueType: string; ValueName: ""; ValueData: "发送到华为分享"; Tasks: shellmenu; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\shell\HuaweiShare"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName}"; Tasks: shellmenu; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\shell\HuaweiShare\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --send ""%1"""; Tasks: shellmenu; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\HuaweiShare"; ValueType: string; ValueName: ""; ValueData: "发送当前文件夹到华为分享"; Tasks: shellmenu; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\HuaweiShare"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName}"; Tasks: shellmenu; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\HuaweiShare\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --send ""%V"""; Tasks: shellmenu; Flags: uninsdeletekey

[Run]
Filename: "taskkill"; Parameters: "/IM LumiShare.exe /F"; Flags: runhidden; StatusMsg: "正在关闭旧版 LumiShare…"
Filename: "reg"; Parameters: "delete ""HKCU\Software\Microsoft\Windows\CurrentVersion\Run"" /v LumiShare /f"; Flags: runhidden
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=LumiShare"; Flags: runhidden
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=HuaweiShare"; Flags: runhidden
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=HuaweiShare dir=in action=allow program=""{app}\{#MyAppExeName}"" enable=yes profile=any"; Flags: runhidden
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=HuaweiShare dir=out action=allow program=""{app}\{#MyAppExeName}"" enable=yes profile=any"; Flags: runhidden
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=HuaweiShare-TCP dir=in action=allow protocol=TCP localport=5684 profile=any"; Flags: runhidden
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=HuaweiShare-UDP dir=in action=allow protocol=UDP localport=5684 profile=any"; Flags: runhidden
Filename: "reg"; Parameters: "delete ""HKLM\Software\Classes\*\shell\HuaweiShare"" /v ExplorerCommandHandler /f"; Flags: runhidden; Tasks: shellmenu
Filename: "reg"; Parameters: "delete ""HKLM\Software\Classes\Directory\shell\HuaweiShare"" /v ExplorerCommandHandler /f"; Flags: runhidden; Tasks: shellmenu
Filename: "reg"; Parameters: "delete ""HKLM\Software\Classes\Directory\Background\shell\HuaweiShare"" /v ExplorerCommandHandler /f"; Flags: runhidden; Tasks: shellmenu
Filename: "reg"; Parameters: "delete ""HKLM\Software\Classes\CLSID\{{90C57128-9555-476A-8421-EFE164D0CBDF}"" /f"; Flags: runhidden; Tasks: shellmenu
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动华为分享"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=HuaweiShare"; Flags: runhidden; RunOnceId: "DelFw1"
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=HuaweiShare-TCP"; Flags: runhidden; RunOnceId: "DelFw2"
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=HuaweiShare-UDP"; Flags: runhidden; RunOnceId: "DelFw3"
Filename: "taskkill"; Parameters: "/IM {#MyAppExeName} /F"; Flags: runhidden; RunOnceId: "KillApp"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\logs"
