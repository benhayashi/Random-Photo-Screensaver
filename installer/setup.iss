#ifndef PublishDir
  #define PublishDir "..\publish\app"
#endif
#ifndef AppVersion
  #define AppVersion "5.0.0"
#endif

[Setup]
AppId={{9A8E3E67-4D2A-4D7E-A911-3F9B0E1D5B20}
AppName=Random Photo Screensaver
AppVersion={#AppVersion}
AppPublisher=benhayashi (Fork of abScreensavers.com)
DefaultDirName={autopf}\Random Photo Screensaver
DefaultGroupName=Random Photo Screensaver
OutputDir=out
OutputBaseFilename=RandomPhotoScreensaver-{#AppVersion}-Setup
AppMutex=Local\RPS_Screensaver_SingleInstance
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
WizardStyle=modern

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "Random Photo Screensaver.scr"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PublishDir}\Random Photo Screensaver.scr"; DestDir: "{sys}"; Flags: ignoreversion

[Registry]
Root: HKLM; Subkey: "Software\RandomPhotoScreensaver"; ValueType: string; ValueName: "installFolder"; ValueData: "{app}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\abScreensavers.com\Random Photo Screensaver"; ValueType: string; ValueName: "installFolder"; ValueData: "{app}"

[Icons]
Name: "{group}\Configure Random Photo Screensaver"; Filename: "{app}\RPS5.exe"; Parameters: "/c"; WorkingDir: "{app}"
Name: "{group}\Run Random Photo Screensaver"; Filename: "{app}\RPS5.exe"; Parameters: "/s"; WorkingDir: "{app}"
Name: "{group}\Windows Screen Saver Settings"; Filename: "rundll32.exe"; Parameters: "shell32.dll,Control_RunDLL desk.cpl,,1"
Name: "{group}\Uninstall Random Photo Screensaver"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\RPS5.exe"; Parameters: "/c"; Description: "Configure Random Photo Screensaver"; Flags: nowait postinstall skipifsilent
