<#
.SYNOPSIS
    Batch-exports Navisworks (.nwc / .nwf) files to SYNCHRO 4D Pro (.spx) one by one,
    restarting Roamer.exe between files to prevent RAM exhaustion and hangs.

.DESCRIPTION
    Designed for Autodesk Navisworks Manage 2026 / 2027 with the Bentley SYNCHRO Plugin
    for Navisworks installed (syn_plugin.dll). Uses built-in .NET Windows UI Automation
    (zero external dependencies) to trigger "Export to SYNCHRO" per file, monitor .spx
    completion, enforce per-file timeouts, and close Navisworks cleanly after each export.

.EXAMPLE
    # Dry-run to preview files and detected Navisworks/SYNCHRO installation
    powershell -ExecutionPolicy Bypass -File .\scripts\export-navis-to-synchro.ps1 `
        -InputPath "D:\Proyectos\NWC" -OutputDir "D:\Proyectos\SPX" -DryRun

.EXAMPLE
    # Export all .nwc files in a folder using Navisworks 2026 (skipping up-to-date .spx)
    powershell -ExecutionPolicy Bypass -File .\scripts\export-navis-to-synchro.ps1 `
        -InputPath "D:\Proyectos\NWC" -OutputDir "D:\Proyectos\SPX" -NavisYear 2026 -SkipExisting

.EXAMPLE
    # Inspect ribbon Automation Names/IDs on an already-open Navisworks window
    powershell -ExecutionPolicy Bypass -File .\scripts\export-navis-to-synchro.ps1 -InspectUi
#>
[CmdletBinding()]
param(
    [string]$InputPath,
    [string]$OutputDir,

    [ValidateSet("Auto", "2026", "2027")]
    [string]$NavisYear = "Auto",

    [string]$Filter = "*.nwc",
    [switch]$Recurse,
    [switch]$SkipExisting,
    [switch]$DryRun,
    [switch]$SkipPluginCheck,
    [switch]$InspectUi,
    [switch]$UseActiveSession,

    [int]$LoadWaitSeconds = 120,
    [int]$TimeoutMinutes = 30,
    [int]$StableSeconds = 10,

    [string[]]$TabAutomationIds = @("RoamerGUI_AddIns_Export_1", "RoamerGUI_AddIns_Export_2"),
    [string[]]$TabNames = @("Export add-ins 1", "Export add-ins", "Add-Ins", "Complementos", "SYNCHRO"),
    [string[]]$ButtonAutomationIds = @("syn_plugin.CSynchroPlugin.SYN4"),
    [string[]]$ButtonPatterns = @("Export Synchro", "Export to SYNCHRO", "Exportar a SYNCHRO", "Export SPX")
)

$ErrorActionPreference = "Stop"

# Load .NET Windows UI Automation assemblies (built into Windows / .NET Framework)
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms

if (-not ("SutraWin32Input" -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class SutraWin32Input {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP   = 0x0004;

    public static void ClickAt(int x, int y) {
        SetCursorPos(x, y);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(40);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }
}
"@
}

function Resolve-NavisworksInstall {
    param(
        [string]$RequestedYear,
        [bool]$AllowMissingPlugin
    )

    $candidates = if ($RequestedYear -eq "Auto") { @("2027", "2026") } else { @($RequestedYear) }
    $fallback = $null

    foreach ($yr in $candidates) {
        $dir = "C:\Program Files\Autodesk\Navisworks Manage $yr"
        $exe = Join-Path $dir "Roamer.exe"
        if (-not (Test-Path -LiteralPath $exe)) {
            continue
        }

        $pluginDll = Join-Path $dir "Plugins\syn_plugin\syn_plugin.dll"
        $hasPlugin = Test-Path -LiteralPath $pluginDll

        $info = [pscustomobject]@{
            Year      = $yr
            Dir       = $dir
            RoamerExe = $exe
            PluginDll = $pluginDll
            HasPlugin = $hasPlugin
        }

        if ($hasPlugin) {
            return $info
        }
        if ($null -eq $fallback) {
            $fallback = $info
        }
    }

    if ($null -ne $fallback) {
        if ($AllowMissingPlugin) {
            Write-Warning "Navisworks $($fallback.Year) encontrado, pero no se detecto syn_plugin.dll en $($fallback.PluginDll)."
            return $fallback
        }
        throw ("Navisworks Manage $($fallback.Year) esta instalado, pero el plugin de SYNCHRO no se encuentra en '$($fallback.PluginDll)'. " +
               "Instala el SYNCHRO Plugin for Navisworks para $($fallback.Year) o usa -NavisYear 2026 (o -SkipPluginCheck si esta en otra ruta).")
    }

    throw "No se encontro Navisworks Manage 2026 ni 2027 en 'C:\Program Files\Autodesk\'."
}

function Find-Descendants {
    param(
        [System.Windows.Automation.AutomationElement]$Root,
        [System.Windows.Automation.ControlType]$ControlType = $null
    )
    if ($null -eq $Root) { return @() }
    $cond = if ($null -ne $ControlType) {
        New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            $ControlType
        )
    } else {
        [System.Windows.Automation.Condition]::TrueCondition
    }
    try {
        return $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
    } catch {
        return @()
    }
}

