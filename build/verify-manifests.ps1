<#
.SYNOPSIS
    Validates XML manifest templates (PackageContents.xml and ScioRevitMcp.addin)
    and any staged .xml/.addin manifests for strict UTF-8 encoding and well-formed XML.
.DESCRIPTION
    Catches regressions such as Inno Setup SaveStringToFile writing Windows-1252 bytes
    into a manifest declaring encoding="utf-8" (which causes AutoCAD/Revit to silently
    skip loading the add-in).
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = "",
    [string]$StageDir = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}

$utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
$failures = New-Object System.Collections.Generic.List[string]

function Test-StrictUtf8File {
    param([string]$Path)
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    try {
        return $utf8Strict.GetString($bytes)
    }
    catch {
        $failures.Add("Invalid UTF-8 byte sequence in '$Path': $($_.Exception.Message)")
        return $null
    }
}

function Test-WellFormedUtf8Xml {
    param(
        [string]$Label,
        [string]$XmlContent,
        [string]$ExpectedRoot
    )

    try {
        # Round-trip through strict UTF-8 bytes to match what gets written to disk
        $bytes = $utf8Strict.GetBytes($XmlContent)
        $decoded = $utf8Strict.GetString($bytes)

        $doc = New-Object System.Xml.XmlDocument
        $doc.LoadXml($decoded)

        if ($ExpectedRoot -and $doc.DocumentElement.LocalName -ne $ExpectedRoot) {
            $failures.Add("${Label}: expected root <$ExpectedRoot>, got <$($doc.DocumentElement.LocalName)>.")
            return $null
        }
        return $doc
    }
    catch {
        $failures.Add("${Label}: XML parse failed: $($_.Exception.Message)")
        return $null
    }
}

function Expand-PascalStringExpression {
    param(
        [string]$Expression,
        [hashtable]$Substitutions
    )

    $lines = $Expression -split "`r?`n"
    $sb = New-Object System.Text.StringBuilder
    foreach ($rawLine in $lines) {
        $line = $rawLine.Trim()
        if ([string]::IsNullOrWhiteSpace($line)) { continue }

        # Replace variable expressions with sample values before extracting Pascal string literals
        foreach ($key in $Substitutions.Keys) {
            $line = $line.Replace($key, "'" + $Substitutions[$key] + "'")
        }

        $matches = [regex]::Matches($line, "'((?:[^']|'')*)'|#13#10")
        foreach ($m in $matches) {
            if ($m.Value -eq "#13#10") {
                [void]$sb.Append("`r`n")
            }
            else {
                [void]$sb.Append($m.Groups[1].Value.Replace("''", "'"))
            }
        }
    }
    return $sb.ToString()
}

Write-Host "=== Verifying Sutra XML manifests & installer templates ===" -ForegroundColor Cyan

