; Inno Setup 6 Script — PC Control Desktop v2.0 (Windows 11 x64)
; Client–Server LAN Agent (TLS 1.3), Sticky UEFI Dual-Boot, WebSocket/SSH Bridge & SSH Fallback.
; Builds a clean per-user Windows 11 installer that preserves %LOCALAPPDATA%\PcControlDesktop\config.json across upgrades.

#ifndef AppVersion
  #define AppVersion "2.0.1"
#endif

#ifndef SourceDir
  #define SourceDir "..\publish-installer"
#endif

#ifndef OutputDir
  #define OutputDir "..\out"
#endif

#ifndef OutputBaseName
  #define OutputBaseName "PC-Control-Desktop-v2.0.1-win-x64-setup"
#endif

[Setup]
AppId={{8E9A71B2-5E1A-4D72-9F53-7A8C11D4E901}
AppName=PC Control Desktop
AppVersion={#AppVersion}
AppVerName=PC Control Desktop {#AppVersion}
AppPublisher=imesha10
AppPublisherURL=https://github.com/imesha10/pc-control-desktop
AppSupportURL=https://github.com/imesha10/pc-control-desktop/issues
DefaultDirName={autopf}\PC Control Desktop
DefaultGroupName=PC Control Desktop
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\PcControlDesktop\Assets\Icons\app.ico
UninstallDisplayIcon={app}\PcControlDesktop.exe
UninstallDisplayName=PC Control Desktop
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseName}
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Additional shortcuts:"
Name: "autostart"; Description: "Start minimized in the hidden icons tray when Windows starts"; GroupDescription: "Startup options:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\config.example.json"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\PC Control Desktop"; Filename: "{app}\PcControlDesktop.exe"; WorkingDir: "{app}"; Comment: "Windows 11 LAN Agent, Dual-Boot, Power, Services & Bridge Hub (with SSH Fallback)"
Name: "{autodesktop}\PC Control Desktop"; Filename: "{app}\PcControlDesktop.exe"; WorkingDir: "{app}"; Tasks: desktopicon; Comment: "Windows 11 LAN Agent, Dual-Boot, Power, Services & Bridge Hub (with SSH Fallback)"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "PcControlDesktop"; ValueData: """{app}\PcControlDesktop.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\PcControlDesktop.exe"; Description: "Launch PC Control Desktop"; Flags: nowait postinstall skipifsilent
