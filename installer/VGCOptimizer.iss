; Instalador de VGC Optimizer (Inno Setup 6). Se compila con build-installer.bat.

#define AppName "VGC Optimizer"
; build-installer.bat pasa la versión real (la del .csproj) con /DAppVersion=...; este valor solo se usa si se compila a mano.
#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#define AppExe "VGCOptimizer.exe"

[Setup]
; Identificador único de la app: permite que una versión nueva se instale encima de la anterior.
AppId={{8E5B6F0A-4C1D-4E52-9B7A-2A6D5C3F1E90}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=VGC
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=Output
OutputBaseFilename=VGCOptimizer-Setup
SetupIconFile=..\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern
WizardImageFile=wizard-large.bmp
WizardSmallImageFile=wizard-small.bmp
Compression=lzma2/ultra64
SolidCompression=yes
; La app pide permisos de Administrador, así que el instalador también.
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Si la app está abierta (aunque sea oculta en la bandeja) el instalador avisa y la cierra.
AppMutex=Global\VGCOptimizer.SingleInstance
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
spanish.AutoStart=Iniciar VGC Optimizer con Windows (en segundo plano, en la bandeja)
english.AutoStart=Start VGC Optimizer with Windows (in the background, in the tray)
spanish.LaunchApp=Abrir VGC Optimizer ahora
english.LaunchApp=Open VGC Optimizer now
spanish.AskRemoveData=¿Quieres borrar también tu configuración, perfiles y registro de VGC Optimizer?%n%nLas optimizaciones que hayas aplicado a Windows se mantienen. Si quieres deshacerlas, hazlo desde la app (perfil "Windows Stock") antes de desinstalar.
english.AskRemoveData=Do you also want to delete your VGC Optimizer settings, profiles and log?%n%nThe optimizations you applied to Windows are kept. If you want to undo them, do it from the app ("Windows Stock" profile) before uninstalling.

spanish.PawnIoTask=Instalar el controlador de sensores PawnIO (necesario para ver la temperatura y el consumo de la CPU)
english.PawnIoTask=Install the PawnIO sensor driver (needed to see CPU temperature and power draw)
spanish.PawnIoGroup=Monitorización
english.PawnIoGroup=Monitoring
spanish.PawnIoDownloading=Descargando el controlador de sensores PawnIO…
english.PawnIoDownloading=Downloading the PawnIO sensor driver…
spanish.PawnIoDownloadingFile=Descargando PawnIO_setup.exe (verificado con SHA-256)
english.PawnIoDownloadingFile=Downloading PawnIO_setup.exe (verified with SHA-256)
spanish.PawnIoFailed=No se pudo descargar el controlador de sensores PawnIO (%1).%n%nVGC Optimizer se instalará igualmente; las temperaturas de la CPU se pueden activar después desde Monitor → Hardware y temperaturas.
english.PawnIoFailed=The PawnIO sensor driver could not be downloaded (%1).%n%nVGC Optimizer will still be installed; CPU temperatures can be enabled later from Monitor → Hardware and temperatures.
spanish.PawnIoInstalling=Instalando el controlador de sensores PawnIO…
english.PawnIoInstalling=Installing the PawnIO sensor driver…

spanish.PresentMonTask=Instalar el contador de FPS (PresentMon de Intel, 1 MB) y activar el overlay de rendimiento (FPS, temperaturas y frecuencias en el juego)
english.PresentMonTask=Install the FPS counter (Intel PresentMon, 1 MB) and turn on the performance overlay (FPS, temperatures and clocks in game)
spanish.PresentMonDownloadingFile=Descargando PresentMon (verificado con SHA-256 y con la firma de Intel)
english.PresentMonDownloadingFile=Downloading PresentMon (verified with SHA-256 and Intel's signature)
spanish.PresentMonFailed=No se pudo descargar el contador de FPS PresentMon (%1).%n%nVGC Optimizer se instalará igualmente; puedes instalarlo después desde la pantalla Overlay de rendimiento.
english.PresentMonFailed=The PresentMon FPS counter could not be downloaded (%1).%n%nVGC Optimizer will still be installed; you can install it later from the Performance overlay screen.
spanish.PresentMonInstalling=Instalando el contador de FPS y activando el overlay…
english.PresentMonInstalling=Installing the FPS counter and turning on the overlay…

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "{cm:AutoStart}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
; Controlador firmado de terceros (namazso.PawnIO). No se incluye en este instalador: se descarga de su página oficial de GitHub y se comprueba su SHA-256.
Name: "pawnio"; Description: "{cm:PawnIoTask}"; GroupDescription: "{cm:PawnIoGroup}"; Check: not PawnIoInstalled
; Contador de FPS de Intel (MIT, firmado). Tampoco se incluye: se descarga de su GitHub oficial, se comprueba su SHA-256 y la app comprueba además la firma de Intel. Viene marcado, igual que PawnIO.
Name: "presentmon"; Description: "{cm:PresentMonTask}"; GroupDescription: "{cm:PawnIoGroup}"; Check: not PresentMonInstalled

[Files]
Source: "..\dist-standalone\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; Crea la tarea programada de inicio con Windows (la misma que usa el interruptor de Ajustes).
Filename: "{app}\{#AppExe}"; Parameters: "--install-autostart"; Flags: runhidden waituntilterminated; Tasks: autostart
; Controlador de sensores (descargado antes en el asistente). Modo silencioso oficial: -install -silent.
Filename: "{tmp}\PawnIO_setup.exe"; Parameters: "-install -silent"; StatusMsg: "{cm:PawnIoInstalling}"; Flags: waituntilterminated; Tasks: pawnio; Check: PawnIoDownloaded
; Contador de FPS: la app (ya instalada) comprueba la firma de Intel, lo guarda en su carpeta de herramientas y deja el overlay activado.
Filename: "{app}\{#AppExe}"; Parameters: "--install-presentmon ""{tmp}\PresentMon-2.6.0-x64.exe"""; StatusMsg: "{cm:PresentMonInstalling}"; Flags: runhidden waituntilterminated; Tasks: presentmon; Check: PresentMonDownloaded
; Tras una actualización silenciosa desde la propia app (/RELAUNCH=1) la app se vuelve a abrir sola.
Filename: "{app}\{#AppExe}"; Flags: nowait shellexec; Check: RelaunchRequested
; shellexec: el .exe exige Administrador y así Windows muestra el aviso de elevación en vez de fallar.
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "--remove-autostart"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveAutostart"

[Code]
const
  PawnIoUrl = 'https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe';
  PawnIoSha256 = '1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032';
  PresentMonUrl = 'https://github.com/GameTechDev/PresentMon/releases/download/v2.6.0/PresentMon-2.6.0-x64.exe';
  PresentMonSha256 = 'b2a706bc6ad475749e3b7e3409263aa1e6906d45bdcf993f6dbc0f660188f1af';

var
  PawnIoReady: Boolean;
  PresentMonReady: Boolean;
  DownloadPage: TDownloadWizardPage;

function PawnIoInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\PawnIO')
         or RegKeyExists(HKLM64, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO')
         or RegKeyExists(HKLM32, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO');
end;

function PresentMonInstalled: Boolean;
begin
  Result := FileExists(ExpandConstant('{userappdata}\VGC Optimizer\tools\PresentMon.exe'));
end;

function PresentMonDownloaded: Boolean;
begin
  Result := PresentMonReady;
end;

function RelaunchRequested: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

function PawnIoDownloaded: Boolean;
begin
  Result := PawnIoReady;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(ExpandConstant('{cm:PawnIoDownloading}'), '', nil);
end;

// Descarga un archivo (con su SHA-256) en la carpeta temporal. Si falla (sin internet, hash distinto…) avisa y devuelve False: el resto se instala igualmente.
function TryDownload(const Url, FileName, Sha256, ProgressText, FailedMessage: String): Boolean;
begin
  Result := False;
  DownloadPage.Clear;
  DownloadPage.Add(Url, FileName, Sha256);
  DownloadPage.SetText(ProgressText, '');
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
      Result := True;
    except
      if DownloadPage.AbortedByUser then
        Log('Descarga de ' + FileName + ' cancelada por el usuario.')
      else
        SuppressibleMsgBox(FmtMessage(FailedMessage, [GetExceptionMessage]), mbInformation, MB_OK, IDOK);
    end;
  finally
    DownloadPage.Hide;
  end;
end;

// Antes de instalar se descargan los componentes marcados (controlador de sensores y contador de FPS).
function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = wpReady then
  begin
    PawnIoReady := False;
    PresentMonReady := False;
    if WizardIsTaskSelected('pawnio') then
      PawnIoReady := TryDownload(PawnIoUrl, 'PawnIO_setup.exe', PawnIoSha256,
        ExpandConstant('{cm:PawnIoDownloadingFile}'), ExpandConstant('{cm:PawnIoFailed}'));
    if WizardIsTaskSelected('presentmon') then
      PresentMonReady := TryDownload(PresentMonUrl, 'PresentMon-2.6.0-x64.exe', PresentMonSha256,
        ExpandConstant('{cm:PresentMonDownloadingFile}'), ExpandConstant('{cm:PresentMonFailed}'));
  end;
end;

// Al desinstalar se pregunta si se borran también los datos del usuario (%AppData%\VGC Optimizer).
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    // SuppressibleMsgBox respeta /SUPPRESSMSGBOXES (desinstalación silenciosa): en ese caso responde "No" y conserva los datos.
    if SuppressibleMsgBox(ExpandConstant('{cm:AskRemoveData}'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(ExpandConstant('{userappdata}\VGC Optimizer'), True, True, True);
  end;
end;