# 1. Verify Inno Setup script (build/sutra-revit-mcp.iss)
$issPath = Join-Path $RepoRoot "build\sutra-revit-mcp.iss"
if (-not (Test-Path $issPath)) {
    $failures.Add("Missing Inno Setup script: $issPath")
}
else {
    $issText = Test-StrictUtf8File -Path $issPath
    if ($null -ne $issText) {
        # Guard against direct ANSI SaveStringToFile calls for XML manifests
        if ($issText -match 'SaveStringToFile\s*\([^;\r\n]*(ManifestXml|PkgXml|PackageContents\.xml|ScioRevitMcp\.addin)') {
            $failures.Add("build/sutra-revit-mcp.iss calls ANSI SaveStringToFile directly for an XML manifest. Use SaveUtf8StringToFile / Utf8Encode instead.")
        }

        if ($issText -notmatch 'Utf8Encode\s*\(') {
            $failures.Add("build/sutra-revit-mcp.iss must use Utf8Encode when writing UTF-8 XML manifests.")
        }

        # Extract and validate Revit ManifestXml template
        $revitMatch = [regex]::Match($issText, '(?s)ManifestXml\s*:=\s*(.*?);\r?\n')
        if (-not $revitMatch.Success) {
            $failures.Add("Could not locate ManifestXml assignment in build/sutra-revit-mcp.iss.")
        }
        else {
            $revitXml = Expand-PascalStringExpression -Expression $revitMatch.Groups[1].Value -Substitutions @{
                "XmlEscape(AddBackslash(PayloadDir) + 'Scio.Revit.Host.dll')" = "C:\Users\Jos$([char]0x00E9) &amp; Co\AppData\Roaming\Autodesk\Revit\Addins\2025\Scio\Scio.Revit.Host.dll"
            }
            $revitDoc = Test-WellFormedUtf8Xml -Label "Inno Setup Revit ManifestXml" -XmlContent $revitXml -ExpectedRoot "RevitAddIns"
            if ($null -ne $revitDoc) {
                $addIn = $revitDoc.SelectSingleNode("/RevitAddIns/AddIn")
                if (-not $addIn -or -not $addIn.SelectSingleNode("Assembly") -or -not $addIn.SelectSingleNode("AddInId")) {
                    $failures.Add("Inno Setup Revit ManifestXml is missing required <AddIn>/<Assembly>/<AddInId> nodes.")
                }
                else {
                    Write-Host "  [OK] build/sutra-revit-mcp.iss -> ScioRevitMcp.addin template valid UTF-8 XML" -ForegroundColor Green
                }
            }
        }

        # Extract and validate AutoCAD ComponentsXml + PkgXml template
        $compMatch = [regex]::Match($issText, '(?s)\bComponentsXml\s*:=\s*ComponentsXml\s*\+\s*(.*?);\r?\n')
        $pkgMatch = [regex]::Match($issText, '(?s)\bPkgXml\s*:=\s*(.*?);\r?\n')
        if (-not $compMatch.Success -or -not $pkgMatch.Success) {
            $failures.Add("Could not locate ComponentsXml / PkgXml assignments in build/sutra-revit-mcp.iss.")
        }
        else {
            $sampleComponents = Expand-PascalStringExpression -Expression $compMatch.Groups[1].Value -Substitutions @{
                "YearStr"      = "2025"
                "SeriesIds[I]" = "R25.0"
                "{#AppVersion}" = "1.4.0"
            }
            $pkgXml = Expand-PascalStringExpression -Expression $pkgMatch.Groups[1].Value -Substitutions @{
                "ComponentsXml" = $sampleComponents
                "{#AppVersion}" = "1.4.0"
            }
            $pkgDoc = Test-WellFormedUtf8Xml -Label "Inno Setup CAD PkgXml" -XmlContent $pkgXml -ExpectedRoot "ApplicationPackage"
            if ($null -ne $pkgDoc) {
                $compNode = $pkgDoc.SelectSingleNode("/ApplicationPackage/Components/ComponentEntry")
                if (-not $compNode -or -not $compNode.Attributes["ModuleName"]) {
                    $failures.Add("Inno Setup CAD PkgXml is missing <Components>/<ComponentEntry ModuleName=...>.")
                }
                else {
                    Write-Host "  [OK] build/sutra-revit-mcp.iss -> CAD PackageContents.xml template valid UTF-8 XML" -ForegroundColor Green
                }
            }
        }

        # Extract and validate Navisworks NavisComponentsXml + NavisPkgXml template
        $navisCompMatch = [regex]::Match($issText, '(?s)\bNavisComponentsXml\s*:=\s*NavisComponentsXml\s*\+\s*(.*?);\r?\n')
        $navisPkgMatch = [regex]::Match($issText, '(?s)\bNavisPkgXml\s*:=\s*(.*?);\r?\n')
        if (-not $navisCompMatch.Success -or -not $navisPkgMatch.Success) {
            $failures.Add("Could not locate NavisComponentsXml / NavisPkgXml assignments in build/sutra-revit-mcp.iss.")
        }
        else {
            $sampleNavisComponents = Expand-PascalStringExpression -Expression $navisCompMatch.Groups[1].Value -Substitutions @{
                "YearStr"        = "2027"
                "NavisSeries[I]" = "Nw24"
                "{#AppVersion}"   = "1.5.1"
            }
            $navisPkgXml = Expand-PascalStringExpression -Expression $navisPkgMatch.Groups[1].Value -Substitutions @{
                "NavisComponentsXml" = $sampleNavisComponents
                "{#AppVersion}"       = "1.5.1"
            }
            $navisPkgDoc = Test-WellFormedUtf8Xml -Label "Inno Setup Navisworks NavisPkgXml" -XmlContent $navisPkgXml -ExpectedRoot "ApplicationPackage"
            if ($null -ne $navisPkgDoc) {
                $navisCompNode = $navisPkgDoc.SelectSingleNode("/ApplicationPackage/Components/ComponentEntry")
                if (-not $navisCompNode -or -not $navisCompNode.Attributes["ModuleName"]) {
                    $failures.Add("Inno Setup Navisworks NavisPkgXml is missing <Components>/<ComponentEntry ModuleName=...>.")
                }
                else {
                    Write-Host "  [OK] build/sutra-revit-mcp.iss -> Navisworks PackageContents.xml template valid UTF-8 XML" -ForegroundColor Green
                }
            }
        }
    }
}

