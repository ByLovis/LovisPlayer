; Compiled from the same new staging directory as the ZIP (tools/Build.ps1).
#ifndef Payload
  #error Run tools/Build.ps1 -Publish -Installer
#endif
#define Site "https://github.com/ByLovis/LovisPlayer"
#define ProgId "ByLovis.LovisPlayer.Video"
#define Executable "LovisPlayer.exe"

[Setup]
AppId=ByLovis.LovisPlayer
AppName=LovisPlayer
AppVersion={#ProductVersion}
AppPublisher=ByLovis
AppPublisherURL={#Site}
AppSupportURL={#Site}/issues
AppUpdatesURL={#Site}/releases
VersionInfoVersion={#ProductVersion}.0
VersionInfoDescription=LovisPlayer Setup
VersionInfoProductName=LovisPlayer
VersionInfoCompany=ByLovis
VersionInfoCopyright=Copyright © 2026 ByLovis
OutputBaseFilename=LovisPlayer-{#ProductVersion}-Setup-x64
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
MinVersion=10.0
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\LovisPlayer
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#Executable}
UninstallDisplayName=LovisPlayer
WizardStyle=modern dynamic
SetupIconFile=..\src\LovisPlayer.Desktop\Assets\LovisPlayer.ico
WizardSmallImageFile={#Mark}
Compression=lzma2/normal
SolidCompression=yes
CloseApplications=yes
CloseApplicationsFilter=LovisPlayer.exe,libmpv-2.dll,vulkan-1.dll
RestartApplications=no
ChangesAssociations=yes
#ifdef SignBuild
SignTool=lovis
SignedUninstaller=yes
#endif

[Languages]
Name: "zhcn"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
zhcn.OpenWith=将 LovisPlayer 添加到常用视频文件的“打开方式”
en.OpenWith=Show LovisPlayer in the Open with menu for common video files
zhcn.VideoFile=视频文件
en.VideoFile=Video file
zhcn.KeepData=卸载会保留本机设置、登录信息和播放历史。免安装版也使用这些资料。
en.KeepData=Uninstalling keeps your settings, sign-ins and history. The ZIP version shares this data.
zhcn.UpdateWaitFailed=未能确认旧版 LovisPlayer 已退出。请关闭播放器后重试。
en.UpdateWaitFailed=Setup could not confirm that LovisPlayer has exited. Close the player and try again.

[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked
Name: openwith; Description: "{cm:OpenWith}"; Flags: unchecked

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{userprograms}\LovisPlayer"; Filename: "{app}\{#Executable}"
Name: "{userdesktop}\LovisPlayer"; Filename: "{app}\{#Executable}"; Tasks: desktopicon

[Registry]
; Add a candidate, never change a default or another application's ProgID.
Root: HKCU; Subkey: "Software\Classes\{#ProgId}"; ValueType: string; ValueName: ""; ValueData: "{cm:VideoFile}"; Tasks: openwith; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\{#ProgId}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#Executable}"",0"; Tasks: openwith
Root: HKCU; Subkey: "Software\Classes\{#ProgId}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#Executable}"" ""%1"""; Tasks: openwith
#dim VideoExts[12] {"mkv", "mp4", "mov", "avi", "m4v", "webm", "ts", "m2ts", "wmv", "flv", "mpg", "mpeg"}
#sub RegisterExtension
Root: HKCU; Subkey: "Software\Classes\.{#VideoExts[Index]}\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Tasks: openwith; Flags: uninsdeletevalue uninsdeletekeyifempty
#endsub
#define Index
#for {Index = 0; Index < DimOf(VideoExts); Index++} RegisterExtension

[Run]
Filename: "{app}\{#Executable}"; Description: "{cm:LaunchProgram,LovisPlayer}"; Flags: nowait postinstall skipifsilent; Check: not IsPlayerUpdate
Filename: "{app}\{#Executable}"; WorkingDir: "{app}"; Flags: nowait runasoriginaluser; Check: IsPlayerUpdate

[Code]
const
  SynchronizeAccess = $00100000;
  ErrorInvalidParameter = 87;
  WaitObject0 = 0;

function OpenProcess(Access: DWORD; Inherit: BOOL; PID: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall setuponly';
function WaitForSingleObject(Process: THandle; Milliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall setuponly';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall setuponly';

function IsPlayerUpdate: Boolean;
begin
  Result := ExpandConstant('{param:LOVISUPDATEPID|}') <> '';
end;

// The player owns its settings and playback shutdown. Only wait for its exit.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  PIDText: String;
  PID: Integer;
  Player: THandle;
begin
  Result := '';
  if not IsPlayerUpdate then Exit;
  Result := CustomMessage('UpdateWaitFailed');
  PIDText := ExpandConstant('{param:LOVISUPDATEPID|}');
  PID := StrToIntDef(PIDText, 0);
  if (PID <= 0) or (IntToStr(PID) <> PIDText) then Exit;

  Player := OpenProcess(SynchronizeAccess, False, PID);
  if Player = 0 then begin
    // A valid PID may already be gone by the time Setup starts.
    if DLLGetLastError = ErrorInvalidParameter then Result := '';
    Exit;
  end;
  try
    if WaitForSingleObject(Player, 30000) = WaitObject0 then Result := '';
  finally
    CloseHandle(Player);
  end;
end;

procedure InitializeWizard;
begin
  WizardForm.SelectTasksLabel.Caption := CustomMessage('KeepData');
end;
