#ifndef PublishDir
  #define PublishDir "..\publish\app"
#endif

[Setup]
AppId={{9A8E3E67-4D2A-4D7E-A911-3F9B0E1D5B20}
AppName=Random Photo Screensaver
AppVersion=5.0.0
AppPublisher=benhayashi (Fork of abScreensavers.com)
DefaultDirName={autopf}\Random Photo Screensaver
DefaultGroupName=Random Photo Screensaver
OutputDir=out
OutputBaseFilename=RandomPhotoScreensaver-5.0.0-Setup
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

[Run]
Filename: "{app}\RPS5.exe"; Parameters: "/c"; Description: "Open Random Photo Screensaver Settings"; Flags: nowait postinstall skipifsilent
