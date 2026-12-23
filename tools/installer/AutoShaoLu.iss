#ifndef AppVersion
  #define AppVersion "0.0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\ShaoLu\bin\installer-stage"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\ShaoLu\bin\publish"
#endif

[Setup]
AppId={{6A8E43A8-2F1C-4A53-AB0B-1E0FD9F8A5C1}
AppName=AutoShaoLu
AppVersion={#AppVersion}
AppPublisher=ORT
DefaultDirName={localappdata}\Programs\AutoShaoLu
DefaultGroupName=AutoShaoLu
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=AutoShaoLu_Setup_{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
UninstallDisplayIcon={app}\ShaoLu.exe
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\AutoShaoLu"; Filename: "{app}\ShaoLu.exe"
Name: "{autodesktop}\AutoShaoLu"; Filename: "{app}\ShaoLu.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ShaoLu.exe"; Description: "运行 AutoShaoLu"; Flags: nowait postinstall skipifsilent
