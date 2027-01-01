; VoiceClean — Inno Setup 7 Windows Installer Script (Self-Contained Folder Mode)
; Minimum compiler version: Inno Setup 6.6+ / 7.x (tested with Inno Setup 7.1.1 x64) for WizardStyle=modern dark.
;
; Native dependency note (Step 0 PE import audit):
;   onnxruntime.dll, sherpa-onnx-c-api.dll, sherpa-onnx.dll, and all 483 self-contained .NET 10 files
;   have 0 external VCRUNTIME140/MSVCP140/CONCRT140/VCOMP140 imports (vcruntime140_cor3.dll is bundled).
;   Therefore no VC++ Redistributable installer or guard is required.
;
; VB-Audio licensing note:
;   VB-CABLE and Hi-Fi Cable are NOT bundled inside this installer; users download them free from vb-audio.com.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#define AppName "VoiceClean"
#define AppExeName "VoiceClean.App.exe"
#define AppPublisher "VoiceClean (100% Local / Offline)"
#define VbAudioUrl "https://vb-audio.com/Cable/"
#define SourceDir "..\dist\VoiceClean-SelfContained"
#define AppMutexName "Local\VoiceClean_SingleInstance_Mutex"

[Setup]
; Permanent fixed GUID — never change across releases so upgrades happen cleanly in place.
AppId={{438C6191-D272-45D3-B0E2-CD59420DB160}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppSupportURL={#VbAudioUrl}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableDirPage=no
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=VoiceClean-Setup-v{#AppVersion}-win-x64
SetupIconFile=..\WpfApp1\src\VoiceClean.App\Assets\VoiceClean.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}

; x64 only
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

; Strong solid LZMA2 compression
Compression=lzma2/max
SolidCompression=yes

; Obsidian-friendly dark wizard (Inno Setup 6.6+ / 7.x)
WizardStyle=modern dark

; Non-admin Current User default (%LocalAppData%\Programs\VoiceClean), optional All Users via dialog
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

; Safe in-place upgrades
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,settings.json,logs\*,diagnostics\*,backups\*,*.ico"

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"
Name: "{autoprograms}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
var
  CableInfoPage: TOutputMsgMemoWizardPage;
  VbLinkLabel: TNewStaticText;

function InitializeSetup(): Boolean;
begin
  Result := True;
  if CheckForMutexes('{#AppMutexName}') then
  begin
    if WizardSilent then
    begin
      Result := False;
      Exit;
    end;
    MsgBox(
      'VoiceClean is currently running.' + #13#10 + #13#10 +
      'Please close VoiceClean from the system tray (right-click icon -> Exit) so your Windows ' +
      'audio defaults are restored cleanly, then run Setup again.',
      mbError, MB_OK);
    Result := False;
  end;
end;

procedure VbLinkClick(Sender: TObject);
var
  ErrorCode: Integer;
begin
  ShellExec('open', '{#VbAudioUrl}', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
end;

procedure InitializeWizard();
var
  GuideText: String;
  TopOffset: Integer;
begin
  GuideText :=
    '1. One-time separate free virtual audio drivers (NOT bundled due to licensing):' + #13#10 +
    '   - VB-CABLE' + #13#10 +
    '   - Hi-Fi Cable' + #13#10 +
    '   Download both free at: {#VbAudioUrl}' + #13#10 + #13#10 +
    '2. Run each driver installer as Administrator, then REBOOT Windows.' + #13#10 +
    '   After reboot, open Windows Sound Control Panel (mmsys.cpl) and confirm BOTH sides' + #13#10 +
    '   of Hi-Fi Cable (Playback "Hi-Fi Cable Input" & Recording "Hi-Fi Cable Output") match' + #13#10 +
    '   at 48,000 Hz (same bit depth).' + #13#10 + #13#10 +
    '3. .NET 10 is already bundled inside VoiceClean — no separate .NET download needed.' + #13#10 +
    '   (Zero external VC++ Redistributable download needed either.)' + #13#10 + #13#10 +
    '4. Windows SmartScreen heads-up:' + #13#10 +
    '   Because this is an unsigned personal build, Windows may show' + #13#10 +
    '   "Windows protected your PC" once. Click "More info" -> "Run anyway".' + #13#10 + #13#10 +
    '5. Your saved preferences in %LOCALAPPDATA%\VoiceClean\settings.json are kept safe' + #13#10 +
    '   across upgrades and untouched by this installer.';

  CableInfoPage := CreateOutputMsgMemoPage(
    wpInstalling,
    'Required Virtual Audio Drivers & Quick Notes',
    'Two free VB-Audio drivers are needed once before turning VoiceClean ON.',
    'Review these quick notes, then click Next to finish:',
    GuideText);

  // Add a clickable VB-Audio download link on the Finished page
  TopOffset := WizardForm.FinishedLabel.Top + WizardForm.FinishedLabel.Height + ScaleY(14);
  VbLinkLabel := TNewStaticText.Create(WizardForm.FinishedPage);
  VbLinkLabel.Parent := WizardForm.FinishedPage;
  VbLinkLabel.Left := WizardForm.FinishedLabel.Left;
  VbLinkLabel.Top := TopOffset;
  VbLinkLabel.Caption := 'Download VB-CABLE && Hi-Fi Cable (vb-audio.com/Cable)';
  VbLinkLabel.Font.Color := $00C2E314; // Obsidian mint #14E3C2 (BGR)
  VbLinkLabel.Font.Style := [fsUnderline];
  VbLinkLabel.Cursor := crHand;
  VbLinkLabel.OnClick := @VbLinkClick;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  UserDataDir: String;
  Answer: Integer;
begin
  if (CurUninstallStep = usUninstall) and (not UninstallSilent) then
  begin
    UserDataDir := ExpandConstant('{localappdata}\VoiceClean');
    if DirExists(UserDataDir) then
    begin
      Answer := MsgBox(
        'Do you also want to remove your saved VoiceClean settings and logs?' + #13#10 + #13#10 +
        UserDataDir + #13#10 + #13#10 +
        'Click "No" to keep your preferences for future reinstalls.',
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2);
      if Answer = IDYES then
      begin
        DelTree(UserDataDir, True, True, True);
      end;
    end;
  end;
end;
