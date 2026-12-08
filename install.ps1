<#
.SYNOPSIS
    Clean-room local source installer for Sutra — Revit MCP (Apache-2.0, SCIO DC).
    Cleans legacy manifests/payloads and builds + deploys per Revit year so every
    year receives binaries compiled against its exact RevitAPI.dll.
#>
[CmdletBinding()]
param(
    [int[]]$Years = @(2023, 2024, 2025, 2026, 2027),
    [string]$Configuration = "Release",
    [switch]$SkipMcpConfig
)

$ErrorActionPreference = "Stop"
$RepoRoot = $PSScriptRoot

if (Get-Process -Name "Revit" -ErrorAction SilentlyContinue) {
    throw "Autodesk Revit is currently running. Close all Revit windows before installing Sutra — Revit MCP."
}

# Stop any idle scio-revit-mcp server process before replacing binaries
Get-Process -Name "scio-revit-mcp" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

$ServerDst = Join-Path $env:LOCALAPPDATA "Programs\Scio\MCP\server"
if (Test-Path $ServerDst) { Remove-Item -Path $ServerDst -Recurse -Force }
New-Item -ItemType Directory -Force -Path $ServerDst | Out-Null

Write-Host "=== Publishing self-contained Scio.Server ($Configuration, win-x64) ===" -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\Scio.Server\Scio.Server.csproj") -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=false -p:PublishTrimmed=false -o $ServerDst --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "Scio.Server publish failed." }
$ServerExe = Join-Path $ServerDst "scio-revit-mcp.exe"

$RevitProjects = @(
    "src\Scio.Revit.Host\Scio.Revit.Host.csproj",
    "src\Scio.Revit.Python\Scio.Revit.Python.csproj",
    "src\Scio.Revit.CSharp\Scio.Revit.CSharp.csproj",
    "src\Scio.Revit.Ui\Scio.Revit.Ui.csproj",
    "src\Modules\Scio.Module.CoreRead\Scio.Module.CoreRead.csproj",
    "src\Modules\Scio.Module.ScioNative\Scio.Module.ScioNative.csproj",
    "src\Modules\Scio.Module.Modeling\Scio.Module.Modeling.csproj",
    "src\Modules\Scio.Module.Documentation\Scio.Module.Documentation.csproj",
    "src\Modules\Scio.Module.AuditQa\Scio.Module.AuditQa.csproj",
    "src\Modules\Scio.Module.Mep\Scio.Module.Mep.csproj",
    "src\Modules\Scio.Module.Structure\Scio.Module.Structure.csproj",
    "src\Modules\Scio.Module.CadIfc\Scio.Module.CadIfc.csproj",
    "src\Modules\Scio.Module.IsoInterop\Scio.Module.IsoInterop.csproj"
)

