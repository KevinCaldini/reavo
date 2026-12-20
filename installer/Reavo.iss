; Instalador do Reavo (Inno Setup 6)
; Compilar: ISCC.exe installer\Reavo.iss  (espera release\Reavo-<versão>\Reavo.exe)

#define AppName "Reavo"
#define AppVersion "0.1.0"
#define AppPublisher "Kevin Caldini"
#define AppUrl "https://github.com/KevinCaldini/reavo"
#define SourceExe "..\release\Reavo-" + AppVersion + "\Reavo.exe"

[Setup]
AppId={{6F3C2A8E-5B1D-4C7A-9E2F-8A41D7B0C5E3}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#GetEnv("USERPROFILE")}\Downloads
OutputBaseFilename=Reavo-Setup-{#AppVersion}
SetupIconFile=..\Assets\reavo.ico
UninstallDisplayIcon={app}\Reavo.exe
UninstallDisplayName={#AppName}
WizardStyle=modern
WizardSizePercent=100
Compression=lzma2/ultra64
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription=Instalador do {#AppName}

[Languages]
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "Criar atalho na área de trabalho"; GroupDescription: "Atalhos:"

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\Reavo.exe"; Comment: "Recuperar arquivos apagados"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\Reavo.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Reavo.exe"; Description: "Abrir o Reavo agora"; Flags: shellexec nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\Temp\RecuperadorDisco_previa"
