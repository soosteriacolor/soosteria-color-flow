#define MyAppName "SOOSTERIA Color Flow"
#define MyAppVersion "1.0"
#define MyAppPublisher "Николай Безгин · SOOSTERIA"
#define MyAppURL "https://www.soosteria.pro"
#define MyAppExeName "SoosteriaColorFlow.exe"

[Setup]
AppId={{8E4C7A91-3B2F-4D19-A6E5-91C0B4E72D10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={localappdata}\Programs\SOOSTERIA\ColorFlow
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=SOOSTERIA_Color_Flow_1.0_Setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern

; Авторское оформление мастера установки
SetupIconFile=..\src\app.ico
WizardImageFile=wizard_side.bmp
WizardSmallImageFile=wizard_small.bmp
InfoBeforeFile=about_install.txt
UninstallDisplayIcon={app}\{#MyAppExeName}
CloseApplications=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные параметры:"
Name: "autostart"; Description: "Запускать живые обои автоматически при входе в Windows"; GroupDescription: "Дополнительные параметры:"

[Files]
Source: "..\build\publish\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\publish\WebView2Loader.dll"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{userprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{userdesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SOOSTERIA_ColorFlow"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Запустить {#MyAppName} сейчас"; Flags: nowait postinstall

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/F /IM {#MyAppExeName}"; Flags: runhidden; RunOnceId: "KillColorFlow"

[Code]
function IsWebView2Installed(): Boolean;
var
  Version: String;
begin
  Result :=
    RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) or
    RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version);
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  if not IsWebView2Installed() then
  begin
    if MsgBox('Для работы живых обоев требуется системный компонент Microsoft Edge WebView2 Runtime (обычно он уже встроен в Windows 10/11).' + #13#10 +
              'Продолжить установку?', mbConfirmation, MB_YESNO) = IDNO then
    begin
      Result := False;
    end;
  end;
end;
