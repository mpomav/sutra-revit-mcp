#Requires -Version 5.1
<#
.SYNOPSIS
    Self-diagnostic tool for Sutra — Revit MCP across Windows 10/11, Revit 2023-2027,
    AutoCAD/Civil 3D 2023-2026, Navisworks 2024-2027, and configured AI MCP clients.
.DESCRIPTION
    Checks OS/Smart App Control/PowerShell GPO, MOTW (Zone.Identifier) on deployed DLLs,
    UTF-8 XML manifests, live stdio handshake with scio-revit-mcp.exe, and active client configs.
    Never reads or uploads model data.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\diagnose-sutra.ps1
    powershell -ExecutionPolicy Bypass -File .\scripts\diagnose-sutra.ps1 -JsonOut .\sutra-diag.json
#>
[CmdletBinding()]
param(
    [string]$ServerExe = "$env:LOCALAPPDATA\Programs\Scio\MCP\server\scio-revit-mcp.exe",
    [string]$JsonOut = ""
)

$ErrorActionPreference = "Continue"

function Test-MotwStream {
    param([string]$FilePath)
    try {
        $s = Get-Item -LiteralPath $FilePath -Stream "Zone.Identifier" -ErrorAction SilentlyContinue
        return ($null -ne $s)
    }
    catch { return $false }
}

function Test-Utf8XmlFile {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return @{ exists = $false; valid = $false; error = "missing" } }
    try {
        $utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
        $text = $utf8Strict.GetString([System.IO.File]::ReadAllBytes($Path))
        $xml = New-Object System.Xml.XmlDocument
        $xml.LoadXml($text)
        return @{ exists = $true; valid = $true; error = $null }
    }
    catch {
        return @{ exists = $true; valid = $false; error = $_.Exception.Message }
    }
}

$issues = New-Object System.Collections.Generic.List[string]
$warnings = New-Object System.Collections.Generic.List[string]

Write-Host "=== Sutra — Self-Diagnostic Report ===" -ForegroundColor Cyan