function Try-InvokeOrSelect {
    param([System.Windows.Automation.AutomationElement]$Element)
    if ($null -eq $Element) { return $false }

    $pattern = $null
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
        ([System.Windows.Automation.InvokePattern]$pattern).Invoke()
        return $true
    }
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) {
        ([System.Windows.Automation.SelectionItemPattern]$pattern).Select()
        return $true
    }
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$pattern)) {
        ([System.Windows.Automation.ExpandCollapsePattern]$pattern).Expand()
        return $true
    }
    return $false
}

function Find-RibbonPane {
    param([System.Windows.Automation.AutomationElement]$Root)
    if ($null -eq $Root) { return $null }
    # Navisworks hosts the WPF Ribbon inside one of its direct child WinForms panes
    # (NOT AdImpApplicationFrame, and avoiding the MDI/Selection Tree pane keeps lookup instant).
    $children = $Root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
    for ($i = $children.Count - 1; $i -ge 0; $i--) {
        $c = $children[$i]
        if ($c.Current.ClassName -eq "AdImpApplicationFrame") { continue }
        # Check if this pane contains ID_TabHome or RoamerGUI_AddIns_Export_1
        $homeCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty,
            "ID_TabHome"
        )
        $hit = $c.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $homeCond)
        if ($null -ne $hit) {
            return $c
        }
    }
    return $Root
}

function Find-ByAutomationId {
    param(
        [System.Windows.Automation.AutomationElement]$Root,
        [string]$AutomationId
    )
    if ($null -eq $Root -or [string]::IsNullOrWhiteSpace($AutomationId)) { return $null }
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty,
        $AutomationId
    )
    return $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Inspect-OpenNavisworksUi {
    $procs = Get-Process -Name "Roamer" -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 }
    if (-not $procs) {
        throw "No hay ninguna instancia abierta de Navisworks (Roamer.exe) para inspeccionar."
    }

    $proc = $procs | Select-Object -First 1
    Write-Host "Inspeccionando ventana: $($proc.MainWindowTitle) (PID=$($proc.Id))" -ForegroundColor Cyan
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    $ribbon = Find-RibbonPane -Root $root

    Write-Host "`n--- Botones de Ribbon (Tabs y SYNCHRO) ---" -ForegroundColor Yellow
    foreach ($btn in (Find-Descendants -Root $ribbon -ControlType ([System.Windows.Automation.ControlType]::Button))) {
        try {
            $n = ($btn.Current.Name -replace "`r?`n", " ").Trim()
            $aid = $btn.Current.AutomationId
            if ($aid -match "^ID_Tab|AddIns|syn_plugin|SYN4" -or $n -match "synchro|export add-in|complemento") {
                Write-Host ("  Button: Name='{0}' | AutomationId='{1}'" -f $n, $aid)
            }
        } catch {}
    }
}

function Test-FileUnlocked {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    try {
        $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::None)
        $fs.Close()
        return $true
    } catch {
        return $false
    }
}

