#ifndef StageDir
  #error StageDir is required
#endif
#ifndef ReleaseTag
  #error ReleaseTag is required
#endif
#ifndef LauncherVersion
  #error LauncherVersion is required
#endif
#ifndef InstallMarker
  #error InstallMarker is required
#endif

[Setup]
AppId={{0E4BC2D8-6D30-4388-8D33-EB372B06E058}
AppName=PDF2zh Launcher
AppVersion={#LauncherVersion}
AppPublisher=Louaq
AppPublisherURL=https://github.com/Louaq/pdf2zh-launcher
AppUpdatesURL=https://github.com/Louaq/pdf2zh-launcher/releases/latest
DefaultDirName={localappdata}\Programs\Pdf2zh Launcher
DefaultGroupName=PDF2zh Launcher
SetupIconFile={#StageDir}\Assets\Launcher.ico
UninstallDisplayIcon={app}\Pdf2zh.Launcher.exe
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
OutputBaseFilename=Pdf2zh-Launcher-{#ReleaseTag}-win-x64-setup
Compression=lzma2/fast
SolidCompression=yes

[Files]
Source: "{#StageDir}\*"; DestDir: "{app}"; Excludes: "\server,\server\*"; Flags: ignoreversion recursesubdirs createallsubdirs
; Upstream Server maintains its own version and stores user data here.
Source: "{#StageDir}\server\*"; DestDir: "{app}\server"; Flags: onlyifdoesntexist uninsneveruninstall recursesubdirs createallsubdirs
Source: "{#InstallMarker}"; DestDir: "{app}"; DestName: "launcher-installed-version.txt"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\PDF2zh Launcher"; Filename: "{app}\Pdf2zh.Launcher.exe"; IconFilename: "{app}\Pdf2zh.Launcher.exe"
Name: "{autodesktop}\PDF2zh Launcher"; Filename: "{app}\Pdf2zh.Launcher.exe"; IconFilename: "{app}\Pdf2zh.Launcher.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\Pdf2zh.Launcher.exe"; Description: "Launch PDF2zh Launcher"; Flags: postinstall nowait skipifsilent