# 2. Verify scripts/install-cad.ps1
$installCadPath = Join-Path $RepoRoot "scripts\install-cad.ps1"
if (Test-Path $installCadPath) {
    $cadScript = Test-StrictUtf8File -Path $installCadPath
    if ($null -ne $cadScript) {
        $hereMatch = [regex]::Match($cadScript, '(?s)\$pkgXml\s*=\s*@"\r?\n(.*?)\r?\n"@')
        if (-not $hereMatch.Success) {
            $failures.Add("Could not locate `$pkgXml here-string in scripts/install-cad.ps1.")
        }
        else {
            $sampleComp = "  <Components Description=`"Sutra CAD 2025 (AutoCAD &amp; Civil 3D)`">`r`n    <RuntimeRequirements OS=`"Win64`" Platform=`"AutoCAD|AutoCAD*|Civil3D`" SeriesMin=`"R25.0`" SeriesMax=`"R25.0`" />`r`n    <ComponentEntry AppName=`"SutraCad`" Version=`"1.0.0`" ModuleName=`"./Contents/2025/Scio.Cad.dll`" LoadOnAutoCADStartup=`"True`" />`r`n  </Components>"
            $rendered = $hereMatch.Groups[1].Value.Replace('$($componentsXml.ToString().TrimEnd())', $sampleComp)
            $doc = Test-WellFormedUtf8Xml -Label "scripts/install-cad.ps1 PackageContents.xml" -XmlContent $rendered -ExpectedRoot "ApplicationPackage"
            if ($null -ne $doc) {
                Write-Host "  [OK] scripts/install-cad.ps1 -> PackageContents.xml template valid UTF-8 XML" -ForegroundColor Green
            }
        }
    }
}

# 3. Verify install.ps1
$installRevitPath = Join-Path $RepoRoot "install.ps1"
if (Test-Path $installRevitPath) {
    $revitScript = Test-StrictUtf8File -Path $installRevitPath
    if ($null -ne $revitScript) {
        $hereMatch = [regex]::Match($revitScript, '(?s)\$manifest\s*=\s*@"\r?\n(.*?)\r?\n"@')
        if (-not $hereMatch.Success) {
            $failures.Add("Could not locate `$manifest here-string in install.ps1.")
        }
        else {
            $rendered = $hereMatch.Groups[1].Value.Replace('$escapedAssembly', "C:\Users\Jos$([char]0x00E9)\AppData\Roaming\Autodesk\Revit\Addins\2025\Scio\Scio.Revit.Host.dll")
            $doc = Test-WellFormedUtf8Xml -Label "install.ps1 ScioRevitMcp.addin" -XmlContent $rendered -ExpectedRoot "RevitAddIns"
            if ($null -ne $doc) {
                Write-Host "  [OK] install.ps1 -> ScioRevitMcp.addin template valid UTF-8 XML" -ForegroundColor Green
            }
        }
    }
}

# 4. Verify any staged .xml / .addin manifest files if StageDir is provided
if (-not [string]::IsNullOrWhiteSpace($StageDir) -and (Test-Path $StageDir)) {
    $stagedManifests = Get-ChildItem -Path $StageDir -Recurse -File -Include "*.addin", "PackageContents.xml" -ErrorAction SilentlyContinue
    foreach ($mf in $stagedManifests) {
        $content = Test-StrictUtf8File -Path $mf.FullName
        if ($null -ne $content) {
            $doc = Test-WellFormedUtf8Xml -Label $mf.FullName -XmlContent $content -ExpectedRoot ""
            if ($null -ne $doc) {
                Write-Host "  [OK] Staged manifest valid UTF-8 XML: $($mf.FullName)" -ForegroundColor Green
            }
        }
    }
}

if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "Manifest XML verification FAILED ($($failures.Count) error(s)):" -ForegroundColor Red
    foreach ($err in $failures) {
        Write-Host "  - $err" -ForegroundColor Red
    }
    throw "Manifest XML verification failed."
}

Write-Host "All XML manifests and templates verified cleanly (strict UTF-8 + well-formed XML)." -ForegroundColor Green