function Wait-ForWindowReady {
    param(
        [System.Diagnostics.Process]$Process,
        [string]$ExpectedTitleFragment,
        [int]$MaxSeconds
    )
    $deadline = (Get-Date).AddSeconds($MaxSeconds)
    while ((Get-Date) -lt $deadline) {
        if ($Process.HasExited) {
            throw "Navisworks se cerro inesperadamente durante la carga (ExitCode=$($Process.ExitCode))."
        }
        $Process.Refresh()
        if ($Process.MainWindowHandle -ne [IntPtr]::Zero) {
            $title = $Process.MainWindowTitle
            if (-not [string]::IsNullOrWhiteSpace($title) -and
                ($title -like "*$ExpectedTitleFragment*" -or $title -like "*Navisworks*")) {
                try { $null = $Process.WaitForInputIdle(3000) } catch {}
                if ($title -like "*$ExpectedTitleFragment*") {
                    Start-Sleep -Seconds 3
                    return [System.Windows.Automation.AutomationElement]::FromHandle($Process.MainWindowHandle)
                }
            }
        }
        Start-Sleep -Seconds 1
    }

    $Process.Refresh()
    if ($Process.MainWindowHandle -ne [IntPtr]::Zero) {
        return [System.Windows.Automation.AutomationElement]::FromHandle($Process.MainWindowHandle)
    }
    throw "Tiempo agotado ($MaxSeconds s) esperando a que Navisworks cargue el archivo."
}

function Click-ElementRect {
    param([System.Windows.Automation.AutomationElement]$Element)
    if ($null -eq $Element) { return $false }
    try {
        $rect = $Element.Current.BoundingRectangle
        if ($rect.IsEmpty -or $rect.Width -le 0 -or $rect.Height -le 0) { return $false }
        $cx = [int]($rect.Left + ($rect.Width / 2))
        $cy = [int]($rect.Top + ($rect.Height / 2))
        [SutraWin32Input]::ClickAt($cx, $cy)
        return $true
    } catch {
        return $false
    }
}

function Invoke-ElementAsync {
    param(
        [System.Windows.Automation.AutomationElement]$Element,
        [IntPtr]$MainHwnd = [IntPtr]::Zero
    )
    if ($null -eq $Element) { return $false }
    $pattern = $null
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
        $inv = [System.Windows.Automation.InvokePattern]$pattern
        $null = [System.Threading.Tasks.Task]::Run([Action]{
            try { $inv.Invoke() } catch {}
        })
        return $true
    }
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) {
        ([System.Windows.Automation.SelectionItemPattern]$pattern).Select()
        return $true
    }
    if ($MainHwnd -ne [IntPtr]::Zero) {
        [SutraWin32Input]::ShowWindow($MainHwnd, 9) | Out-Null
        [SutraWin32Input]::SetForegroundWindow($MainHwnd) | Out-Null
        Start-Sleep -Milliseconds 150
    }
    return (Click-ElementRect -Element $Element)
}

function Click-SynchroExportButton {
    param(
        [System.Windows.Automation.AutomationElement]$Root,
        [IntPtr]$MainHwnd,
        [string[]]$TabIds,
        [string[]]$Tabs,
        [string[]]$ButtonIds,
        [string[]]$Buttons
    )

    Write-Host "  [1/4] Localizando Ribbon de Navisworks..." -ForegroundColor DarkGray
    $ribbon = Find-RibbonPane -Root $Root

    # 1. Fast path: if the SYNCHRO export button is already visible, invoke asynchronously by AutomationId
    foreach ($bId in $ButtonIds) {
        $btn = Find-ByAutomationId -Root $ribbon -AutomationId $bId
        if ($null -ne $btn -and -not $btn.Current.BoundingRectangle.IsEmpty) {
            if (Invoke-ElementAsync -Element $btn -MainHwnd $MainHwnd) {
                return (($btn.Current.Name -replace "`r?`n", " ").Trim() + " [$bId]")
            }
        }
    }

    # 2. Select the "Export add-ins 1" ribbon tab by AutomationId first, then by Name
    Write-Host "  [2/4] Activando pestana Export add-ins..." -ForegroundColor DarkGray
    $tabActivated = $false
    foreach ($tId in $TabIds) {
        $tabBtn = Find-ByAutomationId -Root $ribbon -AutomationId $tId
        if ($null -ne $tabBtn) {
            if ((Try-InvokeOrSelect -Element $tabBtn) -or (Invoke-ElementAsync -Element $tabBtn -MainHwnd $MainHwnd)) {
                $tabActivated = $true
                Start-Sleep -Milliseconds 800
                break
            }
        }
    }

    if (-not $tabActivated) {
        $allBtns = Find-Descendants -Root $ribbon -ControlType ([System.Windows.Automation.ControlType]::Button)
        foreach ($tabName in $Tabs) {
            foreach ($tb in $allBtns) {
                $n = ($tb.Current.Name -replace "`r?`n", " ").Trim()
                if ($n -eq $tabName -or $n -like "*$tabName*") {
                    if ((Try-InvokeOrSelect -Element $tb) -or (Invoke-ElementAsync -Element $tb -MainHwnd $MainHwnd)) {
                        $tabActivated = $true
                        Start-Sleep -Milliseconds 800
                        break
                    }
                }
            }
            if ($tabActivated) { break }
        }
    }

    # 3. Now find and invoke the SYNCHRO export button asynchronously by AutomationId or Name pattern
    foreach ($bId in $ButtonIds) {
        $btn = Find-ByAutomationId -Root $ribbon -AutomationId $bId
        if ($null -ne $btn -and (Invoke-ElementAsync -Element $btn -MainHwnd $MainHwnd)) {
            return (($btn.Current.Name -replace "`r?`n", " ").Trim() + " [$bId]")
        }
    }

    $btnCandidates = Find-Descendants -Root $ribbon -ControlType ([System.Windows.Automation.ControlType]::Button)
    foreach ($pattern in $Buttons) {
        foreach ($btn in $btnCandidates) {
            $bName = ($btn.Current.Name -replace "`r?`n", " ").Trim()
            $bId = $btn.Current.AutomationId
            if ($bName -like "*$pattern*" -or $bId -like "*CSynchroPlugin*") {
                if (Invoke-ElementAsync -Element $btn -MainHwnd $MainHwnd) {
                    return "$bName [$bId]"
                }
            }
        }
    }

    throw ("No se encontro el boton de exportacion SYNCHRO en el ribbon. " +
           "Ejecuta el script con -InspectUi mientras Navisworks esta abierto para ver el nombre exacto del boton.")
}

