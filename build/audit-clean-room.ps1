<#
.SYNOPSIS
    Repository hygiene, security invariant, and optional clean-room similarity audit for Sutra — Revit MCP.
.DESCRIPTION
    Always-on checks (run in CI):
      1. No unauthenticated HTTP/CORS listeners in src/ (local-first Named Pipe + stdio invariant).
      2. No hardcoded local developer paths (C:\PROG\, C:\Users\) in src/.
      3. Declarative [ScioTool] inventory sanity (non-empty, zero duplicate tool names).

    Optional checks (explicitly reported as SKIPPED when not configured):
      4. -ForbiddenPatterns: case-insensitive regex scan across repository source files.
      5. -ReferenceRoot: exact SHA-256 hash check AND normalized token-shingle (5-gram Jaccard)
         similarity check against a local reference checkout (resilient to whitespace, comment,
         namespace, and identifier renames). Pass -FailOnReferenceMatch to fail on un-allowlisted hits.
#>
[CmdletBinding()]
param(
    [string]$Root = "",
    [string[]]$ForbiddenPatterns = @(),
    [string]$ReferenceRoot = "",
    [double]$SimilarityThreshold = 0.80,
    [string[]]$AllowList = @(),
    [switch]$FailOnReferenceMatch
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($Root)) {
    $Root = Split-Path -Parent $PSScriptRoot
}

function Get-NormalizedTokenShingles {
    param([string]$Text, [int]$K = 5)
    # Strip block comments, line comments, and string literals so formatting/comments/strings don't hide structure
    $clean = [regex]::Replace($Text, '/\*[\s\S]*?\*/', ' ')
    $clean = [regex]::Replace($clean, '//[^\r\n]*', ' ')
    $clean = [regex]::Replace($clean, '@"([^"]|"")*"', ' STR ')
    $clean = [regex]::Replace($clean, '"([^"\\]|\\.)*"', ' STR ')
    $clean = [regex]::Replace($clean, '^\s*(using|namespace)\s+[^\r\n;]+;?', ' ', [System.Text.RegularExpressions.RegexOptions]::Multiline)

    # Extract C# structural tokens (keywords, operators, punctuation; normalize non-keyword identifiers to ID)
    $keywords = [System.Collections.Generic.HashSet[string]]::new([string[]]@(
        'abstract','as','async','await','base','bool','break','byte','case','catch','char','checked',
        'class','const','continue','decimal','default','delegate','do','double','else','enum','event',
        'explicit','extern','false','finally','fixed','float','for','foreach','goto','if','implicit',
        'in','int','interface','internal','is','lock','long','new','null','object','operator','out',
        'override','params','private','protected','public','readonly','ref','return','sbyte','sealed',
        'short','sizeof','stackalloc','static','string','struct','switch','this','throw','true','try',
        'typeof','uint','ulong','unchecked','unsafe','ushort','using','var','virtual','void','volatile','while'
    ), [System.StringComparer]::Ordinal)

    $matches = [regex]::Matches($clean, '[A-Za-z_][A-Za-z0-9_]*|[0-9]+|==|!=|<=|>=|=>|&&|\|\||[{}\(\)\[\];,.+\-*/%<>!&|^~?:=]')
    $tokens = [System.Collections.Generic.List[string]]::new($matches.Count)
    foreach ($m in $matches) {
        $v = $m.Value
        if ($v -match '^[A-Za-z_]') {
            if ($keywords.Contains($v)) { $tokens.Add($v) } else { $tokens.Add('ID') }
        } elseif ($v -match '^[0-9]') {
            $tokens.Add('NUM')
        } else {
            $tokens.Add($v)
        }
    }

    $set = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    if ($tokens.Count -lt $K) { return $set }
    for ($i = 0; $i -le $tokens.Count - $K; $i++) {
        $shingle = $tokens[$i] + '|' + $tokens[$i+1] + '|' + $tokens[$i+2] + '|' + $tokens[$i+3] + '|' + $tokens[$i+4]
        [void]$set.Add($shingle)
    }
    return $set
}

function Get-JaccardSimilarity {
    param(
        [System.Collections.Generic.HashSet[string]]$A,
        [System.Collections.Generic.HashSet[string]]$B
    )
    if ($A.Count -eq 0 -or $B.Count -eq 0) { return 0.0 }
    $small = if ($A.Count -le $B.Count) { $A } else { $B }
    $large = if ($A.Count -le $B.Count) { $B } else { $A }
    $inter = 0
    foreach ($item in $small) {
        if ($large.Contains($item)) { $inter++ }
    }
    $union = $A.Count + $B.Count - $inter
    if ($union -eq 0) { return 0.0 }
    return [double]$inter / [double]$union
}

