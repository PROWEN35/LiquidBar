; Inno Setup script for LiquidBar. Build with build.ps1 (or ISCC.exe /DAppVersion=x.y.z LiquidBar.iss).
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
AppId={{6B2E8C4D-3F1A-4B7E-9D5C-2A8F1E6B4C93}
AppName=LiquidBar
AppVersion={#AppVersion}
AppPublisher=LiquidBar
AppPublisherURL=https://github.com/PROWEN35/LiquidBar
DefaultDirName={localappdata}\Programs\LiquidBar
DefaultGroupName=LiquidBar
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=LiquidBar-Setup-{#AppVersion}
SetupIconFile=..\src\LiquidBar\Assets\LiquidBar.ico
UninstallDisplayIcon={app}\LiquidBar.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
AppMutex=LiquidBar_SingleInstance
CloseApplications=yes

[Tasks]
Name: "startup"; Description: "Start LiquidBar when I sign in"; GroupDescription: "Options:"
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Options:"; Flags: unchecked

[Files]
Source: "..\dist\LiquidBar\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\LiquidBar"; Filename: "{app}\LiquidBar.exe"
Name: "{group}\Uninstall LiquidBar"; Filename: "{uninstallexe}"
Name: "{userdesktop}\LiquidBar"; Filename: "{app}\LiquidBar.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "LiquidBar"; ValueData: """{app}\LiquidBar.exe"""; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\LiquidBar.exe"; Description: "Launch LiquidBar"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Put the taskbar back to stock before files are removed.
Filename: "{app}\LiquidBar.exe"; Parameters: "--restore"; Flags: runhidden waituntilterminated; RunOnceId: "RestoreTaskbar"

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\LiquidBar\WebView2"