function Get-ProcessDialogWindows {
    param(
        [System.Windows.Automation.AutomationElement]$Root,
        [int]$ProcessId
    )
    $list = New-Object System.Collections.Generic.List[System.Windows.Automation.AutomationElement]
    $winCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Window
    )
    try {
        foreach ($w in $Root.FindAll([System.Windows.Automation.TreeScope]::Children, $winCond)) {
            $list.Add($w)
        }
    } catch {}
    try {
        $desk = [System.Windows.Automation.AutomationElement]::RootElement
        $pidCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ProcessIdProperty,
            $ProcessId
        )
        foreach ($w in $desk.FindAll([System.Windows.Automation.TreeScope]::Children, $pidCond)) {
            if ($w.Current.NativeWindowHandle -ne $Root.Current.NativeWindowHandle) {
                $list.Add($w)
            }
        }
    } catch {}
    return $list
}

function Wait-ForSynchroExport {
    param(
        [System.Diagnostics.Process]$Process,
        [System.Windows.Automation.AutomationElement]$Root,
        [string]$SourceDir,
        [string]$BaseName,
        [string]$OutputFilePath,
        [datetime]$StartedAtUtc,
        [int]$TimeoutMinutes,
        [int]$StableSeconds
    )

    Write-Host "  [3/4] Monitoreando exportacion SYNCHRO (auto-guardado o dialogo Save As)..." -ForegroundColor DarkGray
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    $sawWorking = $false
    $handledSaveDialog = $false
    $detectedSpx = $null
    $lastSize = -1L
    $stableSince = $null

    while ((Get-Date) -lt $deadline) {
        if ($Process.HasExited) {
            break
        }

        $windows = Get-ProcessDialogWindows -Root $Root -ProcessId $Process.Id
        $workingOpen = $false

        foreach ($win in $windows) {
            $wName = $win.Current.Name
            $wClass = $win.Current.ClassName

            if ($wName -match "Working|Exporting|Progress|Procesando") {
                $workingOpen = $true
                if (-not $sawWorking) {
                    Write-Host "  SYNCHRO exportando geometria ('$wName')..." -ForegroundColor DarkGray
                    $sawWorking = $true
                }
                continue
            }

            # If a Save As dialog appears (when prompt-for-filename is enabled in SYNCHRO settings)
            if (-not $handledSaveDialog) {
                $edits = Find-Descendants -Root $win -ControlType ([System.Windows.Automation.ControlType]::Edit)
                $buttons = Find-Descendants -Root $win -ControlType ([System.Windows.Automation.ControlType]::Button)
                $saveBtn = $null
                foreach ($b in $buttons) {
                    if ($b.Current.Name -match "^(Save|Guardar|Export|Exportar)$") {
                        $saveBtn = $b
                        break
                    }
                }
                if ($edits.Count -gt 0 -and $null -ne $saveBtn) {
                    Write-Host "  Dialogo Save As detectado: '$wName' -> escribiendo ruta..." -ForegroundColor DarkCyan
                    $targetEdit = $edits | Where-Object { $_.Current.Name -match "File name|Nombre" -or $_.Current.AutomationId -eq "1001" } | Select-Object -First 1
                    if ($null -eq $targetEdit) { $targetEdit = $edits | Select-Object -First 1 }
                    $vp = $null
                    if ($targetEdit.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$vp)) {
                        ([System.Windows.Automation.ValuePattern]$vp).SetValue($OutputFilePath)
                    } else {
                        $targetEdit.SetFocus()
                        [System.Windows.Forms.SendKeys]::SendWait("^a")
                        [System.Windows.Forms.SendKeys]::SendWait($OutputFilePath)
                    }
                    Start-Sleep -Milliseconds 300
                    $null = Invoke-ElementAsync -Element $saveBtn
                    $handledSaveDialog = $true
                    $detectedSpx = $OutputFilePath
                    Start-Sleep -Seconds 1
                    continue
                }
            }

            # Auto-dismiss completion/confirmation popups ("Export complete", "OK", "Yes")
            $popupBtns = Find-Descendants -Root $win -ControlType ([System.Windows.Automation.ControlType]::Button)
            foreach ($pb in $popupBtns) {
                if ($pb.Current.Name -match "^(OK|Aceptar|Yes|S[ií]|Close|Cerrar)$" -and $wClass -eq "#32770") {
                    Write-Host "  Cerrando dialogo SYNCHRO: '$wName' -> '$($pb.Current.Name)'" -ForegroundColor DarkCyan
                    $null = Invoke-ElementAsync -Element $pb
                    Start-Sleep -Milliseconds 500
                    break
                }
            }
        }

        # Check target output path OR silent auto-saved .spx in source directory
        $candidate = $null
        if (Test-Path -LiteralPath $OutputFilePath) {
            $fi = Get-Item -LiteralPath $OutputFilePath
            if ($fi.LastWriteTimeUtc -ge $StartedAtUtc.AddSeconds(-2) -and $fi.Length -gt 0) {
                $candidate = $fi
            }
        }
        if ($null -eq $candidate -and -not [string]::IsNullOrWhiteSpace($SourceDir) -and (Test-Path -LiteralPath $SourceDir)) {
            $candidate = Get-ChildItem -LiteralPath $SourceDir -Filter "*.spx" -File -ErrorAction SilentlyContinue |
                Where-Object { $_.LastWriteTimeUtc -ge $StartedAtUtc.AddSeconds(-2) -and $_.Length -gt 0 } |
                Sort-Object LastWriteTimeUtc -Descending |
                Select-Object -First 1
        }

        if ($null -ne $candidate) {
            $detectedSpx = $candidate.FullName
            $len = $candidate.Length
            if (-not $workingOpen -and $len -gt 0 -and $len -eq $lastSize -and (Test-FileUnlocked -Path $detectedSpx)) {
                if ($null -eq $stableSince) {
                    $stableSince = Get-Date
                } elseif (((Get-Date) - $stableSince).TotalSeconds -ge $StableSeconds) {
                    # Move/copy silent auto-saved SPX into requested OutputFilePath if different
                    if (-not [string]::Equals($detectedSpx, $OutputFilePath, [System.StringComparison]::OrdinalIgnoreCase)) {
                        Write-Host "  [4/4] Moviendo SPX generado ($detectedSpx) -> $OutputFilePath" -ForegroundColor DarkCyan
                        Move-Item -LiteralPath $detectedSpx -Destination $OutputFilePath -Force
                        return (Get-Item -LiteralPath $OutputFilePath).Length
                    }
                    return $len
                }
            } else {
                $lastSize = $len
                $stableSince = $null
            }
        }

        Start-Sleep -Seconds 2
    }

    throw "Timeout de $TimeoutMinutes min esperando finalizacion de exportacion .spx."
}