Write-Host "=== Sutra — Revit MCP Hygiene & Provenance Audit ===" -ForegroundColor Cyan

$failures = [System.Collections.Generic.List[string]]::new()

# 1. Gather repository source files
$sourceFiles = Get-ChildItem -Path $Root -Recurse -File | Where-Object {
    $_.FullName -notmatch "\\(\.git|bin|obj)\\" -and $_.Extension -in @(".cs",".csproj",".props",".md",".ps1",".py",".json",".slnx")
}
$srcCsFiles = $sourceFiles | Where-Object { $_.Extension -eq ".cs" -and $_.FullName -match "\\src\\" }
Write-Host "Scanned $($sourceFiles.Count) source files ($($srcCsFiles.Count) C# files in src/)."

# 2. Always-on invariant: no unauthenticated HTTP/CORS servers in src/
$httpHits = $srcCsFiles | Select-String -Pattern '\bHttpListener\b|Access-Control-Allow-Origin' -CaseSensitive:$false
Write-Host "Local-first invariant (no HttpListener/CORS in src/): $($httpHits.Count) violations" -ForegroundColor ($(if ($httpHits.Count -eq 0) { "Green" } else { "Red" }))
foreach ($hit in $httpHits) {
    Write-Host "  VIOLATION: $($hit.Path):$($hit.LineNumber): $($hit.Line.Trim())" -ForegroundColor Red
}
if ($httpHits.Count -gt 0) { $failures.Add("Local-first HTTP/CORS invariant violated ($($httpHits.Count) hit(s)).") }

# 3. Always-on invariant: no hardcoded local developer paths in src/
$localPathHits = $srcCsFiles | Select-String -Pattern 'C:\\PROG\\|C:\\Users\\(?!<user>)[A-Za-z0-9._-]+\\' -CaseSensitive:$false
Write-Host "Portability invariant (no hardcoded dev paths in src/): $($localPathHits.Count) violations" -ForegroundColor ($(if ($localPathHits.Count -eq 0) { "Green" } else { "Red" }))
foreach ($hit in $localPathHits) {
    Write-Host "  VIOLATION: $($hit.Path):$($hit.LineNumber): $($hit.Line.Trim())" -ForegroundColor Red
}
if ($localPathHits.Count -gt 0) { $failures.Add("Hardcoded developer paths found in src/ ($($localPathHits.Count) hit(s)).") }

# 4. Always-on invariant: [ScioTool] inventory sanity & uniqueness
$toolMatches = $srcCsFiles | Select-String -Pattern '\[ScioTool\("([^"]+)"' -AllMatches
$allTools = @($toolMatches | ForEach-Object { $_.Matches | ForEach-Object { $_.Groups[1].Value } })
$uniqueTools = @($allTools | Sort-Object -Unique)
$duplicateTools = @($allTools | Group-Object | Where-Object { $_.Count -gt 1 })
Write-Host "Declarative [ScioTool] commands: $($uniqueTools.Count) unique ($($duplicateTools.Count) duplicates)" -ForegroundColor ($(if ($uniqueTools.Count -gt 0 -and $duplicateTools.Count -eq 0) { "Green" } else { "Red" }))
foreach ($dup in $duplicateTools) {
    Write-Host "  DUPLICATE [ScioTool]: $($dup.Name) ($($dup.Count) declarations)" -ForegroundColor Red
}
if ($uniqueTools.Count -eq 0) { $failures.Add("No [ScioTool] declarations found in src/.") }
if ($duplicateTools.Count -gt 0) { $failures.Add("Duplicate [ScioTool] declarations found ($($duplicateTools.Count)).") }

# 5. Optional: Forbidden pattern scan
$activePatterns = @(
    $ForbiddenPatterns |
    ForEach-Object { $_ -split ',' } |
    ForEach-Object { $_.Trim() } |
    Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
    Sort-Object -Unique
)
if ($activePatterns.Count -eq 0) {
    Write-Host "Forbidden pattern scan: SKIPPED (pass -ForbiddenPatterns to enable)" -ForegroundColor DarkYellow
} else {
    $patternHits = @()
    foreach ($f in $sourceFiles) {
        if ($f.Name -eq "audit-clean-room.ps1") { continue }
        foreach ($pat in $activePatterns) {
            $m = Select-String -Path $f.FullName -Pattern $pat -CaseSensitive:$false
            if ($m) { $patternHits += $m }
        }
    }
    Write-Host "Forbidden pattern matches ($($activePatterns.Count) pattern(s)): $($patternHits.Count)" -ForegroundColor ($(if ($patternHits.Count -eq 0) { "Green" } else { "Red" }))
    foreach ($hit in $patternHits) {
        Write-Host "  HIT: $($hit.Path):$($hit.LineNumber): $($hit.Line.Trim())" -ForegroundColor Red
    }
    if ($patternHits.Count -gt 0) { $failures.Add("Forbidden patterns matched ($($patternHits.Count) hit(s)).") }
}