# 1. Windows & Security Environment
$os = Get-CimInstance Win32_OperatingSystem -ErrorAction SilentlyContinue
$sacVal = $null
try {
    $sacVal = (Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy" -Name "VerifiedAndReputablePolicyState" -ErrorAction SilentlyContinue).VerifiedAndReputablePolicyState
} catch {}
$sacState = switch ($sacVal) {
    1 { "On (Enforcing)" }
    2 { "Evaluation" }
    0 { "Off" }
    default { "Unknown/NotApplicable" }
}
if ($sacVal -eq 1) {
    [void]$warnings.Add("Windows Smart App Control is ON. Unsigned DLLs may trigger 0x800711C7 in Revit.")
}

$execPolicies = [ordered]@{}
foreach ($scope in @("MachinePolicy", "UserPolicy", "Process", "CurrentUser", "LocalMachine")) {
    try { $execPolicies[$scope] = (Get-ExecutionPolicy -Scope $scope).ToString() } catch { $execPolicies[$scope] = "Unknown" }
}
if ($execPolicies["MachinePolicy"] -in @("Restricted", "AllSigned") -or $execPolicies["UserPolicy"] -in @("Restricted", "AllSigned")) {
    [void]$warnings.Add("Group Policy restricts PowerShell scripts ($($execPolicies['MachinePolicy'])/$($execPolicies['UserPolicy'])). Sutra uses native scio-revit-mcp.exe --configure-clients to bypass this.")
}

$hasNonAsciiProfile = ($env:USERPROFILE -match '[^\x00-\x7F]')
$hasWinSqlite = Test-Path (Join-Path $env:SystemRoot "System32\winsqlite3.dll")
if (-not $hasWinSqlite) {
    [void]$issues.Add("Missing System32\winsqlite3.dll — local SQLite features (scio_query_local, scio_audit_log) require it.")
}

# 2. Revit 2023-2027 Add-ins
$revitReport = @()
foreach ($yr in @(2023, 2024, 2025, 2026, 2027)) {
    $addinDir = Join-Path $env:APPDATA "Autodesk\Revit\Addins\$yr"
    $manifestPath = Join-Path $addinDir "ScioRevitMcp.addin"
    $payloadDir = Join-Path $addinDir "Scio"
    $installed = (Test-Path "C:\Program Files\Autodesk\Revit $yr\RevitAPI.dll") -or (Test-Path $addinDir)
    if (-not $installed) { continue }

    $xmlCheck = Test-Utf8XmlFile -Path $manifestPath
    $dlls = @()
    $motwDlls = @()
    if (Test-Path $payloadDir) {
        $dlls = @(Get-ChildItem -Path $payloadDir -Filter "Scio.*.dll" -ErrorAction SilentlyContinue)
        foreach ($d in $dlls) {
            if (Test-MotwStream -FilePath $d.FullName) { $motwDlls += $d.Name }
        }
    }

    if (-not $xmlCheck.valid) { [void]$issues.Add("Revit ${yr}: ScioRevitMcp.addin invalid or missing ($($xmlCheck.error)).") }
    if ($dlls.Count -lt 10) { [void]$issues.Add("Revit ${yr}: Only $($dlls.Count) Scio.*.dll files found in $payloadDir (expected >= 12).") }
    if ($motwDlls.Count -gt 0) { [void]$issues.Add("Revit ${yr}: $($motwDlls.Count) DLL(s) have Zone.Identifier MOTW (causes 0x80131515 in .NET 4.8 / 0x800711C7 in Win11). Run Unblock-File.") }

    $revitReport += [ordered]@{
        year           = $yr
        manifest_valid = $xmlCheck.valid
        dll_count      = $dlls.Count
        motw_dlls      = $motwDlls
        payload_dir    = $payloadDir
    }
}

# 3. AutoCAD / Civil 3D & Navisworks Bundles
$cadBundle = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\SutraCad.bundle"
$cadXml = Test-Utf8XmlFile -Path (Join-Path $cadBundle "PackageContents.xml")
$cadMotw = @()
if (Test-Path $cadBundle) {
    foreach ($f in (Get-ChildItem -Path $cadBundle -Recurse -Filter "Scio.*.dll" -ErrorAction SilentlyContinue)) {
        if (Test-MotwStream -FilePath $f.FullName) { $cadMotw += $f.FullName }
    }
}
if ($cadMotw.Count -gt 0) { [void]$issues.Add("SutraCad.bundle has $($cadMotw.Count) DLL(s) with MOTW.") }

$navisBundle = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\SutraNavis.bundle"
$navisXml = Test-Utf8XmlFile -Path (Join-Path $navisBundle "PackageContents.xml")
$navisMotw = @()
if (Test-Path $navisBundle) {
    foreach ($f in (Get-ChildItem -Path $navisBundle -Recurse -Filter "Scio.*.dll" -ErrorAction SilentlyContinue)) {
        if (Test-MotwStream -FilePath $f.FullName) { $navisMotw += $f.FullName }
    }
}
if ($navisMotw.Count -gt 0) { [void]$issues.Add("SutraNavis.bundle has $($navisMotw.Count) DLL(s) with MOTW.") }

# 4. MCP Server stdio probe
$serverProbe = [ordered]@{
    exists         = (Test-Path -LiteralPath $ServerExe)
    motw           = $false
    handshake_ok   = $false
    server_version = $null
    tools_visible  = 0
    error          = $null
}
if ($serverProbe.exists) {
    $serverProbe.motw = Test-MotwStream -FilePath $ServerExe
    if ($serverProbe.motw) { [void]$issues.Add("scio-revit-mcp.exe has Zone.Identifier MOTW. Run Unblock-File.") }

    try {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $ServerExe
        $psi.UseShellExecute = $false
        $psi.RedirectStandardInput = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.CreateNoWindow = $true
        $proc = [System.Diagnostics.Process]::Start($psi)
        $proc.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"sutra-diag","version":"1.0"}}}')
        $proc.StandardInput.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}')
        $proc.StandardInput.Close()
        $out = $proc.StandardOutput.ReadToEnd()
        $proc.WaitForExit(5000) | Out-Null
        if (-not $proc.HasExited) { $proc.Kill() }

        $lines = @($out -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        foreach ($l in $lines) {
            $j = $l | ConvertFrom-Json
            if ($j.id -eq 1 -and $j.result.serverInfo) {
                $serverProbe.handshake_ok = $true
                $serverProbe.server_version = $j.result.serverInfo.version
            }
            if ($j.id -eq 2 -and $j.result.tools) {
                $serverProbe.tools_visible = @($j.result.tools).Count
            }
        }
        $proc.Dispose()
    }
    catch {
        $serverProbe.error = $_.Exception.Message
        [void]$issues.Add("Failed to launch scio-revit-mcp.exe: $($_.Exception.Message)")
    }
}
else {
    [void]$issues.Add("scio-revit-mcp.exe not found at $ServerExe")
}

