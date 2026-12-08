<#
.SYNOPSIS
    Stages Sutra — Revit MCP (server + Revit 2023-2027 add-ins), builds the
    portable ZIP, compiles the Inno Setup installer, and writes SHA256SUMS.txt.
#>
[CmdletBinding()]
param(
    [int[]]$Years = @(2023, 2024, 2025, 2026, 2027),
    [int[]]$CadYears = @(2023, 2024, 2025, 2026),
    [int[]]$NavisYears = @(2024, 2025, 2026, 2027),
    [string]$Configuration = "Release",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"

function Invoke-SutraCodeSign {
    param(
        [Parameter(Mandatory = $true)][string[]]$Paths
    )
    $existing = @($Paths | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -Unique)
    if ($existing.Count -eq 0) { return }

    $customCmd = $env:SCIO_SIGN_CMD
    $pfxPath = $env:SCIO_SIGN_CERT_PFX
    $thumbprint = $env:SCIO_SIGN_THUMBPRINT
    $timestampUrl = if ([string]::IsNullOrWhiteSpace($env:SCIO_SIGN_TIMESTAMP_URL)) { "http://timestamp.digicert.com" } else { $env:SCIO_SIGN_TIMESTAMP_URL }

    if ([string]::IsNullOrWhiteSpace($customCmd) -and [string]::IsNullOrWhiteSpace($pfxPath) -and [string]::IsNullOrWhiteSpace($thumbprint)) {
        Write-Host "  Code signing skipped (set SCIO_SIGN_CERT_PFX, SCIO_SIGN_THUMBPRINT, or SCIO_SIGN_CMD to enable)." -ForegroundColor DarkGray
        return
    }

    if (-not [string]::IsNullOrWhiteSpace($customCmd)) {
        foreach ($file in $existing) {
            $cmdLine = $customCmd.Replace("{file}", "`"$file`"")
            Write-Host "  Signing (custom): $(Split-Path -Leaf $file)" -ForegroundColor DarkCyan
            & cmd.exe /C $cmdLine
            if ($LASTEXITCODE -ne 0) { throw "Custom code signing failed for $file" }
        }
        return
    }

    $signTool = Get-Command signtool.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1
    if (-not $signTool) {
        $signTool = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending | Select-Object -ExpandProperty FullName -First 1
    }
    if (-not $signTool) {
        throw "Code signing requested via SCIO_SIGN_* but signtool.exe was not found."
    }

    foreach ($file in $existing) {
        Write-Host "  Signing: $(Split-Path -Leaf $file)" -ForegroundColor DarkCyan
        $signArgs = @("sign", "/fd", "SHA256", "/tr", $timestampUrl, "/td", "SHA256")
        if (-not [string]::IsNullOrWhiteSpace($pfxPath)) {
            $signArgs += @("/f", $pfxPath)
            if (-not [string]::IsNullOrWhiteSpace($env:SCIO_SIGN_CERT_PASSWORD)) {
                $signArgs += @("/p", $env:SCIO_SIGN_CERT_PASSWORD)
            }
        }
        elseif (-not [string]::IsNullOrWhiteSpace($thumbprint)) {
            $signArgs += @("/sha1", $thumbprint)
        }
        $signArgs += $file
        & $signTool @signArgs
        if ($LASTEXITCODE -ne 0) { throw "signtool.exe failed for $file" }
    }
}
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PropsPath = Join-Path $RepoRoot "Directory.Build.props"
$PropsXml = [xml](Get-Content -LiteralPath $PropsPath)
$Version = [string]($PropsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "Could not read <Version> from $PropsPath"
}

$DistDir = Join-Path $RepoRoot "dist"
$StageDir = Join-Path $DistDir "sutra-$Version"
$ServerStage = Join-Path $StageDir "server"
$AddinsStage = Join-Path $StageDir "addins"
$CadAddinsStage = Join-Path $StageDir "cad-addins"
$NavisAddinsStage = Join-Path $StageDir "navis-addins"

$RevitProjects = @(
    "src/Scio.Revit.Host/Scio.Revit.Host.csproj",
    "src/Scio.Revit.Python/Scio.Revit.Python.csproj",
    "src/Scio.Revit.CSharp/Scio.Revit.CSharp.csproj",
    "src/Scio.Revit.Ui/Scio.Revit.Ui.csproj",
    "src/Modules/Scio.Module.CoreRead/Scio.Module.CoreRead.csproj",
    "src/Modules/Scio.Module.ScioNative/Scio.Module.ScioNative.csproj",
    "src/Modules/Scio.Module.Modeling/Scio.Module.Modeling.csproj",
    "src/Modules/Scio.Module.Documentation/Scio.Module.Documentation.csproj",
    "src/Modules/Scio.Module.AuditQa/Scio.Module.AuditQa.csproj",
    "src/Modules/Scio.Module.Mep/Scio.Module.Mep.csproj",
    "src/Modules/Scio.Module.Structure/Scio.Module.Structure.csproj",
    "src/Modules/Scio.Module.CadIfc/Scio.Module.CadIfc.csproj",
    "src/Modules/Scio.Module.IsoInterop/Scio.Module.IsoInterop.csproj"
)

Push-Location $RepoRoot
try {
    Write-Host "=== Packaging Sutra — Revit MCP v$Version ($Configuration) ===" -ForegroundColor Cyan

    if (-not $SkipTests) {
        Write-Host "=== Running unit & IPC tests ===" -ForegroundColor Cyan
        dotnet test tests/Scio.Core.Tests/Scio.Core.Tests.csproj -c $Configuration --nologo -v minimal
        if ($LASTEXITCODE -ne 0) { throw "Tests failed." }
    }

    if (Test-Path $StageDir) { Remove-Item -Path $StageDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $ServerStage, $AddinsStage, $CadAddinsStage, $NavisAddinsStage | Out-Null

    Write-Host "=== Publishing self-contained Scio.Server (win-x64) ===" -ForegroundColor Cyan
    dotnet publish src/Scio.Server/Scio.Server.csproj -c $Configuration -r win-x64 --self-contained true `
        -p:PublishSingleFile=false -p:PublishTrimmed=false -o $ServerStage --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "Scio.Server publish failed." }

    $BuiltYears = @()
    foreach ($yr in $Years) {
        $tfm = if ($yr -le 2024) { "net48" } elseif ($yr -le 2026) { "net8.0-windows" } else { "net10.0-windows" }
        $apiDll = "C:\Program Files\Autodesk\Revit $yr\RevitAPI.dll"
        $apiSource = if ($tfm -eq "net8.0-windows") { "Nice3point.Revit.Api net8 universal" } elseif (Test-Path $apiDll) { "local RevitAPI.dll" } else { "Nice3point.Revit.Api NuGet" }
        Write-Host "=== Building & staging Revit $yr ($tfm · $apiSource) ===" -ForegroundColor Cyan
        $yearOut = Join-Path $AddinsStage "$yr"
        New-Item -ItemType Directory -Force -Path $yearOut | Out-Null

        dotnet restore src/Scio.Revit.Sdk/Scio.Revit.Sdk.csproj -p:RevitYear=$yr --nologo -v quiet
        if ($LASTEXITCODE -ne 0) { throw "Scio.Revit.Sdk restore failed for Revit $yr." }

        foreach ($proj in $RevitProjects) {
            dotnet build $proj -p:RevitYear=$yr -c $Configuration --disable-build-servers --nologo -v quiet
            if ($LASTEXITCODE -ne 0) { throw "$proj build failed for Revit $yr." }
            $projDir = Split-Path -Parent $proj
            Copy-Item -Path (Join-Path $RepoRoot "$projDir\bin\$Configuration\$tfm\*") -Destination $yearOut -Recurse -Force
        }
        $BuiltYears += $yr
        Write-Host "  Staged Revit $yr -> $yearOut" -ForegroundColor Green
    }

    if ($BuiltYears.Count -eq 0) {
        Write-Host "  Warning: No Revit installations (2023-2027) found to package." -ForegroundColor Yellow
    }

    $BuiltCadYears = @()
    $CadProj = Join-Path $RepoRoot "src\Scio.Cad\Scio.Cad.csproj"
    if (Test-Path $CadProj) {
        foreach ($cyr in $CadYears) {
            $cadTfm = if ($cyr -le 2024) { "net48" } elseif ($cyr -le 2026) { "net8.0-windows" } else { "net10.0-windows" }
            $cadDir = "C:\Program Files\Autodesk\AutoCAD $cyr"
            $cadSource = if ($cadTfm -eq "net8.0-windows") { "AutoCAD.NET net8 universal" } elseif (Test-Path (Join-Path $cadDir "acdbmgd.dll")) { "local acdbmgd.dll" } else { "AutoCAD.NET NuGet" }
            Write-Host "=== Building & staging AutoCAD / Civil 3D $cyr (Scio.Cad · $cadTfm · $cadSource) ===" -ForegroundColor Cyan
            dotnet build $CadProj -c $Configuration -p:CadYear=$cyr "-p:CadDir=$cadDir" --disable-build-servers --nologo -v quiet
            if ($LASTEXITCODE -ne 0) { throw "Scio.Cad build failed for AutoCAD / Civil 3D $cyr." }

            $cadBuiltDll = Join-Path $RepoRoot "src\Scio.Cad\bin\$Configuration\Scio.Cad.dll"
            if (-not (Test-Path $cadBuiltDll)) { throw "Expected Scio.Cad.dll missing at $cadBuiltDll" }

            $cadYearOut = Join-Path $CadAddinsStage "$cyr"
            New-Item -ItemType Directory -Force -Path $cadYearOut | Out-Null
            Copy-Item -Path $cadBuiltDll -Destination (Join-Path $cadYearOut "Scio.Cad.dll") -Force
            $BuiltCadYears += $cyr
            Write-Host "  Staged AutoCAD / Civil 3D $cyr -> $cadYearOut" -ForegroundColor Green
        }
    }

    $BuiltNavisYears = @()
    $NavisProj = Join-Path $RepoRoot "src\Scio.Navisworks\Scio.Navisworks.csproj"
    if (Test-Path $NavisProj) {
        foreach ($nyr in $NavisYears) {
            $navisApi = "C:\Program Files\Autodesk\Navisworks Manage $nyr\Autodesk.Navisworks.Api.dll"
            if (-not (Test-Path $navisApi)) { continue }

            Write-Host "=== Building & staging Navisworks Manage $nyr (Scio.Navisworks · net48) ===" -ForegroundColor Cyan
            dotnet build $NavisProj -c $Configuration -p:NavisYear=$nyr --disable-build-servers --nologo -v quiet
            if ($LASTEXITCODE -ne 0) { throw "Scio.Navisworks build failed for Navisworks Manage $nyr." }

            $navisOut = Join-Path $RepoRoot "src\Scio.Navisworks\bin\$Configuration\$nyr"
            $navisYearOut = Join-Path $NavisAddinsStage "$nyr"
            New-Item -ItemType Directory -Force -Path $navisYearOut | Out-Null
            foreach ($dll in @("Scio.Navisworks.dll", "Newtonsoft.Json.dll")) {
                $srcDll = Join-Path $navisOut $dll
                if (Test-Path $srcDll) { Copy-Item -Path $srcDll -Destination (Join-Path $navisYearOut $dll) -Force }
            }
            if (-not (Test-Path (Join-Path $navisYearOut "Scio.Navisworks.dll"))) {
                throw "Expected Scio.Navisworks.dll missing for Navisworks Manage $nyr."
            }
            $BuiltNavisYears += $nyr
            Write-Host "  Staged Navisworks Manage $nyr -> $navisYearOut" -ForegroundColor Green
        }
    }

    $SkippedNavisYears = @($NavisYears | Where-Object { $BuiltNavisYears -notcontains $_ })
    if ($SkippedNavisYears.Count -gt 0) {
        Write-Host "  Note: Navisworks Manage year(s) not installed on this build machine and omitted from package: $($SkippedNavisYears -join ', ')" -ForegroundColor Yellow
    }

    if ($BuiltYears.Count -eq 0 -and $BuiltCadYears.Count -eq 0 -and $BuiltNavisYears.Count -eq 0) {
        throw "No Revit (2023-2027), AutoCAD / Civil 3D (2023-2026), or Navisworks Manage (2024-2027) installations found to package."
    }

    foreach ($doc in @("README.md", "README.es.md", "CHANGELOG.md", "LICENSE", "PROVENANCE.md", "THIRD-PARTY-NOTICES.md", "install.ps1", "docs\SECURITY-IT-ONEPAGER.md")) {
        $src = Join-Path $RepoRoot $doc
        if (Test-Path $src) { Copy-Item -Path $src -Destination $StageDir -Force }
    }

    $SignTargets = @()
    $SignTargets += Get-ChildItem -Path $ServerStage -Filter "scio-revit-mcp.exe" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
    $SignTargets += Get-ChildItem -Path $ServerStage -Filter "Scio.*.dll" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
    $SignTargets += Get-ChildItem -Path $AddinsStage -Recurse -Filter "Scio.*.dll" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
    $SignTargets += Get-ChildItem -Path $CadAddinsStage -Recurse -Filter "Scio.*.dll" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
    $SignTargets += Get-ChildItem -Path $NavisAddinsStage -Recurse -Filter "Scio.*.dll" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
    Invoke-SutraCodeSign -Paths $SignTargets

    $ScriptsStage = Join-Path $StageDir "scripts"
    New-Item -ItemType Directory -Force -Path $ScriptsStage | Out-Null
    foreach ($helperScript in @("configure-mcp-clients.ps1", "diagnose-sutra.ps1")) {
        $srcScript = Join-Path $RepoRoot "scripts\$helperScript"
        if (Test-Path $srcScript) {
            Copy-Item -Path $srcScript -Destination (Join-Path $ScriptsStage $helperScript) -Force
        }
    }

    $VerifyManifests = Join-Path $PSScriptRoot "verify-manifests.ps1"
    if (Test-Path $VerifyManifests) {
        & $VerifyManifests -RepoRoot $RepoRoot -StageDir $StageDir
    }

    $ZipPath = Join-Path $DistDir "sutra-revit-mcp-$Version-win-x64.zip"
    if (Test-Path $ZipPath) { Remove-Item -Path $ZipPath -Force }
    Write-Host "=== Creating portable archive: $(Split-Path -Leaf $ZipPath) ===" -ForegroundColor Cyan
    Compress-Archive -Path (Join-Path $StageDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal

    $Iscc = @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1

    if (-not $Iscc) {
        throw "Inno Setup 6 (ISCC.exe) not found."
    }

    $SetupPath = Join-Path $DistDir "sutra-revit-mcp-$Version-setup.exe"
    if (Test-Path $SetupPath) { Remove-Item -Path $SetupPath -Force }

    Write-Host "=== Compiling Windows Setup installer: $(Split-Path -Leaf $SetupPath) ===" -ForegroundColor Cyan
    & $Iscc (Join-Path $RepoRoot "build\sutra-revit-mcp.iss") /Q "/DAppVersion=$Version" "/DStageDir=$StageDir"
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $SetupPath)) {
        throw "ISCC compilation failed."
    }

    Invoke-SutraCodeSign -Paths @($SetupPath)

    $SumPath = Join-Path $DistDir "SHA256SUMS.txt"
    $Hashes = @()
    foreach ($artifact in @($SetupPath, $ZipPath)) {
        $h = (Get-FileHash -Path $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
        $Hashes += "$h  $(Split-Path -Leaf $artifact)"
    }
    Set-Content -Path $SumPath -Value $Hashes -Encoding ascii

    Write-Host ""
    Write-Host "Release v$Version packaged successfully!" -ForegroundColor Green
    Write-Host "  Setup : $SetupPath ($([Math]::Round((Get-Item $SetupPath).Length / 1MB, 2)) MB)" -ForegroundColor Cyan
    Write-Host "  Zip   : $ZipPath ($([Math]::Round((Get-Item $ZipPath).Length / 1MB, 2)) MB)" -ForegroundColor Cyan
    Write-Host "  Sums  : $SumPath" -ForegroundColor Cyan
    Write-Host "  Revit : $(if ($BuiltYears.Count -gt 0) { $BuiltYears -join ', ' } else { 'none' })" -ForegroundColor Cyan
    Write-Host "  CAD   : $(if ($BuiltCadYears.Count -gt 0) { $BuiltCadYears -join ', ' } else { 'none' })" -ForegroundColor Cyan
    Write-Host "  Navis : $(if ($BuiltNavisYears.Count -gt 0) { $BuiltNavisYears -join ', ' } else { 'none' })" -ForegroundColor Cyan
}
finally {
    Pop-Location
}