function Close-NavisworksCleanly {
    param([System.Diagnostics.Process]$Process)
    if ($null -eq $Process -or $Process.HasExited) { return }
    try {
        $null = $Process.CloseMainWindow()
        if (-not $Process.WaitForExit(10000)) {
            $Process.Kill()
            $null = $Process.WaitForExit(5000)
        }
    } catch {
        try { $Process.Kill() } catch {}
    }
}

# --- Entry point ---

if ($InspectUi) {
    Inspect-OpenNavisworksUi
    exit 0
}

if ($UseActiveSession) {
    if ([string]::IsNullOrWhiteSpace($OutputDir)) {
        throw "Con -UseActiveSession debes especificar -OutputDir (carpeta donde guardar el .spx)."
    }
    $proc = Get-Process -Name "Roamer" -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if ($null -eq $proc) {
        throw "No hay ninguna instancia abierta de Navisworks (Roamer.exe)."
    }
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
    $baseName = ($proc.MainWindowTitle -split " - Autodesk Navisworks")[0].Trim()
    $baseName = [System.IO.Path]::GetFileNameWithoutExtension($baseName)
    if ([string]::IsNullOrWhiteSpace($baseName)) { $baseName = "NavisworksExport" }
    $outFile = Join-Path $OutputDir ($baseName + ".spx")

    Write-Host "[ACTIVE SESSION] $($proc.MainWindowTitle) -> $outFile" -ForegroundColor Yellow
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $startedUtc = [DateTime]::UtcNow
    $sourceDir = if (-not [string]::IsNullOrWhiteSpace($InputPath) -and (Test-Path -LiteralPath $InputPath)) {
        if ((Get-Item -LiteralPath $InputPath).PSIsContainer) { $InputPath } else { Split-Path -Parent $InputPath }
    } else {
        Join-Path $env:USERPROFILE "Downloads"
    }
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    $clickedBtn = Click-SynchroExportButton -Root $root -MainHwnd $proc.MainWindowHandle -TabIds $TabAutomationIds -Tabs $TabNames -ButtonIds $ButtonAutomationIds -Buttons $ButtonPatterns
    Write-Host "  Boton activado: $clickedBtn" -ForegroundColor DarkCyan
    $bytes = Wait-ForSynchroExport -Process $proc -Root $root -SourceDir $sourceDir -BaseName $baseName -OutputFilePath $outFile -StartedAtUtc $startedUtc -TimeoutMinutes $TimeoutMinutes -StableSeconds $StableSeconds
    $sw.Stop()
    Write-Host "[OK] Exportado -> $outFile ($([math]::Round($bytes / 1MB, 2)) MB en $([math]::Round($sw.Elapsed.TotalSeconds, 1)) s)" -ForegroundColor Green
    exit 0
}