# 6. Optional: Reference comparison (exact SHA-256 + normalized 5-gram token similarity)
if ([string]::IsNullOrWhiteSpace($ReferenceRoot)) {
    Write-Host "Reference similarity scan: SKIPPED (pass -ReferenceRoot to enable)" -ForegroundColor DarkYellow
} elseif (-not (Test-Path $ReferenceRoot)) {
    $failures.Add("ReferenceRoot not found: $ReferenceRoot")
} else {
    $normalizedAllow = @(
        $AllowList |
        ForEach-Object { $_ -split ',' } |
        ForEach-Object { $_.Trim() } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    )
    $allowSet = [System.Collections.Generic.HashSet[string]]::new([string[]]$normalizedAllow, [System.StringComparer]::OrdinalIgnoreCase)
    $currentEntries = @()
    $currentHashes = @{}
    foreach ($f in $srcCsFiles) {
        $text = Get-Content -Path $f.FullName -Raw
        $hash = (Get-FileHash -Path $f.FullName -Algorithm SHA256).Hash
        $currentHashes[$hash] = $f
        $currentEntries += [PSCustomObject]@{
            File = $f
            Hash = $hash
            Shingles = (Get-NormalizedTokenShingles -Text $text)
        }
    }

    $refSrc = Join-Path $ReferenceRoot "src"
    $refPath = if (Test-Path $refSrc) { $refSrc } else { $ReferenceRoot }
    $refCs = Get-ChildItem -Path $refPath -Recurse -Filter "*.cs" | Where-Object { $_.FullName -notmatch "\\(\.git|bin|obj)\\" }

    $hashCollisions = @()
    $similarHits = @()

    foreach ($rf in $refCs) {
        $hr = (Get-FileHash -Path $rf.FullName -Algorithm SHA256).Hash
        if ($currentHashes.ContainsKey($hr)) {
            $curFile = $currentHashes[$hr]
            $isAllowed = $allowSet.Contains($curFile.Name)
            $hashCollisions += [PSCustomObject]@{ Reference = $rf.Name; Current = $curFile.Name; Allowed = $isAllowed }
            continue
        }

        $refText = Get-Content -Path $rf.FullName -Raw
        $refShingles = Get-NormalizedTokenShingles -Text $refText
        if ($refShingles.Count -lt 25) { continue }

        foreach ($ce in $currentEntries) {
            if ($ce.Shingles.Count -lt 25) { continue }
            $sim = Get-JaccardSimilarity -A $refShingles -B $ce.Shingles
            if ($sim -ge $SimilarityThreshold) {
                $isAllowed = $allowSet.Contains($ce.File.Name)
                $similarHits += [PSCustomObject]@{
                    Reference = $rf.Name
                    Current = $ce.File.Name
                    Similarity = [math]::Round($sim, 3)
                    Allowed = $isAllowed
                }
            }
        }
    }

    Write-Host "Reference exact SHA-256 matches: $($hashCollisions.Count)" -ForegroundColor Cyan
    foreach ($c in $hashCollisions) {
        $tag = if ($c.Allowed) { " [allowlisted]" } else { "" }
        Write-Host "  - [SHA256] $($c.Reference) -> $($c.Current)$tag"
    }

    Write-Host "Reference normalized token-shingle matches (>= $SimilarityThreshold): $($similarHits.Count)" -ForegroundColor Cyan
    foreach ($s in ($similarHits | Sort-Object Similarity -Descending)) {
        $tag = if ($s.Allowed) { " [allowlisted]" } else { "" }
        Write-Host "  - [SIM=$($s.Similarity)] $($s.Reference) -> $($s.Current)$tag"
    }

    $unallowedCount = @($hashCollisions | Where-Object { -not $_.Allowed }).Count + @($similarHits | Where-Object { -not $_.Allowed }).Count
    if ($FailOnReferenceMatch -and $unallowedCount -gt 0) {
        $failures.Add("Reference similarity audit found $unallowedCount un-allowlisted match(es).")
    }
}

if ($failures.Count -gt 0) {
    Write-Host "`nAudit FAILED:" -ForegroundColor Red
    foreach ($msg in $failures) { Write-Host "  - $msg" -ForegroundColor Red }
    throw "Audit failed ($($failures.Count) error(s))."
}

Write-Host "Audit PASSED." -ForegroundColor Green