function Find-RevitInstallDir {
    param([int]$Year)
    $defaultDir = "C:\Program Files\Autodesk\Revit $Year"
    if (Test-Path (Join-Path $defaultDir "RevitAPI.dll")) { return $defaultDir }

    $regRoot = "HKLM:\SOFTWARE\Autodesk\Revit\$Year"
    if (Test-Path $regRoot) {
        foreach ($sub in (Get-ChildItem -Path $regRoot -ErrorAction SilentlyContinue)) {
            $loc = (Get-ItemProperty -Path $sub.PSPath -Name "InstallationLocation" -ErrorAction SilentlyContinue).InstallationLocation
            if ($loc -and (Test-Path (Join-Path $loc "RevitAPI.dll"))) { return $loc.TrimEnd('\') }
        }
    }
    return $null
}

function Test-RevitYearInstalled {
    param([int]$Year)
    if (Find-RevitInstallDir -Year $Year) { return $true }
    if (Test-Path (Join-Path $env:ProgramData "Autodesk\Revit\Addins\$Year")) { return $true }
    if (Test-Path (Join-Path $env:APPDATA "Autodesk\Revit\Addins\$Year")) { return $true }
    return $false
}

$InstalledYears = @()
foreach ($yr in $Years) {
    if (-not (Test-RevitYearInstalled -Year $yr)) { continue }
    $tfm = if ($yr -le 2024) { "net48" } elseif ($yr -le 2026) { "net8.0-windows" } else { "net10.0-windows" }
    $installDir = Find-RevitInstallDir -Year $yr
    $extraProps = @("-p:RevitYear=$yr")
    if ($installDir) { $extraProps += "-p:RevitInstallDir=$installDir" }

    Write-Host "=== Building & Installing Revit $yr ($tfm) ===" -ForegroundColor Cyan
    foreach ($proj in $RevitProjects) {
        dotnet build (Join-Path $RepoRoot $proj) @extraProps -c $Configuration --nologo -v quiet
        if ($LASTEXITCODE -ne 0) { throw "$proj build failed for Revit $yr." }
    }

    $addinRoot = Join-Path $env:APPDATA "Autodesk\Revit\Addins\$yr"
    New-Item -ItemType Directory -Force -Path $addinRoot | Out-Null

    # Remove legacy manifests and stale Scio payload directory
    foreach ($oldManifest in @("Scio.addin", "ScioRevitMcp.addin")) {
        $oldPath = Join-Path $addinRoot $oldManifest
        if (Test-Path $oldPath) { Remove-Item -Path $oldPath -Force }
    }
    $payloadDir = Join-Path $addinRoot "Scio"
    if (Test-Path $payloadDir) { Remove-Item -Path $payloadDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $payloadDir | Out-Null

    foreach ($proj in $RevitProjects) {
        $projDir = Split-Path -Parent $proj
        Copy-Item -Path (Join-Path $RepoRoot "$projDir\bin\$Configuration\$tfm\*") -Destination $payloadDir -Recurse -Force
    }
    Get-ChildItem -Path $payloadDir -Recurse -File -ErrorAction SilentlyContinue | Unblock-File -ErrorAction SilentlyContinue

    $escapedAssembly = [System.Security.SecurityElement]::Escape("$payloadDir\Scio.Revit.Host.dll")
    $manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>Sutra - Revit MCP (SCIO DC)</Name>
    <Assembly>$escapedAssembly</Assembly>
    <AddInId>8F7B4E21-9A3C-4D1B-B62E-5C04A1F9E204</AddInId>
    <FullClassName>Scio.Revit.Host.RevitBridgeApp</FullClassName>
    <VendorId>SCIO</VendorId>
    <VendorDescription>SCIO DC (Grupo POVA) - https://sciodc.com</VendorDescription>
  </AddIn>
</RevitAddIns>
"@
    $manifestPath = Join-Path $addinRoot "ScioRevitMcp.addin"
    [System.IO.File]::WriteAllText($manifestPath, $manifest, (New-Object System.Text.UTF8Encoding($false)))
    $utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
    $decodedManifest = $utf8Strict.GetString([System.IO.File]::ReadAllBytes($manifestPath))
    $xmlDoc = New-Object System.Xml.XmlDocument
    $xmlDoc.LoadXml($decodedManifest)
    $InstalledYears += $yr
    Write-Host "  Installed Revit $yr -> $payloadDir" -ForegroundColor Green
}

$InstalledNavisYears = @()
$NavisRunning = [bool](Get-Process -Name "Roamer" -ErrorAction SilentlyContinue)
$NavisBundleDir = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\SutraNavis.bundle"
$NavisSeriesMap = @{ 2024 = "Nw21"; 2025 = "Nw22"; 2026 = "Nw23"; 2027 = "Nw24" }
$NavisComponentsXml = New-Object System.Text.StringBuilder
$PropsXml = [xml](Get-Content -LiteralPath (Join-Path $RepoRoot "Directory.Build.props"))
$SutraVersion = [string]($PropsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($SutraVersion)) { $SutraVersion = "1.5.2" }

foreach ($nyr in @(2024, 2025, 2026, 2027)) {
    # Clean legacy AppData Plugins folder (Navisworks does not load plugins from there)
    $legacyNavisDir = Join-Path $env:APPDATA "Autodesk\Navisworks Manage $nyr\Plugins\Scio.Navisworks"
    if (Test-Path $legacyNavisDir) { Remove-Item -Path $legacyNavisDir -Recurse -Force -ErrorAction SilentlyContinue }

    $navisDir = "C:\Program Files\Autodesk\Navisworks Manage $nyr"
    if (-not (Test-Path (Join-Path $navisDir "Autodesk.Navisworks.Api.dll"))) { continue }
    if ($NavisRunning) {
        Write-Warning "Navisworks Manage (Roamer.exe) is running; skipping Scio.Navisworks $nyr deployment. Close Navisworks and re-run install.ps1 to update it."
        continue
    }

    Write-Host "=== Building & Installing Navisworks Manage $nyr (net48) ===" -ForegroundColor Cyan
    $navisProj = Join-Path $RepoRoot "src\Scio.Navisworks\Scio.Navisworks.csproj"
    dotnet build $navisProj -p:NavisYear=$nyr -c $Configuration --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "Scio.Navisworks build failed for Navisworks Manage $nyr." }

    $navisContentsDir = Join-Path $NavisBundleDir "Contents\$nyr"
    if (Test-Path $navisContentsDir) { Remove-Item -Path $navisContentsDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $navisContentsDir | Out-Null

    $navisOut = Join-Path $RepoRoot "src\Scio.Navisworks\bin\$Configuration\$nyr"
    foreach ($dll in @("Scio.Navisworks.dll", "Newtonsoft.Json.dll")) {
        $srcDll = Join-Path $navisOut $dll
        if (Test-Path $srcDll) {
            $dstDll = Join-Path $navisContentsDir $dll
            Copy-Item -Path $srcDll -Destination $dstDll -Force
            Unblock-File -Path $dstDll -ErrorAction SilentlyContinue
        }
    }

    $series = $NavisSeriesMap[$nyr]
    [void]$NavisComponentsXml.AppendLine("  <Components Description=`"Sutra Navisworks $nyr`">")
    [void]$NavisComponentsXml.AppendLine("    <RuntimeRequirements OS=`"Win64`" Platform=`"NAVMAN|NAVSIM`" SeriesMin=`"$series`" SeriesMax=`"$series`" />")
    [void]$NavisComponentsXml.AppendLine("    <ComponentEntry AppName=`"SutraNavis`" Version=`"$SutraVersion`" AppType=`"ManagedPlugin`" ModuleName=`"./Contents/$nyr/Scio.Navisworks.dll`" />")
    [void]$NavisComponentsXml.AppendLine("  </Components>")
    $InstalledNavisYears += $nyr
    Write-Host "  Installed Navisworks Manage $nyr -> $navisContentsDir" -ForegroundColor Green
}

if ($InstalledNavisYears.Count -gt 0) {
    $navisPkgXml = @"
<?xml version="1.0" encoding="utf-8"?>
<ApplicationPackage SchemaVersion="1.0"
                    AutodeskProduct="Navisworks"
                    Name="Sutra - Navisworks Manage MCP"
                    Description="Local-first MCP bridge for Autodesk Navisworks Manage integrated with Sutra."
                    AppVersion="$SutraVersion"
                    FriendlyVersion="$SutraVersion"
                    ProductType="Application"
                    Author="Marco Poma - SCIO DC"
                    ProductCode="{9F4C2B71-3E48-4C7A-A1F2-5D9E8A31C101}"
                    UpgradeCode="{9F4C2B71-3E48-4C7A-A1F2-5D9E8A31C102}">
  <CompanyDetails Name="SCIO DC (Grupo POVA)" Url="https://sciodc.com" />
$($NavisComponentsXml.ToString().TrimEnd())
</ApplicationPackage>
"@
    $navisPkgPath = Join-Path $NavisBundleDir "PackageContents.xml"
    [System.IO.File]::WriteAllText($navisPkgPath, $navisPkgXml, (New-Object System.Text.UTF8Encoding($false)))
    $utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
    $decodedPkg = $utf8Strict.GetString([System.IO.File]::ReadAllBytes($navisPkgPath))
    $pkgDoc = New-Object System.Xml.XmlDocument
    $pkgDoc.LoadXml($decodedPkg)
    Write-Host "  Deployed Navisworks bundle -> $NavisBundleDir" -ForegroundColor Green
}

$InstalledCadYears = @()
$InstallCadScript = Join-Path $RepoRoot "scripts\install-cad.ps1"
if (Test-Path $InstallCadScript) {
    if (Get-Process -Name "acad" -ErrorAction SilentlyContinue) {
        Write-Warning "AutoCAD / Civil 3D (acad.exe) is running; skipping Scio.Cad deployment. Close AutoCAD/Civil 3D and re-run install.ps1 to update it."
    }
    else {
        try {
            Write-Host "=== Checking & Installing AutoCAD / Civil 3D (Scio.Cad) ===" -ForegroundColor Cyan
            & $InstallCadScript -SkipProcessCheck
            $cadBundle = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\SutraCad.bundle"
            if (Test-Path $cadBundle) {
                Get-ChildItem -Path $cadBundle -Recurse -File -ErrorAction SilentlyContinue | Unblock-File -ErrorAction SilentlyContinue
                $InstalledCadYears = @(Get-ChildItem -Path (Join-Path $cadBundle "Contents") -Directory -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name)
            }
        }
        catch {
            if ($_.Exception.Message -notmatch "No supported AutoCAD") {
                Write-Warning "Scio.Cad deployment skipped: $($_.Exception.Message)"
            }
        }
    }
}

Get-ChildItem -Path $ServerDst -Recurse -File -ErrorAction SilentlyContinue | Unblock-File -ErrorAction SilentlyContinue

if (-not $SkipMcpConfig) {
    Write-Host "=== Configuring detected AI clients (MCP) ===" -ForegroundColor Cyan
    & $ServerExe --configure-clients --server-exe $ServerExe --auto-detect
    if ($LASTEXITCODE -ne 0) {
        $cfgScript = Join-Path $RepoRoot "scripts\configure-mcp-clients.ps1"
        if (Test-Path $cfgScript) {
            & $cfgScript -ServerExe $ServerExe -AutoDetect
        }
    }
}

Write-Host ""
Write-Host "Sutra — Revit MCP installed cleanly." -ForegroundColor Green
Write-Host "  MCP Server      : $ServerExe" -ForegroundColor Cyan
Write-Host "  Revit Years     : $($InstalledYears -join ', ')" -ForegroundColor Cyan
if ($InstalledCadYears.Count -gt 0) {
    Write-Host "  CAD / Civil 3D  : $($InstalledCadYears -join ', ')" -ForegroundColor Cyan
}
if ($InstalledNavisYears.Count -gt 0) {
    Write-Host "  Navisworks Years: $($InstalledNavisYears -join ', ')" -ForegroundColor Cyan
}
