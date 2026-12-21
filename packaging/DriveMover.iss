#ifndef AppVersion
  #error AppVersion is required
#endif
#ifndef Payload
  #error Payload is required
#endif
#ifndef ReleaseOutput
  #error ReleaseOutput is required
#endif
#ifndef Runtime
  #error Runtime is required
#endif

[Setup]
AppId={{4E3E3551-ED0D-43FF-9CA0-57610D173B54}
AppName=DriveMover
AppVersion={#AppVersion}
AppPublisher=DriveMover contributors
AppPublisherURL=https://github.com/NewWaveOwl/DriveMover
DefaultDirName={localappdata}\Programs\DriveMover
DefaultGroupName=DriveMover
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
OutputDir={#ReleaseOutput}
OutputBaseFilename=DriveMover-{#AppVersion}-{#Runtime}-setup
LicenseFile={#Payload}\licenses\DriveMover-LICENSE.txt
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no
UninstallDisplayIcon={app}\desktop\DriveMover.Desktop.exe
#if Runtime == "win-arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\DriveMover"; Filename: "{app}\desktop\DriveMover.Desktop.exe"; WorkingDir: "{app}\desktop"
Name: "{group}\Release notes"; Filename: "{app}\README.md"
