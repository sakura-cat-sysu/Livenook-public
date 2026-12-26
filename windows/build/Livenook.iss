; Livenook Windows 11 x64 Per-User Installer (Inno Setup 6)
; Usage: ISCC.exe /DMyAppVersion=1.0.0 /DSourceDir="out\Livenook-win-x64" /DOutputDir="out" Livenook.iss

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#ifndef SourceDir
  #define SourceDir "out\Livenook-win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "out"
#endif

[Setup]
AppId={{8F6E1E59-2B4A-4C94-A123-7B7249F1C80E}
AppName=Livenook
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
AppVerName=Livenook {#MyAppVersion}
AppPublisher=Livenook Contributors
DefaultDirName={localappdata}\Programs\Livenook
DefaultGroupName=Livenook
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=Livenook-{#MyAppVersion}-win-x64-setup
SetupIconFile=..\App\Assets\Livenook.ico
UninstallDisplayIcon={app}\Livenook.exe
LicenseFile=..\..\LICENSE
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
ChangesEnvironment=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut for Livenook"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[InstallDelete]
; Remove only the launchers shipped by the original 1.0.0 installer on upgrade.
Type: files; Name: "{app}\python\vendor\bin\cffi-gen-src.exe"
Type: files; Name: "{app}\python\vendor\bin\idna.exe"
Type: files; Name: "{app}\python\vendor\bin\normalizer.exe"
Type: files; Name: "{app}\python\vendor\bin\pywin32_postinstall.exe"
Type: files; Name: "{app}\python\vendor\bin\pywin32_testall.exe"
Type: files; Name: "{app}\python\vendor\bin\streamlink.exe"
Type: files; Name: "{app}\python\vendor\bin\streamlinkw.exe"
Type: files; Name: "{app}\python\vendor\bin\wsdump.exe"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "\python\vendor\bin\*.exe"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Livenook"; Filename: "{app}\Livenook.exe"
Name: "{autodesktop}\Livenook"; Filename: "{app}\Livenook.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Livenook.exe"; Description: "Launch Livenook"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; User favorites, danmaku settings and encrypted credentials live in %LOCALAPPDATA%\Livenook
; and are preserved across upgrades and normal uninstalls. Only app-folder temp artifacts are removed.
Type: filesandordirs; Name: "{app}\python\app\__pycache__"