# 4b. AI Client MCP Configurations (Sutra registration & coexistence)
$clientConfigs = @()
$clientTargets = @(
    @{ name = "Claude Desktop"; path = "$env:APPDATA\Claude\claude_desktop_config.json"; root = "mcpServers" },
    @{ name = "Claude Code";           path = "$env:USERPROFILE\.claude.json"; root = "mcpServers" },
    @{ name = "Antigravity (current)"; path = "$env:USERPROFILE\.gemini\config\mcp_config.json"; root = "mcpServers" },
    @{ name = "Antigravity (legacy)";  path = "$env:USERPROFILE\.gemini\antigravity\mcp_config.json"; root = "mcpServers" },
    @{ name = "Gemini CLI";     path = "$env:USERPROFILE\.gemini\settings.json"; root = "mcpServers" },
    @{ name = "Cursor";         path = "$env:USERPROFILE\.cursor\mcp.json"; root = "mcpServers" },
    @{ name = "Windsurf";       path = "$env:USERPROFILE\.codeium\windsurf\mcp_config.json"; root = "mcpServers" },
    @{ name = "VS Code";        path = "$env:APPDATA\Code\User\mcp.json"; root = "servers" }
)
foreach ($pkg in (Get-ChildItem "$env:LOCALAPPDATA\Packages" -Directory -Filter "Claude_*" -ErrorAction SilentlyContinue)) {
    $clientTargets += @{ name = "Claude Desktop (MSIX)"; path = (Join-Path $pkg.FullName "LocalCache\Roaming\Claude\claude_desktop_config.json"); root = "mcpServers" }
}
foreach ($ct in $clientTargets) {
    if (-not (Test-Path -LiteralPath $ct.path)) { continue }
    $entry = [ordered]@{ client = $ct.name; path = $ct.path; sutra_registered = $false; legacy_key = $false; other_mcps = @(); error = $null }
    try {
        $parsed = [System.IO.File]::ReadAllText($ct.path, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        $srvs = $parsed.PSObject.Properties[$ct.root].Value
        if ($null -ne $srvs) {
            $names = @($srvs.PSObject.Properties | ForEach-Object { $_.Name })
            $entry.sutra_registered = ($names -contains "sutra")
            $entry.legacy_key = ($names -contains "scio-revit")
            $entry.other_mcps = @($names | Where-Object { $_ -notin @("sutra", "scio-revit") })
            if ($entry.legacy_key -and -not $entry.sutra_registered) {
                [void]$warnings.Add("$($ct.name) uses legacy key 'scio-revit'. Re-run Sutra setup or configure-mcp-clients.ps1 to migrate to 'sutra'.")
            }
        }
    } catch {
        $entry.error = $_.Exception.Message
        [void]$warnings.Add("$($ct.name) config could not be parsed: $($_.Exception.Message)")
    }
    $clientConfigs += $entry
}

$agyCurrent = $clientConfigs | Where-Object { $_.client -eq "Antigravity (current)" } | Select-Object -First 1
$agyLegacy  = $clientConfigs | Where-Object { $_.client -eq "Antigravity (legacy)" } | Select-Object -First 1
if ($agyLegacy -and $agyLegacy.sutra_registered -and (-not $agyCurrent -or -not $agyCurrent.sutra_registered)) {
    [void]$warnings.Add("Antigravity has 'sutra' registered only in legacy ~/.gemini/antigravity/mcp_config.json, missing from active ~/.gemini/config/mcp_config.json. Re-run Sutra setup or configure-mcp-clients.ps1.")
}

# 5. Summary object
$report = [ordered]@{
    timestamp_utc = (Get-Date).ToUniversalTime().ToString("o")
    os            = [ordered]@{
        caption               = if ($os) { $os.Caption } else { "Unknown" }
        version               = if ($os) { $os.Version } else { "Unknown" }
        smart_app_control     = $sacState
        winsqlite3_present    = $hasWinSqlite
        non_ascii_userprofile = $hasNonAsciiProfile
        execution_policies    = $execPolicies
    }
    server        = $serverProbe
    clients       = $clientConfigs
    revit         = $revitReport
    cad_bundle    = [ordered]@{ exists = (Test-Path $cadBundle); manifest_valid = $cadXml.valid; motw_count = $cadMotw.Count }
    navis_bundle  = [ordered]@{ exists = (Test-Path $navisBundle); manifest_valid = $navisXml.valid; motw_count = $navisMotw.Count }
    issues        = @($issues)
    warnings      = @($warnings)
}

Write-Host "  OS                : $($report.os.caption) ($($report.os.version))" -ForegroundColor Gray
Write-Host "  Smart App Control : $($report.os.smart_app_control)" -ForegroundColor Gray
Write-Host "  MCP Server        : exists=$($serverProbe.exists), handshake=$($serverProbe.handshake_ok), version=$($serverProbe.server_version), tools_visible=$($serverProbe.tools_visible)" -ForegroundColor Cyan
Write-Host "  Revit years       : $(if ($revitReport.Count -gt 0) { ($revitReport | ForEach-Object { "$($_.year)($($_.dll_count) dlls)" }) -join ', ' } else { 'none' })" -ForegroundColor Cyan
Write-Host "  CAD bundle        : exists=$($report.cad_bundle.exists), manifest_valid=$($report.cad_bundle.manifest_valid)" -ForegroundColor Cyan
Write-Host "  Navisworks bundle : exists=$($report.navis_bundle.exists), manifest_valid=$($report.navis_bundle.manifest_valid)" -ForegroundColor Cyan

if ($warnings.Count -gt 0) {
    Write-Host "`nWarnings ($($warnings.Count)):" -ForegroundColor Yellow
    foreach ($w in $warnings) { Write-Host "  [WARN] $w" -ForegroundColor Yellow }
}
if ($issues.Count -gt 0) {
    Write-Host "`nIssues ($($issues.Count)):" -ForegroundColor Red
    foreach ($i in $issues) { Write-Host "  [FAIL] $i" -ForegroundColor Red }
} else {
    Write-Host "`nAll checks passed with 0 critical issues." -ForegroundColor Green
}

if (-not [string]::IsNullOrWhiteSpace($JsonOut)) {
    $report | ConvertTo-Json -Depth 10 | Set-Content -Path $JsonOut -Encoding UTF8
    Write-Host "Saved JSON diagnostic report to: $JsonOut" -ForegroundColor DarkCyan
}

if ($issues.Count -gt 0) { exit 2 } else { exit 0 }
