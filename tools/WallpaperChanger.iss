; WallpaperChanger installer script
; Build:  "C:\Users\Administrator\InnoSetup6\ISCC.exe" WallpaperChanger.iss

#define MyAppName "WallpaperChanger"
#define MyAppPublisher "tiny-andr"
#define MyAppVersionFile FileOpen(AddBackslash(SourcePath) + "..\version.txt")
#if !MyAppVersionFile
  #error Cannot open ..\version.txt for the release version
#endif
#define MyAppVersion Trim(FileRead(MyAppVersionFile))
#expr FileClose(MyAppVersionFile)
#define MyAppExe "WallpaperChanger.exe"

[Setup]
AppId={{B3F5A8E2-7C4D-4A9E-9B2F-1D5E8C7A0F3B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExe}
Compression=lzma2/ultra
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
; The tray app treats WM_CLOSE as "hide to tray", so Restart Manager's polite
; close request never ends the process. Force-terminate it during an upgrade;
; [Run] below (not Restart Manager) is responsible for starting it again.
CloseApplications=force
RestartApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
; Final deliverables only: the versioned installer goes straight to dist/.
; The .iss itself is source and stays here; the exe it packages is the
; intermediate publish output under native\WallpaperChanger\bin\.
OutputDir=..\dist
OutputBaseFilename=WallpaperChanger-v{#MyAppVersion}-win-x64
SetupIconFile=..\icon.ico
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Installer

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[CustomMessages]
; Uninstall error path only (normally never shown): a process running from {app} could not be stopped.
chinesesimplified.UninstallKillFailed=无法结束正在从安装目录运行的程序，卸载已取消，尚未删除任何文件。

[Tasks]
Name: "autostart"; Description: "开机自动启动 {#MyAppName}"; GroupDescription: "附加选项:"; Flags: unchecked
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加选项:"
Name: "runnow"; Description: "安装完成后立即启动 {#MyAppName}"; GroupDescription: "附加选项:"

[Files]
Source: "..\native\WallpaperChanger\bin\Release\net8.0-windows\win-x64\publish\{#MyAppExe}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"
Name: "{userstartup}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"; Tasks: autostart
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"; Tasks: desktopicon

[Run]
; No skipifsilent: the in-app updater starts this installer with /VERYSILENT
; and then exits, so the app has to come back by itself afterwards. An
; interactive install still starts it from the finished page (postinstall).
; runasoriginaluser: the installer is elevated, but the app must come back
; with the user's normal token - otherwise it starts as admin, and before
; 2.1.1 that meant it read/created a config next to the exe in Program Files
; instead of the real one in %LocalAppData%.
Filename: "{app}\{#MyAppExe}"; Description: "启动 {#MyAppName}"; Tasks: runnow; Flags: nowait postinstall runasoriginaluser

[Code]
// WallpaperChanger lives in the notification area and treats WM_CLOSE as
// "hide to tray". Inno's Restart Manager settings (CloseApplications /
// RestartApplications) only apply to Setup; the uninstaller never uses them,
// so a running tray instance survives DeleteFile and the app directory is left
// half deleted. Uninstall is an explicit removal request: once the user has
// confirmed, terminate every process whose image is under {app} (the tray app
// and any same-exe helpers such as /thumb, /lnkcheck, /lnkset, /pickfolder),
// wait for each process object to be signaled, and only then let Inno delete
// the installed files. No window message or app cooperation is required.
// Installation/upgrade behaviour is intentionally unchanged.
type
  { PROCESSENTRY32W as laid out in Inno's 32-bit engine. szExeFile is kept so
    SizeOf matches; processes are identified by full image path below. }
  TProcessEntry32W = record
    dwSize: DWORD;
    cntUsage: DWORD;
    th32ProcessID: DWORD;
    th32DefaultHeapID: DWORD;
    th32ModuleID: DWORD;
    cntThreads: DWORD;
    th32ParentProcessID: DWORD;
    pcPriClassBase: Longint;
    dwFlags: DWORD;
    szExeFile: array[0..259] of Char;
  end;

const
  PROCESS_SYNCHRONIZE = $00100000;
  PROCESS_TERMINATE = $0001;
  PROCESS_QUERY_LIMITED_INFORMATION = $1000;
  TH32CS_SNAPPROCESS = $00000002;
  INVALID_HANDLE_VALUE = $FFFFFFFF;
  MAX_EXE_PATH = 1024;
  WAIT_SIGNALED = 0;
  ERROR_INVALID_PARAMETER = 87;
  { How long the uninstaller waits for each terminated process to be signaled. }
  KILL_WAIT_MS = 10000;

function WinOpenProcess(DesiredAccess: DWORD; InheritHandle: BOOL; ProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WinTerminateProcess(Process: THandle; ExitCode: DWORD): BOOL;
  external 'TerminateProcess@kernel32.dll stdcall';
function WinGetCurrentProcessId: DWORD;
  external 'GetCurrentProcessId@kernel32.dll stdcall';
function WinCreateToolhelp32Snapshot(Flags, ProcessId: DWORD): DWORD;
  external 'CreateToolhelp32Snapshot@kernel32.dll stdcall';
function WinProcess32First(Snapshot: DWORD; var Entry: TProcessEntry32W): BOOL;
  external 'Process32FirstW@kernel32.dll stdcall';
function WinProcess32Next(Snapshot: DWORD; var Entry: TProcessEntry32W): BOOL;
  external 'Process32NextW@kernel32.dll stdcall';
function WinQueryFullProcessImageName(Process: THandle; Flags: DWORD; ExeName: String; var Size: DWORD): BOOL;
  external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function WinWaitForSingleObject(Handle: THandle; Milliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function WinCloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';
function WinGetLastError: DWORD;
  external 'GetLastError@kernel32.dll stdcall';

{ True when ImagePath is an executable living inside the install directory. }
function IsInstalledImage(const ImagePath: String): Boolean;
var
  AppDir: String;
begin
  AppDir := AddBackslash(ExpandConstant('{app}'));
  Result := Pos(Lowercase(AppDir), Lowercase(ImagePath)) = 1;
end;

// UNINSTALL POLICY: terminate, do not ask. Enumerates every process and keeps
// those whose executable image is under the install dir: the main exe, helpers,
// hidden or hung instances alike. Each is terminated and its process object
// awaited. Inno's own unins*.exe is skipped. Returns False if any target cannot
// be proven dead (for example access denied on an elevated process), so the
// caller aborts before a single installed file is deleted.
function TerminateInstalledProcesses: Boolean;
var
  Snapshot: DWORD;
  Entry: TProcessEntry32W;
  CurrentPid: DWORD;
  ProcessHandle: THandle;
  ImagePath: String;
  ImageSize: DWORD;
  EntryName: String;
  FileName: String;
  WaitResult: DWORD;
  LastError: DWORD;
  I: Integer;
begin
  Result := True;
  Snapshot := WinCreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
  if Snapshot = INVALID_HANDLE_VALUE then
  begin
    Log('Uninstall cleanup: CreateToolhelp32Snapshot failed.');
    Result := False;
    Exit;
  end;
  CurrentPid := WinGetCurrentProcessId;
  Entry.dwSize := SizeOf(Entry);
  if WinProcess32First(Snapshot, Entry) then
  begin
    repeat
      if (Entry.th32ProcessID <> 0) and (Entry.th32ProcessID <> CurrentPid) then
      begin
        EntryName := '';
        for I := 0 to 259 do
          if Entry.szExeFile[I] <> #0 then
            EntryName := EntryName + Entry.szExeFile[I];
        ProcessHandle := WinOpenProcess(PROCESS_TERMINATE or PROCESS_SYNCHRONIZE or PROCESS_QUERY_LIMITED_INFORMATION, False, Entry.th32ProcessID);
        if ProcessHandle <> 0 then
        begin
          ImagePath := '';
          ImageSize := MAX_EXE_PATH;
          SetLength(ImagePath, MAX_EXE_PATH);
          if WinQueryFullProcessImageName(ProcessHandle, 0, ImagePath, ImageSize) then
          begin
            SetLength(ImagePath, ImageSize);
            FileName := Lowercase(ExtractFileName(ImagePath));
            if (Copy(FileName, 1, 5) <> 'unins') and IsInstalledImage(ImagePath) then
            begin
              Log('Uninstall cleanup: terminating ' + ImagePath);
              WinTerminateProcess(ProcessHandle, 1);
              WaitResult := WinWaitForSingleObject(ProcessHandle, KILL_WAIT_MS);
              if WaitResult <> WAIT_SIGNALED then
              begin
                Log('Uninstall cleanup: process still alive after termination.');
                Result := False;
              end;
            end;
          end
          else if Lowercase(EntryName) = Lowercase('{#MyAppExe}') then
          begin
            { Image path unknown for our own exe name: never assume it is
              unrelated; fail closed and cancel the uninstall. }
            Log('Uninstall cleanup: cannot query image path of ' + EntryName);
            Result := False;
          end;
          WinCloseHandle(ProcessHandle);
        end
        else if Lowercase(EntryName) = Lowercase('{#MyAppExe}') then
        begin
          LastError := WinGetLastError;
          if LastError <> ERROR_INVALID_PARAMETER then
          begin
            { Typically a higher-integrity process this uninstaller cannot open.
              ERROR_INVALID_PARAMETER means it exited between snapshot and open. }
            Log('Uninstall cleanup: cannot open ' + EntryName + ' for termination.');
            Result := False;
          end;
        end;
      end;
    until not WinProcess32Next(Snapshot, Entry);
  end;
  WinCloseHandle(Snapshot);
end;

{ No prompt and no early exit request before the user confirms uninstall. }
function InitializeUninstall(): Boolean;
begin
  Result := True;
end;

{ Runs after confirmation and before Inno's PerformUninstall. Forced stop
  comes first; RaiseException aborts the whole uninstall in the error path. }
procedure CurUninstallStepChanged(UninstallStep: TUninstallStep);
begin
  if UninstallStep = usUninstall then
  begin
    if not TerminateInstalledProcesses then
      RaiseException(CustomMessage('UninstallKillFailed'));
    { AutoStartHelper writes this exact Startup-folder shortcut; remove the
      registration even when the app (not Setup's optional task) created it. }
    DeleteFile(ExpandConstant('{userstartup}\{#MyAppName}.lnk'));
  end;
end;

