<#
.SYNOPSIS
    Runs an unattended Sutra multi-model batch job via scio-revit-mcp.exe (MCP stdio).
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\run-sutra-batch.ps1 -ManifestPath .\docs\examples\batch-job.example.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ManifestPath,
    [string]$ServerExe = "$env:LOCALAPPDATA\Programs\Scio\MCP\server\scio-revit-mcp.exe",
    [switch]$PlanOnly
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $ManifestPath)) {
    throw "Batch manifest not found: $ManifestPath"
}
if (-not (Test-Path -LiteralPath $ServerExe)) {
    throw "Sutra MCP server executable not found: $ServerExe"
}

$resolvedManifest = (Resolve-Path -LiteralPath $ManifestPath).Path
$op = if ($PlanOnly) { "plan" } else { "run" }

$initReq = @{
    jsonrpc = "2.0"
    id      = 1
    method  = "initialize"
    params  = @{
        protocolVersion = "2025-03-26"
        capabilities    = @{}
        clientInfo      = @{ name = "sutra-batch-cli"; version = "1.0" }
    }
} | ConvertTo-Json -Compress -Depth 6

$callReq = @{
    jsonrpc = "2.0"
    id      = 2
    method  = "tools/call"
    params  = @{
        name      = "scio_batch_queue"
        arguments = @{
            operation     = $op
            manifest_path = $resolvedManifest
        }
    }
} | ConvertTo-Json -Compress -Depth 6

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $ServerExe
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.CreateNoWindow = $true
$psi.Environment["SCIO_SCHEMA_MODE"] = "full"

$proc = [System.Diagnostics.Process]::Start($psi)
try {
    $proc.StandardInput.WriteLine($initReq)
    $proc.StandardInput.WriteLine($callReq)
    $proc.StandardInput.Close()

    $stdout = $proc.StandardOutput.ReadToEnd()
    $stderr = $proc.StandardError.ReadToEnd()
    $proc.WaitForExit()

    $lines = @($stdout -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    $callLine = $lines | Where-Object { $_ -match '"id"\s*:\s*2' } | Select-Object -Last 1
    if (-not $callLine) {
        Write-Error "No JSON-RPC response received from scio_batch_queue. Stderr: $stderr"
        exit 1
    }

    $resp = $callLine | ConvertFrom-Json
    $payload = $resp.result.structuredContent
    Write-Output ($payload | ConvertTo-Json -Depth 10)

    if (-not $payload.ok -or ($payload.data.failed -gt 0)) {
        exit 2
    }
}
finally {
    if (-not $proc.HasExited) { $proc.Kill() }
    $proc.Dispose()
}
