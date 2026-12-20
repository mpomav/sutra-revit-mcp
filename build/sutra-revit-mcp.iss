; ----------------------------------------------------------------------------
; Sutra — Revit MCP (SCIO DC) — Windows Setup Installer
; Clean-room installer & in-place upgrader for Revit 2023–2027 + MCP Server
; ----------------------------------------------------------------------------

#define AppName        "Sutra — Revit MCP"
#define AppPublisher   "SCIO DC"
#define AppUrl         "https://github.com/mpomav/sutra-revit-mcp"
#ifndef AppVersion
  #define AppVersion "1.7.7"
#endif
#ifndef StageDir
  #define StageDir "..\dist\sutra-1.7.7"
#endif

[Setup]
AppId={{8F7B4E21-9A3C-4D1B-B62E-5C04A1F9E204}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}
AppUpdatesURL={#AppUrl}/releases
DefaultDirName={localappdata}\Programs\Scio\MCP
UsePreviousAppDir=yes
DefaultGroupName=Sutra — Revit MCP
DisableProgramGroupPage=yes
DisableDirPage=yes
OutputDir=..\dist
OutputBaseFilename=sutra-revit-mcp-{#AppVersion}-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=assets\sutra-setup.ico
WizardImageFile=assets\sutra-wizard-100.bmp,assets\sutra-wizard-125.bmp,assets\sutra-wizard-150.bmp,assets\sutra-wizard-175.bmp,assets\sutra-wizard-200.bmp,assets\sutra-wizard-225.bmp,assets\sutra-wizard-250.bmp
WizardImageStretch=no
WizardSmallImageFile=assets\sutra-small-100.bmp,assets\sutra-small-125.bmp,assets\sutra-small-150.bmp,assets\sutra-small-175.bmp,assets\sutra-small-200.bmp,assets\sutra-small-225.bmp,assets\sutra-small-250.bmp
PrivilegesRequired=lowest
UninstallDisplayName={#AppName} {#AppVersion}
UninstallDisplayIcon={app}\server\scio-revit-mcp.exe
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
es.RevitRunning=Autodesk Revit está abierto. Cierra todas las ventanas de Revit antes de continuar con la instalación o actualización de Sutra.
en.RevitRunning=Autodesk Revit is currently running. Close all Revit windows before continuing Sutra installation or upgrade.
es.CadRunning=AutoCAD / Civil 3D está abierto. Cierra todas las ventanas de AutoCAD / Civil 3D antes de continuar con la instalación o actualización de Sutra.
en.CadRunning=AutoCAD / Civil 3D is currently running. Close all AutoCAD / Civil 3D windows before continuing Sutra installation or upgrade.
es.NavisRunning=Autodesk Navisworks Manage está abierto. Cierra todas las ventanas de Navisworks antes de continuar con la instalación o actualización de Sutra.
en.NavisRunning=Autodesk Navisworks Manage is currently running. Close all Navisworks windows before continuing Sutra installation or upgrade.
es.FinishedInstall=Sutra MCP v%1 se instaló correctamente para el usuario de Windows "%8".%n%nServidor MCP unificado (nombre en tu cliente IA: "sutra"):%n%2%n%nRevit actualizado: %3%nAutoCAD / Civil 3D actualizado: %4%nNavisworks actualizado: %5%nClientes MCP configurados: %6%nModo de herramientas: %7%n%nNota: Sutra convive con otros MCPs y en "Code Mode" expone 4 meta-herramientas (scio_*) ahorrando >85%% de tokens.%nCierra completamente tu cliente de IA (Claude Desktop: clic derecho en la bandeja -> Salir/Quit; Antigravity: Additional Options (...) -> MCP Servers -> Refresh o reinicia la app) y abre Revit, AutoCAD, Civil 3D o Navisworks.
en.FinishedInstall=Sutra MCP v%1 was installed successfully for Windows user "%8".%n%nUnified MCP Server (registered as "sutra" in your AI client):%n%2%n%nUpdated Revit versions: %3%nUpdated AutoCAD / Civil 3D versions: %4%nUpdated Navisworks versions: %5%nConfigured MCP clients: %6%nTool visibility mode: %7%n%nNote: Sutra coexists safely with other MCPs and in "Code Mode" exposes 4 meta-tools (scio_*) saving >85%% of context tokens.%nFully quit your AI client (Claude Desktop: right-click system tray icon -> Quit; Antigravity: Additional Options (...) -> MCP Servers -> Refresh or restart the app) and open Revit, AutoCAD, Civil 3D, or Navisworks.
es.FinishedUpgrade=Sutra MCP se actualizó correctamente (%1 -> v%2) para el usuario "%9".%n%nServidor MCP unificado (Revit + AutoCAD/Civil 3D + Navisworks):%n%3%n%nRevit actualizado: %4%nAutoCAD / Civil 3D actualizado: %5%nNavisworks actualizado: %6%nClientes MCP actualizados: %7%nModo de herramientas: %8%n%nCierra completamente tu cliente de IA (Claude Desktop: bandeja -> Salir/Quit; Antigravity: MCP Servers -> Refresh o reinicia la app) y abre Revit, AutoCAD, Civil 3D o Navisworks para cargar la nueva versión.
en.FinishedUpgrade=Sutra MCP was upgraded successfully (%1 -> v%2) for Windows user "%9".%n%nUnified MCP Server (Revit + AutoCAD/Civil 3D + Navisworks):%n%3%n%nUpdated Revit versions: %4%nUpdated AutoCAD / Civil 3D versions: %5%nUpdated Navisworks versions: %6%nUpdated MCP clients: %7%nTool visibility mode: %8%n%nFully quit your AI client (Claude Desktop: tray -> Quit; Antigravity: MCP Servers -> Refresh or restart the app) and open Revit, AutoCAD, Civil 3D, or Navisworks to load the new version.
es.CustomMcpPageTitle=Carpetas de configuración MCP adicionales (opcional)
en.CustomMcpPageTitle=Additional MCP Config Folders (Optional)
es.CustomMcpPageSubtitle=Si tu cliente de IA guarda su archivo MCP en otra carpeta, búscala aquí para evitar problemas de ruta.
en.CustomMcpPageSubtitle=If your AI client stores its MCP config file in another folder, browse for it here to avoid path issues.
es.CustomMcpPageDesc=Puedes dejar estos campos vacíos si ya seleccionaste tus clientes en el paso anterior. Si eliges una carpeta (ej. ~/.gemini/config, %APPDATA%\Claude, ~/.codex o una instalación portátil), Sutra detectará automáticamente mcp_config.json, claude_desktop_config.json, mcp.json, settings.json, .claude.json o config.toml dentro de ella (o creará mcp_config.json). También puedes pegar la ruta exacta de un archivo .json o .toml:
en.CustomMcpPageDesc=You can leave these fields blank if you already selected your clients on the previous step. If you browse to a folder (e.g. ~/.gemini/config, %APPDATA%\Claude, ~/.codex, or a portable install), Sutra automatically detects mcp_config.json, claude_desktop_config.json, mcp.json, settings.json, .claude.json, or config.toml inside it (or creates mcp_config.json). You can also paste an exact .json or .toml file path:
es.CustomMcpFolder1=Carpeta o archivo MCP adicional 1 (opcional):
en.CustomMcpFolder1=Additional MCP folder or file 1 (optional):
es.CustomMcpFolder2=Carpeta o archivo MCP adicional 2 (opcional):
en.CustomMcpFolder2=Additional MCP folder or file 2 (optional):
es.NoMcpSelectedWarn=No seleccionaste ningún cliente de IA ni indicaste una carpeta MCP adicional.%n%nSi continúas, Sutra se instalará en Revit/CAD/Navisworks pero NO se registrará en ningún cliente de IA.%n%n¿Deseas continuar sin configurar clientes MCP? (Haz clic en "No" para volver y seleccionar uno).
en.NoMcpSelectedWarn=You did not select any AI client or specify an additional MCP folder.%n%nIf you continue, Sutra will install the Revit/CAD/Navisworks add-ins, but will NOT be registered in any AI client.%n%nDo you want to continue without configuring any MCP client? (Click "No" to go back and select one).
es.AdminWarn=Aviso: Estás ejecutando el instalador con privilegios de Administrador bajo el usuario de Windows "%1".%n%nSutra se instala por usuario (sin requerir administrador) en:%n%2%n%nSi usaste "Ejecutar como administrador" con otra cuenta de TI, los archivos de Revit y MCP se guardarán en el perfil de "%1" y no en el del usuario real.%n%n¿Deseas continuar de todos modos?
en.AdminWarn=Notice: You are running the installer with Administrator privileges under Windows user "%1".%n%nSutra installs per-user (no admin needed) into:%n%2%n%nIf you used "Run as administrator" with a different IT account, Revit and MCP files will be written to "%1"'s profile instead of the actual user.%n%nDo you want to continue anyway?
es.NoRevitFound=ninguna detectada (2023–2027)
en.NoRevitFound=none detected (2023–2027)
es.NoCadFound=ninguna detectada (2023–2026)
en.NoCadFound=none detected (2023–2026)
es.NoMcpConfigured=ninguno seleccionado (puedes ejecutar scripts\configure-mcp-clients.ps1 después)
es.NoNavisFound=ninguna detectada (2024–2027)
en.NoNavisFound=none detected (2024–2027)
en.NoMcpConfigured=none selected (you can run scripts\configure-mcp-clients.ps1 later)
es.McpPageTitle=Configurar clientes de IA (MCP)
en.McpPageTitle=Configure AI Clients (MCP)
es.McpPageSubtitle=Selecciona los clientes de IA donde Sutra registrará el servidor MCP unificado (Revit + CAD/Civil 3D + Navisworks).
en.McpPageSubtitle=Select the AI clients where Sutra should register the unified MCP server (Revit + CAD/Civil 3D + Navisworks).
es.McpPageDesc=Solo se agrega o actualiza la entrada "sutra" (si tenías "scio-revit" se migra automáticamente; tus otros servidores MCP como pyRevit, Autodesk Revit o Horizun se conservan intactos y se crea copia .bak). Los clientes detectados aparecen preseleccionados:
en.McpPageDesc=Only the "sutra" entry is added or updated (any legacy "scio-revit" entry is migrated automatically; your other MCP servers remain untouched and a .bak backup is created). Detected clients are pre-selected:
es.ModePageTitle=Modo de visibilidad de herramientas (Ahorro de tokens)
en.ModePageTitle=Tool Visibility Mode (Token Optimization)
es.ModePageSubtitle=Elige cómo Sutra expone sus 140+ herramientas (Revit, AutoCAD/Civil 3D y Navisworks) a tu asistente de IA.
en.ModePageSubtitle=Choose how Sutra exposes its 140+ tools (Revit, AutoCAD/Civil 3D, and Navisworks) to your AI assistant.
es.ModePageDesc=Cargar 140+ esquemas al iniciar un chat consume miles de tokens y reduce la precisión del modelo IA. Por eso Sutra recomienda Code Mode (puedes cambiarlo luego en %USERPROFILE%\.scio\settings.json):
en.ModePageDesc=Loading 140+ tool schemas at chat startup consumes thousands of tokens and lowers LLM accuracy. That is why Sutra recommends Code Mode (you can change it anytime in %USERPROFILE%\.scio\settings.json):
es.ModeOptCode=Code Mode (Recomendado) — 4 meta-herramientas + sandbox JS seguro. Descubre las 140+ tools bajo demanda y ahorra >85% de tokens.
en.ModeOptCode=Code Mode (Recommended) — 4 meta-tools + hardened JS sandbox. Discovers all 140+ tools on demand and saves >85% of tokens.
es.ModeOptFacade=Facade Mode — 4 herramientas directas (listar, describir, invocar, destino) sin sandbox JS. Bajo consumo de tokens.
en.ModeOptFacade=Facade Mode — 4 direct tools (list, describe, call, target) without JS sandbox. Low token footprint.
es.ModeOptFull=Full Mode — Muestra todas las 140+ herramientas directamente en el listado del cliente IA (mayor consumo de tokens iniciales).
en.ModeOptFull=Full Mode — Shows all 140+ tools directly in your AI client list (higher initial token usage).

[Files]
; Self-contained MCP server (win-x64)
Source: "{#StageDir}\server\*"; DestDir: "{app}\server"; Flags: ignoreversion recursesubdirs createallsubdirs

; Helper scripts (MCP client auto-configurator & self-diagnostic)
Source: "{#StageDir}\scripts\configure-mcp-clients.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#StageDir}\scripts\diagnose-sutra.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion skipifsourcedoesntexist

; Docs & legal notices
Source: "{#StageDir}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\README.es.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\CHANGELOG.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\PROVENANCE.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

; Per-year Revit add-in payloads staged in {tmp} and deployed only for installed Revit years
Source: "{#StageDir}\addins\2023\*"; DestDir: "{tmp}\SutraAddins\2023"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall
Source: "{#StageDir}\addins\2024\*"; DestDir: "{tmp}\SutraAddins\2024"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall
Source: "{#StageDir}\addins\2025\*"; DestDir: "{tmp}\SutraAddins\2025"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall
Source: "{#StageDir}\addins\2026\*"; DestDir: "{tmp}\SutraAddins\2026"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall
Source: "{#StageDir}\addins\2027\*"; DestDir: "{tmp}\SutraAddins\2027"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall

; Per-year AutoCAD / Civil 3D add-in payloads (Scio.Cad.dll) staged in {tmp} and deployed as SutraCad.bundle
Source: "{#StageDir}\cad-addins\2023\*"; DestDir: "{tmp}\SutraCadAddins\2023"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall
Source: "{#StageDir}\cad-addins\2024\*"; DestDir: "{tmp}\SutraCadAddins\2024"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall
Source: "{#StageDir}\cad-addins\2025\*"; DestDir: "{tmp}\SutraCadAddins\2025"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall
Source: "{#StageDir}\cad-addins\2026\*"; DestDir: "{tmp}\SutraCadAddins\2026"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall

; Per-year Navisworks Manage add-in payloads (Scio.Navisworks.dll + Newtonsoft.Json.dll) staged in {tmp} and deployed as SutraNavis.bundle
Source: "{#StageDir}\navis-addins\2024\*"; DestDir: "{tmp}\SutraNavisAddins\2024"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall
Source: "{#StageDir}\navis-addins\2025\*"; DestDir: "{tmp}\SutraNavisAddins\2025"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall
Source: "{#StageDir}\navis-addins\2026\*"; DestDir: "{tmp}\SutraNavisAddins\2026"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall
Source: "{#StageDir}\navis-addins\2027\*"; DestDir: "{tmp}\SutraNavisAddins\2027"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist deleteafterinstall

[InstallDelete]
; Clean previous server and legacy staging directories to guarantee a clean in-place upgrade
Type: filesandordirs; Name: "{app}\server"
Type: filesandordirs; Name: "{app}\server.previous"
Type: filesandordirs; Name: "{app}\server.installing"
Type: filesandordirs; Name: "{app}\plugin"
Type: files; Name: "{app}\manifest.json"
Type: files; Name: "{app}\manifest.previous.json"

[Code]
var
  InstalledYearsList: string;
  InstalledCadYearsList: string;
  InstalledNavisYearsList: string;
  ConfiguredMcpList: string;
  SelectedSchemaMode: string;
  PreviousVersion: string;
  McpClientsPage: TInputOptionWizardPage;
  CustomMcpDirPage: TInputDirWizardPage;
  SchemaModePage: TInputOptionWizardPage;
  McpClientKeys: array[0..7] of string;

function IsProcessRunning(const ImageName: string): Boolean;
var
  ResultCode: Integer;
begin
  Result := False;
  if Exec(ExpandConstant('{sys}\cmd.exe'),
          '/C tasklist /FI "IMAGENAME eq ' + ImageName + '" 2>NUL | find /I "' + ImageName + '" >NUL',
          '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Result := (ResultCode = 0);
  end;
end;

procedure StopServerProcess;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM scio-revit-mcp.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function DetectPreviousVersion(): string;
var
  Ver: string;
begin
  Result := '';
  if RegQueryStringValue(HKCU,
       'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8F7B4E21-9A3C-4D1B-B62E-5C04A1F9E204}_is1',
       'DisplayVersion', Ver) and (Ver <> '') then
  begin
    Result := 'v' + Ver;
    Exit;
  end;
  if RegQueryStringValue(HKCU,
       'Software\Microsoft\Windows\CurrentVersion\Uninstall\{D28EC3E0-E345-5166-958D-F86EABBD0EAE}_is1',
       'DisplayVersion', Ver) and (Ver <> '') then
  begin
    Result := 'SCIO v' + Ver;
    Exit;
  end;
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  if IsAdmin and (not WizardSilent) then
  begin
    if MsgBox(FmtMessage(CustomMessage('AdminWarn'), [ExpandConstant('{%USERNAME}'), ExpandConstant('{localappdata}\Programs\Scio\MCP')]), mbInformation, MB_YESNO) = IDNO then
    begin
      Result := False;
      Exit;
    end;
  end;
  PreviousVersion := DetectPreviousVersion();
  while IsProcessRunning('Revit.exe') do
  begin
    if MsgBox(CustomMessage('RevitRunning'), mbError, MB_RETRYCANCEL) = IDCANCEL then
    begin
      Result := False;
      Exit;
    end;
  end;
  while IsProcessRunning('acad.exe') do
  begin
    if MsgBox(CustomMessage('CadRunning'), mbError, MB_RETRYCANCEL) = IDCANCEL then
    begin
      Result := False;
      Exit;
    end;
  end;
  while IsProcessRunning('Roamer.exe') do
  begin
    if MsgBox(CustomMessage('NavisRunning'), mbError, MB_RETRYCANCEL) = IDCANCEL then
    begin
      Result := False;
      Exit;
    end;
  end;
  StopServerProcess;
end;

procedure RemoveMotw(const FilePath: string);
var
  ZoneStream: string;
begin
  ZoneStream := FilePath + ':Zone.Identifier';
  if FileExists(ZoneStream) then
    DeleteFile(ZoneStream);
end;

function CopyFileWithRetry(const SrcPath, DstPath: string): Boolean;
var
  Attempt: Integer;
begin
  Result := False;
  for Attempt := 1 to 3 do
  begin
    if FileCopy(SrcPath, DstPath, False) then
    begin
      RemoveMotw(DstPath);
      Result := True;
      Exit;
    end;
    Sleep(300);
  end;
end;

procedure CopyDirRecursive(const SrcDir, DstDir: string);
var
  FindRec: TFindRec;
  SrcPath, DstPath: string;
begin
  ForceDirectories(DstDir);
  if FindFirst(AddBackslash(SrcDir) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          SrcPath := AddBackslash(SrcDir) + FindRec.Name;
          DstPath := AddBackslash(DstDir) + FindRec.Name;
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
            CopyDirRecursive(SrcPath, DstPath)
          else
            if not CopyFileWithRetry(SrcPath, DstPath) then
              Log('WARNING: Failed to copy ' + SrcPath + ' -> ' + DstPath);
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function IsRevitYearInstalled(const YearStr: string): Boolean;
var
  Subkeys: TArrayOfString;
  I: Integer;
  RegRoot, InstallLoc: string;
begin
  Result := False;

  { 1. Default Program Files installation }
  if FileExists('C:\Program Files\Autodesk\Revit ' + YearStr + '\RevitAPI.dll') then
  begin
    Result := True;
    Exit;
  end;

  { 2. Any custom drive/location registered by Autodesk Revit in HKLM }
  RegRoot := 'SOFTWARE\Autodesk\Revit\' + YearStr;
  if RegGetSubkeyNames(HKLM64, RegRoot, Subkeys) then
  begin
    for I := 0 to GetArrayLength(Subkeys) - 1 do
    begin
      if RegQueryStringValue(HKLM64, RegRoot + '\' + Subkeys[I], 'InstallationLocation', InstallLoc) and
         (InstallLoc <> '') and
         FileExists(AddBackslash(InstallLoc) + 'RevitAPI.dll') then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  { 3. Autodesk Revit Addins folders created on install regardless of target drive }
  if DirExists(ExpandConstant('{commonappdata}\Autodesk\Revit\Addins\') + YearStr) or
     DirExists(ExpandConstant('{userappdata}\Autodesk\Revit\Addins\') + YearStr) then
  begin
    Result := True;
    Exit;
  end;
end;

function XmlEscape(const S: string): string;
begin
  Result := S;
  StringChangeEx(Result, '&', '&amp;', True);
  StringChangeEx(Result, '<', '&lt;', True);
  StringChangeEx(Result, '>', '&gt;', True);
  StringChangeEx(Result, '"', '&quot;', True);
  StringChangeEx(Result, '''', '&apos;', True);
end;

function SaveUtf8StringToFile(const FileName, Content: string): Boolean;
begin
  { Utf8Encode converts Unicode string to UTF-8 bytes (no BOM) so SaveStringToFile
    never falls back to the system ANSI/Windows-1252 codepage. }
  Result := SaveStringToFile(FileName, Utf8Encode(Content), False);
end;

procedure DeployRevitYear(const YearStr: string);
var
  SrcDir, AddinRoot, PayloadDir, OldManifest, ManifestPath, ManifestXml: string;
begin
  if not IsRevitYearInstalled(YearStr) then
    Exit;

  SrcDir := ExpandConstant('{tmp}\SutraAddins\') + YearStr;
  if not DirExists(SrcDir) then
    Exit;

  AddinRoot := ExpandConstant('{userappdata}\Autodesk\Revit\Addins\') + YearStr;
  ForceDirectories(AddinRoot);

  { Remove legacy manifests and old Scio payload directories so upgrades never mix versions }
  OldManifest := AddBackslash(AddinRoot) + 'Scio.addin';
  if FileExists(OldManifest) then DeleteFile(OldManifest);
  OldManifest := AddBackslash(AddinRoot) + 'Scio.addin.previous';
  if FileExists(OldManifest) then DeleteFile(OldManifest);
  ManifestPath := AddBackslash(AddinRoot) + 'ScioRevitMcp.addin';
  if FileExists(ManifestPath) then DeleteFile(ManifestPath);

  PayloadDir := AddBackslash(AddinRoot) + 'Scio';
  if DirExists(PayloadDir) then DelTree(PayloadDir, True, True, True);
  if DirExists(AddBackslash(AddinRoot) + 'Scio.previous') then
    DelTree(AddBackslash(AddinRoot) + 'Scio.previous', True, True, True);
  if DirExists(AddBackslash(AddinRoot) + 'Scio.installing') then
    DelTree(AddBackslash(AddinRoot) + 'Scio.installing', True, True, True);

  CopyDirRecursive(SrcDir, PayloadDir);

  ManifestXml :=
    '<?xml version="1.0" encoding="utf-8"?>' + #13#10 +
    '<RevitAddIns>' + #13#10 +
    '  <AddIn Type="Application">' + #13#10 +
    '    <Name>Sutra - Revit MCP (SCIO DC)</Name>' + #13#10 +
    '    <Assembly>' + XmlEscape(AddBackslash(PayloadDir) + 'Scio.Revit.Host.dll') + '</Assembly>' + #13#10 +
    '    <AddInId>8F7B4E21-9A3C-4D1B-B62E-5C04A1F9E204</AddInId>' + #13#10 +
    '    <FullClassName>Scio.Revit.Host.RevitBridgeApp</FullClassName>' + #13#10 +
    '    <VendorId>SCIO</VendorId>' + #13#10 +
    '    <VendorDescription>SCIO DC (Grupo POVA) - https://sciodc.com</VendorDescription>' + #13#10 +
    '  </AddIn>' + #13#10 +
    '</RevitAddIns>' + #13#10;

  SaveUtf8StringToFile(ManifestPath, ManifestXml);

  if InstalledYearsList <> '' then
    InstalledYearsList := InstalledYearsList + ', ';
  InstalledYearsList := InstalledYearsList + YearStr;
end;

function IsCadYearInstalled(const YearStr, SeriesId: string): Boolean;
var
  Subkeys: TArrayOfString;
  I: Integer;
  RegRoot, AcadLoc: string;
begin
  Result := False;

  { 1. Default Program Files installation }
  if FileExists('C:\Program Files\Autodesk\AutoCAD ' + YearStr + '\acdbmgd.dll') then
  begin
    Result := True;
    Exit;
  end;

  { 2. Custom drive / location registered by AutoCAD or Civil 3D in HKLM }
  RegRoot := 'SOFTWARE\Autodesk\AutoCAD\' + SeriesId;
  if RegGetSubkeyNames(HKLM64, RegRoot, Subkeys) then
  begin
    for I := 0 to GetArrayLength(Subkeys) - 1 do
    begin
      if RegQueryStringValue(HKLM64, RegRoot + '\' + Subkeys[I], 'AcadLocation', AcadLoc) and
         (AcadLoc <> '') and
         FileExists(AddBackslash(AcadLoc) + 'acdbmgd.dll') then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  { 3. User profile AutoCAD release key (covers alternate installs/verticals) }
  if RegKeyExists(HKCU, RegRoot) then
  begin
    Result := True;
    Exit;
  end;
end;

procedure DeployCadBundle;
var
  CadYears: array[0..3] of string;
  SeriesIds: array[0..3] of string;
  I: Integer;
  YearStr, SrcDll, BundleDir, DestDir, DestDll, ComponentsXml, PkgXml: string;
begin
  InstalledCadYearsList := '';
  CadYears[0] := '2023'; SeriesIds[0] := 'R24.2';
  CadYears[1] := '2024'; SeriesIds[1] := 'R24.3';
  CadYears[2] := '2025'; SeriesIds[2] := 'R25.0';
  CadYears[3] := '2026'; SeriesIds[3] := 'R25.1';

  BundleDir := ExpandConstant('{userappdata}\Autodesk\ApplicationPlugins\SutraCad.bundle');
  if DirExists(AddBackslash(BundleDir) + 'Contents') then
    DelTree(AddBackslash(BundleDir) + 'Contents', True, True, True);
  ComponentsXml := '';

  for I := 0 to 3 do
  begin
    YearStr := CadYears[I];
    SrcDll := ExpandConstant('{tmp}\SutraCadAddins\') + YearStr + '\Scio.Cad.dll';
    if IsCadYearInstalled(YearStr, SeriesIds[I]) and FileExists(SrcDll) then
    begin
      DestDir := AddBackslash(BundleDir) + 'Contents\' + YearStr;
      if DirExists(DestDir) then DelTree(DestDir, True, True, True);
      ForceDirectories(DestDir);
      DestDll := AddBackslash(DestDir) + 'Scio.Cad.dll';
      CopyFileWithRetry(SrcDll, DestDll);

      ComponentsXml := ComponentsXml +
        '  <Components Description="Sutra CAD ' + YearStr + ' (AutoCAD &amp; Civil 3D)">' + #13#10 +
        '    <RuntimeRequirements OS="Win64" Platform="AutoCAD|AutoCAD*|Civil3D" SeriesMin="' + SeriesIds[I] + '" SeriesMax="' + SeriesIds[I] + '" />' + #13#10 +
        '    <ComponentEntry AppName="SutraCad" Version="{#AppVersion}" ModuleName="./Contents/' + YearStr + '/Scio.Cad.dll" LoadOnAutoCADStartup="True" />' + #13#10 +
        '  </Components>' + #13#10;

      if InstalledCadYearsList <> '' then
        InstalledCadYearsList := InstalledCadYearsList + ', ';
      InstalledCadYearsList := InstalledCadYearsList + YearStr;
    end;
  end;

  if ComponentsXml <> '' then
  begin
    PkgXml :=
      '<?xml version="1.0" encoding="utf-8"?>' + #13#10 +
      '<ApplicationPackage SchemaVersion="1.0"' + #13#10 +
      '                    AutodeskProduct="AutoCAD"' + #13#10 +
      '                    Name="Sutra - AutoCAD &amp; Civil 3D MCP"' + #13#10 +
      '                    Description="Transactional, local-first MCP bridge for AutoCAD and Civil 3D integrated with Sutra."' + #13#10 +
      '                    AppVersion="{#AppVersion}"' + #13#10 +
      '                    Author="Marco Poma - SCIO DC"' + #13#10 +
      '                    ProductCode="{9F4C2B71-3E48-4C7A-A1F2-5D9E8A31C001}"' + #13#10 +
      '                    UpgradeCode="{9F4C2B71-3E48-4C7A-A1F2-5D9E8A31C002}">' + #13#10 +
      '  <CompanyDetails Name="SCIO DC (Grupo POVA)" Url="https://sciodc.com" />' + #13#10 +
      ComponentsXml +
      '</ApplicationPackage>' + #13#10;

    SaveUtf8StringToFile(AddBackslash(BundleDir) + 'PackageContents.xml', PkgXml);
  end;
end;

function IsNavisYearInstalled(const YearStr: string): Boolean;
var
  Subkeys: TArrayOfString;
  I: Integer;
  RegRoot, InstallLoc: string;
begin
  Result := False;

  { 1. Default Program Files installation (Manage or Simulate) }
  if FileExists('C:\Program Files\Autodesk\Navisworks Manage ' + YearStr + '\Autodesk.Navisworks.Api.dll') or
     FileExists('C:\Program Files\Autodesk\Navisworks Simulate ' + YearStr + '\Autodesk.Navisworks.Api.dll') then
  begin
    Result := True;
    Exit;
  end;

  { 2. Custom drive/location registered in HKLM (Manage or Simulate) }
  RegRoot := 'SOFTWARE\Autodesk\Navisworks Manage\' + YearStr;
  if RegGetSubkeyNames(HKLM64, RegRoot, Subkeys) then
  begin
    for I := 0 to GetArrayLength(Subkeys) - 1 do
    begin
      if RegQueryStringValue(HKLM64, RegRoot + '\' + Subkeys[I], 'Location', InstallLoc) and
         (InstallLoc <> '') and
         FileExists(AddBackslash(InstallLoc) + 'Autodesk.Navisworks.Api.dll') then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  RegRoot := 'SOFTWARE\Autodesk\Navisworks Simulate\' + YearStr;
  if RegGetSubkeyNames(HKLM64, RegRoot, Subkeys) then
  begin
    for I := 0 to GetArrayLength(Subkeys) - 1 do
    begin
      if RegQueryStringValue(HKLM64, RegRoot + '\' + Subkeys[I], 'Location', InstallLoc) and
         (InstallLoc <> '') and
         FileExists(AddBackslash(InstallLoc) + 'Autodesk.Navisworks.Api.dll') then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  { 3. AppData or ProgramData Navisworks folders (covers alternate installs) }
  if DirExists(ExpandConstant('{userappdata}\Autodesk\Navisworks Manage ') + YearStr) or
     DirExists(ExpandConstant('{commonappdata}\Autodesk\Navisworks Manage ') + YearStr) or
     DirExists(ExpandConstant('{userappdata}\Autodesk\Navisworks Simulate ') + YearStr) or
     DirExists(ExpandConstant('{commonappdata}\Autodesk\Navisworks Simulate ') + YearStr) then
  begin
    Result := True;
    Exit;
  end;
end;

procedure DeployNavisBundle;
var
  NavisYears: array[0..3] of string;
  NavisSeries: array[0..3] of string;
  I: Integer;
  YearStr, SrcDir, BundleDir, DestDir, LegacyDir, NavisComponentsXml, NavisPkgXml: string;
begin
  InstalledNavisYearsList := '';
  NavisYears[0] := '2024'; NavisSeries[0] := 'Nw21';
  NavisYears[1] := '2025'; NavisSeries[1] := 'Nw22';
  NavisYears[2] := '2026'; NavisSeries[2] := 'Nw23';
  NavisYears[3] := '2027'; NavisSeries[3] := 'Nw24';

  BundleDir := ExpandConstant('{userappdata}\Autodesk\ApplicationPlugins\SutraNavis.bundle');
  if DirExists(AddBackslash(BundleDir) + 'Contents') then
    DelTree(AddBackslash(BundleDir) + 'Contents', True, True, True);
  NavisComponentsXml := '';

  for I := 0 to 3 do
  begin
    YearStr := NavisYears[I];

    { Clean up legacy AppData\Navisworks Manage <year>\Plugins\Scio.Navisworks folder }
    LegacyDir := ExpandConstant('{userappdata}\Autodesk\Navisworks Manage ') + YearStr + '\Plugins\Scio.Navisworks';
    if DirExists(LegacyDir) then DelTree(LegacyDir, True, True, True);

    SrcDir := ExpandConstant('{tmp}\SutraNavisAddins\') + YearStr;
    if IsNavisYearInstalled(YearStr) and DirExists(SrcDir) and FileExists(AddBackslash(SrcDir) + 'Scio.Navisworks.dll') then
    begin
      DestDir := AddBackslash(BundleDir) + 'Contents\' + YearStr;
      if DirExists(DestDir) then DelTree(DestDir, True, True, True);
      CopyDirRecursive(SrcDir, DestDir);

      NavisComponentsXml := NavisComponentsXml +
        '  <Components Description="Sutra Navisworks ' + YearStr + '">' + #13#10 +
        '    <RuntimeRequirements OS="Win64" Platform="NAVMAN|NAVSIM" SeriesMin="' + NavisSeries[I] + '" SeriesMax="' + NavisSeries[I] + '" />' + #13#10 +
        '    <ComponentEntry AppName="SutraNavis" Version="{#AppVersion}" AppType="ManagedPlugin" ModuleName="./Contents/' + YearStr + '/Scio.Navisworks.dll" />' + #13#10 +
        '  </Components>' + #13#10;

      if InstalledNavisYearsList <> '' then
        InstalledNavisYearsList := InstalledNavisYearsList + ', ';
      InstalledNavisYearsList := InstalledNavisYearsList + YearStr;
    end;
  end;

  if NavisComponentsXml <> '' then
  begin
    NavisPkgXml :=
      '<?xml version="1.0" encoding="utf-8"?>' + #13#10 +
      '<ApplicationPackage SchemaVersion="1.0"' + #13#10 +
      '                    AutodeskProduct="Navisworks"' + #13#10 +
      '                    Name="Sutra - Navisworks Manage MCP"' + #13#10 +
      '                    Description="Local-first MCP bridge for Autodesk Navisworks Manage integrated with Sutra."' + #13#10 +
      '                    AppVersion="{#AppVersion}"' + #13#10 +
      '                    FriendlyVersion="{#AppVersion}"' + #13#10 +
      '                    ProductType="Application"' + #13#10 +
      '                    Author="Marco Poma - SCIO DC"' + #13#10 +
      '                    ProductCode="{9F4C2B71-3E48-4C7A-A1F2-5D9E8A31C101}"' + #13#10 +
      '                    UpgradeCode="{9F4C2B71-3E48-4C7A-A1F2-5D9E8A31C102}">' + #13#10 +
      '  <CompanyDetails Name="SCIO DC (Grupo POVA)" Url="https://sciodc.com" />' + #13#10 +
      NavisComponentsXml +
      '</ApplicationPackage>' + #13#10;

    SaveUtf8StringToFile(AddBackslash(BundleDir) + 'PackageContents.xml', NavisPkgXml);
  end;
end;

function HasClaudeMsixFolder(): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(ExpandConstant('{localappdata}\Packages\Claude_*'), FindRec) then
  begin
    try
      Result := True;
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure InitializeWizard;
begin
  McpClientsPage := CreateInputOptionPage(
    wpWelcome,
    CustomMessage('McpPageTitle'),
    CustomMessage('McpPageSubtitle'),
    CustomMessage('McpPageDesc'),
    False,
    False);

  McpClientKeys[0] := 'claude-desktop';
  McpClientKeys[1] := 'claude-code';
  McpClientKeys[2] := 'antigravity';
  McpClientKeys[3] := 'gemini-cli';
  McpClientKeys[4] := 'cursor';
  McpClientKeys[5] := 'windsurf';
  McpClientKeys[6] := 'vscode';
  McpClientKeys[7] := 'codex';

  McpClientsPage.Add('Claude Desktop (AppData / Microsoft Store)');
  McpClientsPage.Add('Claude Code (~/.claude.json)');
  McpClientsPage.Add('Antigravity (~/.gemini/config/mcp_config.json)');
  McpClientsPage.Add('Gemini CLI (~/.gemini/settings.json)');
  McpClientsPage.Add('Cursor (~/.cursor/mcp.json)');
  McpClientsPage.Add('Windsurf (~/.codeium/windsurf/mcp_config.json)');
  McpClientsPage.Add('VS Code (AppData/Code/User/mcp.json)');
  McpClientsPage.Add('Codex CLI (~/.codex/config.toml)');

  McpClientsPage.Values[0] := DirExists(ExpandConstant('{userappdata}\Claude')) or HasClaudeMsixFolder();
  McpClientsPage.Values[1] := FileExists(ExpandConstant('{%USERPROFILE}\.claude.json')) or DirExists(ExpandConstant('{%USERPROFILE}\.claude'));
  McpClientsPage.Values[2] :=
    DirExists(ExpandConstant('{%USERPROFILE}\.gemini\config')) or
    DirExists(ExpandConstant('{%USERPROFILE}\.gemini\antigravity')) or
    DirExists(ExpandConstant('{localappdata}\Programs\Antigravity'));
  McpClientsPage.Values[3] := DirExists(ExpandConstant('{%USERPROFILE}\.gemini'));
  McpClientsPage.Values[4] := DirExists(ExpandConstant('{%USERPROFILE}\.cursor'));
  McpClientsPage.Values[5] := DirExists(ExpandConstant('{%USERPROFILE}\.codeium\windsurf'));
  McpClientsPage.Values[6] := DirExists(ExpandConstant('{userappdata}\Code\User'));
  McpClientsPage.Values[7] := DirExists(ExpandConstant('{%USERPROFILE}\.codex'));

  CustomMcpDirPage := CreateInputDirPage(
    McpClientsPage.ID,
    CustomMessage('CustomMcpPageTitle'),
    CustomMessage('CustomMcpPageSubtitle'),
    CustomMessage('CustomMcpPageDesc'),
    False,
    '');
  CustomMcpDirPage.Add(CustomMessage('CustomMcpFolder1'));
  CustomMcpDirPage.Add(CustomMessage('CustomMcpFolder2'));
  CustomMcpDirPage.Values[0] := '';
  CustomMcpDirPage.Values[1] := '';

  SchemaModePage := CreateInputOptionPage(
    CustomMcpDirPage.ID,
    CustomMessage('ModePageTitle'),
    CustomMessage('ModePageSubtitle'),
    CustomMessage('ModePageDesc'),
    True,
    False);
  SchemaModePage.Add(CustomMessage('ModeOptCode'));
  SchemaModePage.Add(CustomMessage('ModeOptFacade'));
  SchemaModePage.Add(CustomMessage('ModeOptFull'));
  SchemaModePage.SelectedValueIndex := 0;
end;

function GetCustomMcpPathsArg(): string;
var
  P0, P1: string;
begin
  Result := '';
  P0 := Trim(CustomMcpDirPage.Values[0]);
  P1 := Trim(CustomMcpDirPage.Values[1]);
  if P0 <> '' then Result := P0;
  if P1 <> '' then
  begin
    if Result <> '' then Result := Result + ';';
    Result := Result + P1;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  I: Integer;
  AnySelected: Boolean;
begin
  Result := True;
  if (CurPageID = CustomMcpDirPage.ID) and (not WizardSilent) then
  begin
    AnySelected := (GetCustomMcpPathsArg() <> '');
    for I := 0 to 7 do
      if McpClientsPage.Values[I] then AnySelected := True;
    if not AnySelected then
    begin
      if MsgBox(CustomMessage('NoMcpSelectedWarn'), mbConfirmation, MB_YESNO) = IDNO then
        Result := False;
    end;
  end;
end;

function GetSelectedSchemaMode(): string;
begin
  if SchemaModePage.SelectedValueIndex = 1 then
    Result := 'facade'
  else if SchemaModePage.SelectedValueIndex = 2 then
    Result := 'full'
  else
    Result := 'codemode';
end;

procedure ConfigureSelectedMcpClients;
var
  I, ResultCode: Integer;
  SelectedCsv, CustomPaths, ScriptPath, ServerExe, SummaryPath, NativeParams, PsParams: string;
  SummaryBytes: AnsiString;
begin
  ConfiguredMcpList := '';
  SelectedSchemaMode := GetSelectedSchemaMode();
  ServerExe := ExpandConstant('{app}\server\scio-revit-mcp.exe');
  RemoveMotw(ServerExe);
  ScriptPath := ExpandConstant('{app}\scripts\configure-mcp-clients.ps1');
  SummaryPath := ExpandConstant('{tmp}\sutra-mcp-configured.txt');
  if FileExists(SummaryPath) then DeleteFile(SummaryPath);

  SelectedCsv := '';
  for I := 0 to 7 do
  begin
    if McpClientsPage.Values[I] then
    begin
      if SelectedCsv <> '' then SelectedCsv := SelectedCsv + ',';
      SelectedCsv := SelectedCsv + McpClientKeys[I];
    end;
  end;
  CustomPaths := GetCustomMcpPathsArg();

  if (SelectedCsv = '') and (CustomPaths = '') then
  begin
    if WizardSilent then
    begin
      NativeParams := '--configure-clients --server-exe "' + ServerExe + '" --auto-detect --schema-mode ' + SelectedSchemaMode + ' --summary-file "' + SummaryPath + '"';
      PsParams := '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptPath + '" -ServerExe "' + ServerExe + '" -AutoDetect -SchemaMode ' + SelectedSchemaMode + ' -ForceSchemaMode -SummaryFile "' + SummaryPath + '"';
    end
    else
      Exit;
  end
  else
  begin
    NativeParams := '--configure-clients --server-exe "' + ServerExe + '" --schema-mode ' + SelectedSchemaMode + ' --summary-file "' + SummaryPath + '"';
    PsParams := '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptPath + '" -ServerExe "' + ServerExe + '" -SchemaMode ' + SelectedSchemaMode + ' -ForceSchemaMode -SummaryFile "' + SummaryPath + '"';
    if SelectedCsv <> '' then
    begin
      NativeParams := NativeParams + ' --clients "' + SelectedCsv + '"';
      PsParams := PsParams + ' -Clients "' + SelectedCsv + '"';
    end;
    if CustomPaths <> '' then
    begin
      NativeParams := NativeParams + ' --custom-config "' + CustomPaths + '"';
      PsParams := PsParams + ' -CustomConfigs "' + CustomPaths + '"';
    end;
  end;

  { Primary: native C# configurator (immune to PowerShell GPO Restricted/AllSigned) }
  ResultCode := -1;
  if FileExists(ServerExe) then
  begin
    if not Exec(ServerExe, NativeParams, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      ResultCode := -1;
  end;

  { Fallback: PowerShell script if Smart App Control or AV blocked running scio-revit-mcp.exe during setup }
  if (ResultCode <> 0) and FileExists(ScriptPath) then
  begin
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), PsParams, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      ResultCode := -1;
  end;

  if FileExists(SummaryPath) and LoadStringFromFile(SummaryPath, SummaryBytes) then
    ConfiguredMcpList := Trim(string(SummaryBytes));

  if (ConfiguredMcpList = '') and (ResultCode <> 0) then
    ConfiguredMcpList := 'error (code ' + IntToStr(ResultCode) + ') — run scripts\configure-mcp-clients.ps1';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Years: array[0..4] of string;
  I: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    InstalledYearsList := '';
    Years[0] := '2023';
    Years[1] := '2024';
    Years[2] := '2025';
    Years[3] := '2026';
    Years[4] := '2027';
    for I := 0 to 4 do
      DeployRevitYear(Years[I]);

    DeployCadBundle;
    DeployNavisBundle;

    ConfigureSelectedMcpClients;

    SaveStringToFile(ExpandConstant('{app}\version.txt'), '{#AppVersion}' + #13#10, False);
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  ServerExe, YearsDisplay, CadYearsDisplay, NavisYearsDisplay, McpDisplay: string;
begin
  if CurPageID = wpFinished then
  begin
    ServerExe := ExpandConstant('{app}\server\scio-revit-mcp.exe');
    if InstalledYearsList = '' then
      YearsDisplay := CustomMessage('NoRevitFound')
    else
      YearsDisplay := InstalledYearsList;

    if InstalledCadYearsList = '' then
      CadYearsDisplay := CustomMessage('NoCadFound')
    else
      CadYearsDisplay := InstalledCadYearsList;

    if InstalledNavisYearsList = '' then
      NavisYearsDisplay := CustomMessage('NoNavisFound')
    else
      NavisYearsDisplay := InstalledNavisYearsList;

    if ConfiguredMcpList = '' then
      McpDisplay := CustomMessage('NoMcpConfigured')
    else
      McpDisplay := ConfiguredMcpList;

    if PreviousVersion <> '' then
      WizardForm.FinishedLabel.Caption :=
        FmtMessage(CustomMessage('FinishedUpgrade'), [PreviousVersion, '{#AppVersion}', ServerExe, YearsDisplay, CadYearsDisplay, NavisYearsDisplay, McpDisplay, SelectedSchemaMode, ExpandConstant('{%USERNAME}')])
    else
      WizardForm.FinishedLabel.Caption :=
        FmtMessage(CustomMessage('FinishedInstall'), ['{#AppVersion}', ServerExe, YearsDisplay, CadYearsDisplay, NavisYearsDisplay, McpDisplay, SelectedSchemaMode, ExpandConstant('{%USERNAME}')]);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Years: array[0..4] of string;
  NavisYears: array[0..3] of string;
  I: Integer;
  AddinRoot, PayloadDir, ManifestPath, CadBundleDir, NavisBundleDir, NavisPluginDir: string;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopServerProcess;
    Years[0] := '2023';
    Years[1] := '2024';
    Years[2] := '2025';
    Years[3] := '2026';
    Years[4] := '2027';
    for I := 0 to 4 do
    begin
      AddinRoot := ExpandConstant('{userappdata}\Autodesk\Revit\Addins\') + Years[I];
      ManifestPath := AddBackslash(AddinRoot) + 'ScioRevitMcp.addin';
      if FileExists(ManifestPath) then DeleteFile(ManifestPath);
      PayloadDir := AddBackslash(AddinRoot) + 'Scio';
      if DirExists(PayloadDir) then DelTree(PayloadDir, True, True, True);
    end;
    CadBundleDir := ExpandConstant('{userappdata}\Autodesk\ApplicationPlugins\SutraCad.bundle');
    if DirExists(CadBundleDir) then DelTree(CadBundleDir, True, True, True);
    NavisBundleDir := ExpandConstant('{userappdata}\Autodesk\ApplicationPlugins\SutraNavis.bundle');
    if DirExists(NavisBundleDir) then DelTree(NavisBundleDir, True, True, True);
    NavisYears[0] := '2024';
    NavisYears[1] := '2025';
    NavisYears[2] := '2026';
    NavisYears[3] := '2027';
    for I := 0 to 3 do
    begin
      NavisPluginDir := ExpandConstant('{userappdata}\Autodesk\Navisworks Manage ') + NavisYears[I] + '\Plugins\Scio.Navisworks';
      if DirExists(NavisPluginDir) then DelTree(NavisPluginDir, True, True, True);
    end;
  end;
end;
