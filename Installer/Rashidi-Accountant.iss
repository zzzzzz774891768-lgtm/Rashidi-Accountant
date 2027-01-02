#define AppName "محاسب الراشدي"
#define AppVersion "1.3.82"
#define AppPublisher "Rashidi Accountant"
#define AppExeName "Rashidi.Accountant.Windows.exe"

[Setup]
AppId={{F22C9F79-9D72-4F5C-BCC6-6F25C60A11C7}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\Programs\Rashidi Accountant
DefaultGroupName={#AppName}
DisableDirPage=no
UsePreviousAppDir=yes
DisableProgramGroupPage=yes
OutputDir=..\artifacts
OutputBaseFilename=Rashidi-Accountant-Setup-x86
SetupIconFile=..\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExeName}
ArchitecturesAllowed=x86 x64
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
MinVersion=6.1sp1
ChangesAssociations=yes
CloseApplications=yes
RestartApplications=yes
AppMutex=Local\Rashidi.Accountant.Windows.SingleInstance
UninstallDisplayName={#AppName}

[Languages]
Name: "arabic"; MessagesFile: "compiler:Languages\Arabic.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "إنشاء اختصار على سطح المكتب"; GroupDescription: "اختصارات إضافية:"; Flags: unchecked

[Files]
Source: "..\bin\Release\x86\*"; DestDir: "{app}"; Excludes: "Tools\*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\bin\Release\x86\Tools\*"; DestDir: "{app}\Tools"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\app.ico"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\app.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "تشغيل محاسب الراشدي"; Flags: postinstall nowait skipifsilent

[Code]
function IsDotNet48Installed(): Boolean;
var
  Release: Cardinal;
begin
  Result := False;
  if RegQueryDWordValue(HKLM32, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', Release) then
    Result := Release >= 528040;
  if (not Result) and IsWin64 then
    if RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', Release) then
      Result := Release >= 528040;
end;

function InitializeSetup(): Boolean;
begin
  Result := IsDotNet48Installed();
  if not Result then
    MsgBox('تعذر العثور على .NET Framework 4.8. هذا المتطلب إلزامي للتشغيل. على Windows 7 يجب تثبيت Service Pack 1 ثم تثبيت .NET Framework 4.8 وإعادة تشغيل الجهاز. Windows 8.0 غير مدعوم؛ استخدم Windows 8.1 أو أحدث. رابط Microsoft: https://dotnet.microsoft.com/download/dotnet-framework/net48', mbError, MB_OK);
end;