if ([string]::IsNullOrWhiteSpace($InputPath) -or [string]::IsNullOrWhiteSpace($OutputDir)) {
    throw "Debes especificar -InputPath y -OutputDir (o usar -InspectUi)."
}
if (-not (Test-Path -LiteralPath $InputPath)) {
    throw "No existe la ruta de entrada: $InputPath"
}

$navis = Resolve-NavisworksInstall -RequestedYear $NavisYear -AllowMissingPlugin:$SkipPluginCheck

# Collect input files
$item = Get-Item -LiteralPath $InputPath
$files = if ($item.PSIsContainer) {
    if ($Recurse) {
        Get-ChildItem -LiteralPath $InputPath -Filter $Filter -File -Recurse | Sort-Object FullName
    } else {
        Get-ChildItem -LiteralPath $InputPath -Filter $Filter -File | Sort-Object FullName
    }
} else {
    @($item)
}

if (-not $files -or $files.Count -eq 0) {
    Write-Warning "No se encontraron archivos que coincidan con '$Filter' en '$InputPath'."
    exit 0
}

Write-Host "Navisworks: $($navis.Year) ($($navis.RoamerExe))" -ForegroundColor Cyan
Write-Host "SYNCHRO Plugin: $(if ($navis.HasPlugin) { 'OK (' + $navis.PluginDll + ')' } else { 'NO DETECTADO' })" -ForegroundColor $(if ($navis.HasPlugin) { 'Green' } else { 'Yellow' })
Write-Host "Archivos a procesar: $($files.Count)" -ForegroundColor Cyan

