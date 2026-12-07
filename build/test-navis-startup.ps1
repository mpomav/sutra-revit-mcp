<#
.SYNOPSIS
    Minimal per-year startup smoke test for Sutra — Navisworks Manage MCP (2024–2027).
.DESCRIPTION
    For each installed Navisworks Manage version in -Years:
      1. Verifies SutraNavis.bundle contains the year's Scio.Navisworks.dll and Newtonsoft.Json.dll.
      2. Launches Roamer.exe and waits for %USERPROFILE%\.scio\discovery\navis-<year>-<pid>.json.
      3. Calls scio_health over the Named Pipe and asserts success + navisworks_year match.
      4. Verifies %USERPROFILE%\.scio\logs\navisworks-plugin.log recorded startup with no [ERROR] for that PID.
      5. Cleanly closes Roamer.exe.
#>
[CmdletBinding()]
param(
    [int[]]$Years = @(2024, 2025, 2026, 2027),
    [int]$TimeoutSeconds = 45
)

$ErrorActionPreference = "Stop"

if (Get-Process -Name "Roamer" -ErrorAction SilentlyContinue) {
    throw "Navisworks Manage (Roamer.exe) is already running. Close all Navisworks windows before running the startup smoke test."
}

$dataRoot = if (-not [string]::IsNullOrWhiteSpace($env:SCIO_DATA_ROOT)) {
    $env:SCIO_DATA_ROOT
} else {
    Join-Path $env:USERPROFILE ".scio"
}
$logPath = Join-Path $dataRoot "logs\navisworks-plugin.log"
$bundleDir = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\SutraNavis.bundle"
$pkgPath = Join-Path $bundleDir "PackageContents.xml"

if (-not (Test-Path $pkgPath)) {
    throw "Missing SutraNavis.bundle manifest at $pkgPath. Run install.ps1 or the installer first."
}

$tested = 0
$failures = New-Object System.Collections.Generic.List[string]

foreach ($yr in $Years) {
    $roamerExe = "C:\Program Files\Autodesk\Navisworks Manage $yr\Roamer.exe"
    if (-not (Test-Path $roamerExe)) {
        Write-Host "  [SKIP] Navisworks Manage $yr not installed." -ForegroundColor DarkGray
        continue
    }

    $tested++
    Write-Host "=== Testing Navisworks Manage $yr startup ===" -ForegroundColor Cyan

    $yearDir = Join-Path $bundleDir "Contents\$yr"
    foreach ($dll in @("Scio.Navisworks.dll", "Newtonsoft.Json.dll")) {
        $dllPath = Join-Path $yearDir $dll
        if (-not (Test-Path $dllPath)) {
            $failures.Add("Navisworks ${yr}: missing $dllPath in SutraNavis.bundle.")
            continue
        }
    }

    $proc = $null
    try {
        $proc = Start-Process -FilePath $roamerExe -PassThru
        $pidTag = "[pid=$($proc.Id)]"
        $discPath = Join-Path $dataRoot "discovery\navis-$yr-$($proc.Id).json"
        $found = $false

        for ($i = 0; $i -lt $TimeoutSeconds; $i++) {
            Start-Sleep -Seconds 1
            if ($proc.HasExited) {
                $failures.Add("Navisworks ${yr} (pid=$($proc.Id)) exited prematurely with code $($proc.ExitCode).")
                break
            }
            if (Test-Path $discPath) {
                $found = $true
                break
            }
        }

        if (-not $found) {
            if (-not $proc.HasExited) {
                $failures.Add("Navisworks ${yr} (pid=$($proc.Id)): timed out after ${TimeoutSeconds}s waiting for $discPath.")
            }
            continue
        }

        $disc = Get-Content -LiteralPath $discPath -Raw | ConvertFrom-Json
        if ([string]$disc.year -ne [string]$yr) {
            $failures.Add("Navisworks ${yr}: discovery year mismatch (expected $yr, got '$($disc.year)').")
            continue
        }

        $pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", [string]$disc.pipe_name, [System.IO.Pipes.PipeDirection]::InOut)
        try {
            $pipe.Connect(5000)
            $reqJson = (@{ id = "smoke-$yr"; token = [string]$disc.auth_token; command = "scio_health"; params = @{} } | ConvertTo-Json -Compress) + "`n"
            $reqBytes = [System.Text.Encoding]::UTF8.GetBytes($reqJson)
            $pipe.Write($reqBytes, 0, $reqBytes.Length)
            $pipe.Flush()

            $sr = New-Object System.IO.StreamReader($pipe, [System.Text.Encoding]::UTF8)
            $respLine = $sr.ReadLine()
            if ([string]::IsNullOrWhiteSpace($respLine)) {
                $failures.Add("Navisworks ${yr}: empty scio_health response.")
                continue
            }
            $resp = $respLine | ConvertFrom-Json
            if (-not $resp.success -or $resp.data.status -ne "ok" -or [string]$resp.data.navisworks_year -ne [string]$yr) {
                $failures.Add("Navisworks ${yr}: unexpected scio_health response: $respLine")
                continue
            }
        }
        finally {
            $pipe.Dispose()
        }

        if (-not (Test-Path $logPath)) {
            $failures.Add("Navisworks ${yr}: missing plugin log at $logPath.")
            continue
        }

        $pidLines = @(Get-Content -LiteralPath $logPath | Where-Object { $_.Contains($pidTag) })
        if ($pidLines.Count -eq 0) {
            $failures.Add("Navisworks ${yr}: no log entries found for $pidTag in $logPath.")
            continue
        }
        $errLines = @($pidLines | Where-Object { $_.Contains("[ERROR]") })
        if ($errLines.Count -gt 0) {
            $failures.Add("Navisworks ${yr}: plugin logged ERROR entries: $($errLines -join ' | ')")
            continue
        }

        Write-Host "  [PASS] Navisworks Manage $yr (pid=$($proc.Id), pipe=$($disc.pipe_name), ver=$($disc.addin_version))" -ForegroundColor Green
    }
    finally {
        if ($null -ne $proc -and -not $proc.HasExited) {
            $null = $proc.CloseMainWindow()
            if (-not $proc.WaitForExit(8000)) {
                Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

if ($tested -eq 0) {
    Write-Host "No installed Navisworks Manage versions found in ($($Years -join ', '))." -ForegroundColor Yellow
    exit 0
}

if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "Navisworks startup smoke test FAILED ($($failures.Count) failure(s)):" -ForegroundColor Red
    foreach ($f in $failures) {
        Write-Host "  - $f" -ForegroundColor Red
    }
    throw "Navisworks startup smoke test failed."
}

Write-Host "All $tested installed Navisworks Manage version(s) passed startup smoke test." -ForegroundColor Green