if ($DryRun) {
    foreach ($f in $files) {
        $outFile = Join-Path $OutputDir ($f.BaseName + ".spx")
        $skip = $SkipExisting -and (Test-Path -LiteralPath $outFile) -and ((Get-Item -LiteralPath $outFile).LastWriteTimeUtc -ge $f.LastWriteTimeUtc)
        $tag = if ($skip) { "[SKIP]" } else { "[EXPORT]" }
        Write-Host ("  {0} {1} -> {2}" -f $tag, $f.FullName, $outFile)
    }
    exit 0
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$results = New-Object System.Collections.Generic.List[object]

foreach ($f in $files) {
    $outFile = Join-Path $OutputDir ($f.BaseName + ".spx")
    $sw = [System.Diagnostics.Stopwatch]::StartNew()

    if ($SkipExisting -and (Test-Path -LiteralPath $outFile)) {
        $outItem = Get-Item -LiteralPath $outFile
        if ($outItem.Length -gt 0 -and $outItem.LastWriteTimeUtc -ge $f.LastWriteTimeUtc) {
            Write-Host "[SKIP] $($f.Name) (SPX actualizado)" -ForegroundColor DarkGray
            $results.Add([pscustomobject]@{
                input_file  = $f.FullName
                output_file = $outFile
                status      = "skipped"
                size_mb     = [math]::Round($outItem.Length / 1MB, 2)
                elapsed_s   = 0
                error       = ""
            })
            continue
        }
    }

    Write-Host "`n[START] $($f.Name) -> $outFile" -ForegroundColor Yellow
    $proc = $null
    try {
        # Start a fresh Roamer.exe per file so RAM is 100% reclaimed between exports
        $startedUtc = [DateTime]::UtcNow
        $proc = Start-Process -FilePath $navis.RoamerExe -ArgumentList @("`"$($f.FullName)`"") -PassThru
        $root = Wait-ForWindowReady -Process $proc -ExpectedTitleFragment $f.BaseName -MaxSeconds $LoadWaitSeconds
        $clickedBtn = Click-SynchroExportButton -Root $root -MainHwnd $proc.MainWindowHandle -TabIds $TabAutomationIds -Tabs $TabNames -ButtonIds $ButtonAutomationIds -Buttons $ButtonPatterns
        Write-Host "  Boton activado: $clickedBtn" -ForegroundColor DarkCyan
        $bytes = Wait-ForSynchroExport -Process $proc -Root $root -SourceDir $f.DirectoryName -BaseName $f.BaseName -OutputFilePath $outFile -StartedAtUtc $startedUtc -TimeoutMinutes $TimeoutMinutes -StableSeconds $StableSeconds
        $sw.Stop()

        $mb = [math]::Round($bytes / 1MB, 2)
        Write-Host "[OK] $($f.Name) -> $mb MB en $([math]::Round($sw.Elapsed.TotalSeconds, 1)) s" -ForegroundColor Green
        $results.Add([pscustomobject]@{
            input_file  = $f.FullName
            output_file = $outFile
            status      = "ok"
            size_mb     = $mb
            elapsed_s   = [math]::Round($sw.Elapsed.TotalSeconds, 1)
            error       = ""
        })
    } catch {
        $sw.Stop()
        $msg = $_.Exception.Message
        Write-Warning "[ERROR] $($f.Name): $msg"
        $results.Add([pscustomobject]@{
            input_file  = $f.FullName
            output_file = $outFile
            status      = "failed"
            size_mb     = 0
            elapsed_s   = [math]::Round($sw.Elapsed.TotalSeconds, 1)
            error       = $msg
        })
    } finally {
        Close-NavisworksCleanly -Process $proc
        Start-Sleep -Seconds 2
    }
}

$csvReport = Join-Path $OutputDir "synchro-batch-report.csv"
$jsonReport = Join-Path $OutputDir "synchro-batch-report.json"
$results | Export-Csv -LiteralPath $csvReport -NoTypeInformation -Encoding UTF8
$results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $jsonReport -Encoding UTF8

$okCount = ($results | Where-Object { $_.status -eq "ok" }).Count
$failCount = ($results | Where-Object { $_.status -eq "failed" }).Count
$skipCount = ($results | Where-Object { $_.status -eq "skipped" }).Count

Write-Host "`nResumen: OK=$okCount | Skipped=$skipCount | Failed=$failCount" -ForegroundColor Cyan
Write-Host "Reporte: $csvReport" -ForegroundColor Cyan
