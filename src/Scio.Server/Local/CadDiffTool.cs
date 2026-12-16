using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    /// <summary>
    /// Compares two CAD drawings (two .dwg files via accoreconsole, two exported CSVs/JSON snapshots,
    /// or two live AutoCAD/Civil 3D sessions via PID) by normalized text content and layer,
    /// detecting duplicate sheets/entries and reporting added, removed, and layer-changed items.
    /// Writes full diff CSV + JSON to %USERPROFILE%\.scio\salidas\cad_diff\.
    /// </summary>
    public static class CadDiffTool
    {
        public sealed class CadTextRecord
        {
            public string Handle { get; set; } = string.Empty;
            public string RawText { get; set; } = string.Empty;
            public string NormalizedText { get; set; } = string.Empty;
            public string Layer { get; set; } = string.Empty;
            public string BlockName { get; set; } = string.Empty;
            public double Length { get; set; }
            public double Area { get; set; }
            public double XMm { get; set; }
            public double YMm { get; set; }
            public double X0 { get; set; }
            public double Y0 { get; set; }
            public double X1 { get; set; }
            public double Y1 { get; set; }
            public string Kind { get; set; } = "TEXT";
        }

        public static async Task<JObject> HandleAsync(
            ServerToolRegistry? registry,
            JObject? args,
            CancellationToken ct,
            string? outputDirOverride = null)
        {
            ct.ThrowIfCancellationRequested();
            args = args ?? new JObject();

            // Fast path: if path_a & path_b (or .dwg paths) are provided and a live AutoCAD/Civil 3D session
            // is running, execute native in-process side-database diff (cad_diff) with zero UI open and < 5 KB output.
            string? pathA = args.Value<string>("path_a") ?? args.Value<string>("baseline_dwg") ?? (args["a"]?.Type == JTokenType.String ? args.Value<string>("a") : null);
            string? pathB = args.Value<string>("path_b") ?? args.Value<string>("revised_dwg") ?? (args["b"]?.Type == JTokenType.String ? args.Value<string>("b") : null);
            if (registry != null &&
                !string.IsNullOrWhiteSpace(pathA) && !string.IsNullOrWhiteSpace(pathB) &&
                pathA!.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase) &&
                pathB!.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
            {
                var cadBeacon = registry.ResolveCadTarget(out _, explicitHostFilter: args.Value<string>("session_host"), explicitPid: args.Value<int?>("session_pid"));
                if (cadBeacon != null)
                {
                    var sideArgs = (JObject)args.DeepClone();
                    sideArgs["path_a"] = pathA;
                    sideArgs["path_b"] = pathB;
                    var cadClient = new Scio.Ipc.CadPipeClient(cadBeacon);
                    var req = new ToolRequest
                    {
                        RequestId = Guid.NewGuid().ToString("N"),
                        Tool = "scio_cad_diff",
                        Arguments = sideArgs,
                        TimeoutMs = 120_000
                    };
                    var resp = await cadClient.SendAsync("cad_diff", req, connectTimeoutMs: 5000, ct: ct).ConfigureAwait(false);
                    if (resp.Ok && resp.Data is JObject sideData)
                        return sideData;
                    throw new ToolRefusalException($"In-process cad_diff failed: {resp.Error?.Message ?? resp.Summary}");
                }
            }

            bool normalizeSymbols = args.Value<bool?>("normalize_symbols") ?? true;
            bool normalizeXrefPrefix = args.Value<bool?>("normalize_xref_prefix") ?? false;
            bool ignoreCase = args.Value<bool?>("ignore_case") ?? true;
            bool dedupeWithinFile = args.Value<bool?>("dedupe_within_file") ?? true;
            double dupMinDistMm = Math.Max(100.0, args.Value<double?>("duplicate_min_distance_mm") ?? 5000.0);
            int maxItems = Math.Max(10, Math.Min(2000, args.Value<int?>("max_items") ?? 50));
            string layerMatch = (args.Value<string>("layer_match") ?? "contains").Trim().ToLowerInvariant();
            var layerInclude = (args["layers_include"] as JArray ?? args["layers"] as JArray)?
                .Select(t => t?.ToString()?.Trim() ?? string.Empty)
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList() ?? new List<string>();
            var layerExclude = (args["layers_exclude"] as JArray)?
                .Select(t => t?.ToString()?.Trim() ?? string.Empty)
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList() ?? new List<string>();
            var ignorePatterns = (args["ignore_patterns"] as JArray)?
                .Select(t => t?.ToString() ?? string.Empty)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.Compiled))
                .ToList() ?? new List<Regex>();

            var baseLoaded = await LoadSourceAsync(registry, args, "baseline", "a", normalizeSymbols, ct).ConfigureAwait(false);
            var revLoaded = await LoadSourceAsync(registry, args, "revised", "b", normalizeSymbols, ct).ConfigureAwait(false);

            if (normalizeXrefPrefix)
            {
                foreach (var r in baseLoaded.Records)
                {
                    r.Layer = CadXrefNormalizer.StripXrefPrefix(r.Layer);
                    r.BlockName = CadXrefNormalizer.StripXrefPrefix(r.BlockName);
                }
                foreach (var r in revLoaded.Records)
                {
                    r.Layer = CadXrefNormalizer.StripXrefPrefix(r.Layer);
                    r.BlockName = CadXrefNormalizer.StripXrefPrefix(r.BlockName);
                }
            }

            string diffMode = (args.Value<string>("mode") ?? "auto").Trim().ToLowerInvariant();
            double? posTolM = args.Value<double?>("position_tolerance_m");
            double? posTolMm = args.Value<double?>("position_tolerance_mm");
            double moveTol = posTolM.HasValue
                ? Math.Max(0.001, posTolM.Value * 1000.0)
                : (posTolMm.HasValue
                    ? Math.Max(0.001, posTolMm.Value)
                    : Math.Max(0.001, args.Value<double?>("move_tolerance_mm") ?? args.Value<double?>("move_tolerance") ?? 1.0));
            var baseFiltered = FilterRecords(baseLoaded.Records, layerInclude, layerExclude, layerMatch, ignorePatterns);
            var revFiltered = FilterRecords(revLoaded.Records, layerInclude, layerExclude, layerMatch, ignorePatterns);

            string outDir = string.IsNullOrWhiteSpace(outputDirOverride)
                ? Path.Combine(ScioPaths.SalidasDir(), "cad_diff")
                : outputDirOverride!;
            Directory.CreateDirectory(outDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

            // T02 punto 6: fast handle-based diff if >= 80% of handles match (or mode == "handle")
            if (diffMode == "handle" || (diffMode == "auto" && CanUseHandleDiff(baseFiltered, revFiltered, out double overlapRatio) && overlapRatio >= 0.80))
            {
                var hDiff = ComputeHandleDiff(baseLoaded.Label, baseFiltered, revLoaded.Label, revFiltered, moveTol, maxItems);
                string hCsvPath = Path.Combine(outDir, $"cad_diff_handle_{stamp}.csv");
                string hJsonPath = Path.Combine(outDir, $"cad_diff_handle_{stamp}.json");
                WriteHandleDiffCsv(hCsvPath, hDiff.AllChanges);
                hDiff.Summary["csv_path"] = hCsvPath;
                hDiff.Summary["json_path"] = hJsonPath;
                File.WriteAllText(hJsonPath, hDiff.Summary.ToString(Formatting.Indented), Encoding.UTF8);
                return hDiff.Summary;
            }

            var diff = ComputeDiff(
                baseLoaded.Label,
                baseFiltered,
                revLoaded.Label,
                revFiltered,
                ignoreCase,
                dedupeWithinFile,
                dupMinDistMm,
                maxItems);

            string csvPath = Path.Combine(outDir, $"cad_diff_{stamp}.csv");
            string jsonPath = Path.Combine(outDir, $"cad_diff_{stamp}.json");

            WriteDiffCsv(csvPath, diff.AllChanges);
            diff.Summary["csv_path"] = csvPath;
            diff.Summary["json_path"] = jsonPath;
            File.WriteAllText(jsonPath, diff.Summary.ToString(Formatting.Indented), Encoding.UTF8);

            return diff.Summary;
        }

        /// <summary>
        /// Normalizes AutoCAD text: %%C/%%c -> Ø, %%D -> °, %%P -> ±, strips MText formatting codes,
        /// and collapses whitespace.
        /// </summary>
        public static string NormalizeCadText(string? raw, bool normalizeSymbols = true)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw!;
            if (normalizeSymbols)
            {
                s = s.Replace("%%c", "Ø").Replace("%%C", "Ø")
                     .Replace("\u2205", "Ø")
                     .Replace("%%d", "°").Replace("%%D", "°")
                     .Replace("%%p", "±").Replace("%%P", "±")
                     .Replace("\\U+2205", "Ø").Replace("\\u+2205", "Ø")
                     .Replace("\\U+00B0", "°").Replace("\\u+00b0", "°")
                     .Replace("\\U+00B1", "±").Replace("\\u+00b1", "±");
            }
            s = s.Replace("\\P", " ").Replace("\\p", " ")
                 .Replace("\r\n", " ").Replace("\r", " ").Replace("\n", " ");
            // Strip common MText inline format codes like \fArial|b0; \H1.5x; \C1; \A1;
            s = Regex.Replace(s, @"\\[A-Za-z][^;\\{}]*;", string.Empty);
            s = s.Replace("{", string.Empty).Replace("}", string.Empty);
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s;
        }

        public sealed class DiffChangeRow
        {
            public string Status { get; set; } = string.Empty; // added | removed | layer_changed | count_changed
            public string EstadoEs { get; set; } = string.Empty; // agregado | quitado | conteo_distinto | capa_cambiada
            public string Family { get; set; } = "notas"; // armado | secciones | etiquetas | notas
            public string Layer { get; set; } = string.Empty;
            public string PreviousLayer { get; set; } = string.Empty;
            public string Text { get; set; } = string.Empty;
            public int CountA { get; set; }
            public int CountB { get; set; }
            public int DeltaCount { get; set; }
            public string LaminaRef { get; set; } = string.Empty;
        }

        public static string ClassifyTextFamily(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "notas";
            if (text.IndexOf('Ø') >= 0 || text.IndexOf('@') >= 0 || Regex.IsMatch(text, @"\b\d+\s*#\s*\d+"))
                return "armado";
            if (Regex.IsMatch(text, @"\b\d+(?:\.\d+)?\s*[xX×]\s*\d+(?:\.\d+)?\b"))
                return "secciones";
            if (Regex.IsMatch(text, @"\b(?:VP|VS|VB|V|C|Z|PL|P|M|E|L)-?\d+", RegexOptions.IgnoreCase))
                return "etiquetas";
            return "notas";
        }

        public sealed class DiffResult
        {
            public JObject Summary { get; set; } = new JObject();
            public List<DiffChangeRow> AllChanges { get; set; } = new List<DiffChangeRow>();
        }

        public static DiffResult ComputeDiff(
            string baselineLabel,
            List<CadTextRecord> baselineRecords,
            string revisedLabel,
            List<CadTextRecord> revisedRecords,
            bool ignoreCase = true,
            bool dedupeWithinFile = true,
            double dupMinDistMm = 5000.0,
            int maxItems = 200)
        {
            var cmp = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

            var baseDups = DetectDuplicateContent(baselineRecords, cmp, dupMinDistMm);
            var revDups = DetectDuplicateContent(revisedRecords, cmp, dupMinDistMm);

            var baseWork = dedupeWithinFile ? Deduplicate(baselineRecords, cmp) : baselineRecords;
            var revWork = dedupeWithinFile ? Deduplicate(revisedRecords, cmp) : revisedRecords;

            // Count by (layer, normalizedText)
            var baseByKey = new Dictionary<(string Layer, string Text), (string DisplayText, int Count)>();
            var revByKey = new Dictionary<(string Layer, string Text), (string DisplayText, int Count)>();

            var baseByText = new Dictionary<string, HashSet<string>>(cmp);
            var revByText = new Dictionary<string, HashSet<string>>(cmp);

            foreach (var r in baseWork)
            {
                if (string.IsNullOrWhiteSpace(r.NormalizedText)) continue;
                string lk = r.Layer.ToUpperInvariant();
                string tk = ignoreCase ? r.NormalizedText.ToUpperInvariant() : r.NormalizedText;
                var key = (lk, tk);
                baseByKey[key] = baseByKey.TryGetValue(key, out var cur) ? (cur.DisplayText, cur.Count + 1) : (r.NormalizedText, 1);

                if (!baseByText.TryGetValue(r.NormalizedText, out var lset))
                    baseByText[r.NormalizedText] = lset = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                lset.Add(r.Layer);
            }

            foreach (var r in revWork)
            {
                if (string.IsNullOrWhiteSpace(r.NormalizedText)) continue;
                string lk = r.Layer.ToUpperInvariant();
                string tk = ignoreCase ? r.NormalizedText.ToUpperInvariant() : r.NormalizedText;
                var key = (lk, tk);
                revByKey[key] = revByKey.TryGetValue(key, out var cur) ? (cur.DisplayText, cur.Count + 1) : (r.NormalizedText, 1);

                if (!revByText.TryGetValue(r.NormalizedText, out var lset))
                    revByText[r.NormalizedText] = lset = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                lset.Add(r.Layer);
            }

            // Preserve original layer casing
            var layerDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in baseWork.Concat(revWork))
                if (!layerDisplay.ContainsKey(r.Layer)) layerDisplay[r.Layer] = r.Layer;

            var changes = new List<DiffChangeRow>();
            var allKeys = new HashSet<(string Layer, string Text)>(baseByKey.Keys);
            foreach (var k in revByKey.Keys) allKeys.Add(k);

            var byLayerStats = new Dictionary<string, (int BaseCnt, int RevCnt, int Added, int Removed)>(StringComparer.OrdinalIgnoreCase);

            void AddLayerStat(string layerKey, int b, int rv, int ad, int rm)
            {
                string disp = layerDisplay.TryGetValue(layerKey, out var d) ? d : layerKey;
                if (!byLayerStats.TryGetValue(disp, out var cur))
                    cur = (0, 0, 0, 0);
                byLayerStats[disp] = (cur.BaseCnt + b, cur.RevCnt + rv, cur.Added + ad, cur.Removed + rm);
            }

            foreach (var key in allKeys)
            {
                baseByKey.TryGetValue(key, out var bVal);
                revByKey.TryGetValue(key, out var rVal);
                string dispLayer = layerDisplay.TryGetValue(key.Layer, out var dl) ? dl : key.Layer;
                string dispText = !string.IsNullOrEmpty(rVal.DisplayText) ? rVal.DisplayText : bVal.DisplayText;

                int delta = rVal.Count - bVal.Count;
                AddLayerStat(dispLayer, bVal.Count, rVal.Count, delta > 0 ? delta : 0, delta < 0 ? -delta : 0);

                if (delta > 0)
                {
                    // Check if same text existed on another layer in baseline and was removed there
                    bool movedFromOther = baseByText.TryGetValue(dispText, out var prevLayers) &&
                                          !prevLayers.Contains(dispLayer) &&
                                          prevLayers.Any(pl => !revByText.TryGetValue(dispText, out var rl) || !rl.Contains(pl));
                    bool isCountDiff = bVal.Count > 0 && !movedFromOther;
                    changes.Add(new DiffChangeRow
                    {
                        Status = movedFromOther ? "layer_changed" : "added",
                        EstadoEs = movedFromOther ? "capa_cambiada" : (isCountDiff ? "conteo_distinto" : "agregado"),
                        Family = ClassifyTextFamily(dispText),
                        Layer = dispLayer,
                        PreviousLayer = movedFromOther ? string.Join(";", prevLayers!) : string.Empty,
                        Text = dispText,
                        CountA = bVal.Count,
                        CountB = rVal.Count,
                        DeltaCount = delta
                    });
                }
                else if (delta < 0)
                {
                    bool movedToOther = revByText.TryGetValue(dispText, out var nextLayers) &&
                                        !nextLayers.Contains(dispLayer) &&
                                        nextLayers.Any(nl => !baseByText.TryGetValue(dispText, out var bl) || !bl.Contains(nl));
                    if (!movedToOther)
                    {
                        bool isCountDiff = rVal.Count > 0;
                        changes.Add(new DiffChangeRow
                        {
                            Status = "removed",
                            EstadoEs = isCountDiff ? "conteo_distinto" : "quitado",
                            Family = ClassifyTextFamily(dispText),
                            Layer = dispLayer,
                            Text = dispText,
                            CountA = bVal.Count,
                            CountB = rVal.Count,
                            DeltaCount = -delta
                        });
                    }
                }
            }

            var addedList = changes.Where(c => c.Status == "added").OrderBy(c => c.Layer).ThenBy(c => c.Text).ToList();
            var removedList = changes.Where(c => c.Status == "removed").OrderBy(c => c.Layer).ThenBy(c => c.Text).ToList();
            var movedList = changes.Where(c => c.Status == "layer_changed").OrderBy(c => c.Layer).ThenBy(c => c.Text).ToList();

            var byLayerArr = new JArray(
                byLayerStats.OrderByDescending(kv => kv.Value.Added + kv.Value.Removed)
                    .ThenBy(kv => kv.Key)
                    .Select(kv => new JObject
                    {
                        ["layer"] = kv.Key,
                        ["baseline_count"] = kv.Value.BaseCnt,
                        ["revised_count"] = kv.Value.RevCnt,
                        ["added"] = kv.Value.Added,
                        ["removed"] = kv.Value.Removed
                    }));

            var byFamilyObj = new JObject();
            foreach (string fam in new[] { "armado", "secciones", "etiquetas", "notas" })
            {
                var famRows = changes.Where(c => c.Family == fam)
                    .OrderByDescending(c => c.DeltaCount)
                    .ThenBy(c => c.Text)
                    .Take(Math.Min(50, maxItems))
                    .Select(c => new JArray(c.EstadoEs, c.Text, c.CountA, c.CountB, c.Layer));
                byFamilyObj[fam] = new JArray(famRows);
            }

            var summary = new JObject
            {
                ["baseline"] = baselineLabel,
                ["revised"] = revisedLabel,
                ["baseline_total_raw"] = baselineRecords.Count,
                ["revised_total_raw"] = revisedRecords.Count,
                ["baseline_compared"] = baseWork.Count,
                ["revised_compared"] = revWork.Count,
                ["dedupe_within_file"] = dedupeWithinFile,
                ["added_count"] = addedList.Count,
                ["removed_count"] = removedList.Count,
                ["layer_changed_count"] = movedList.Count,
                ["duplicate_sheets_baseline"] = baseDups,
                ["duplicate_sheets_revised"] = revDups,
                ["by_family_format"] = "[estado, texto, n_a, n_b, capa]",
                ["by_family"] = byFamilyObj,
                ["by_layer"] = byLayerArr,
                ["truncated"] = addedList.Count > maxItems || removedList.Count > maxItems || movedList.Count > maxItems
            };

            return new DiffResult { Summary = summary, AllChanges = changes };
        }

        private static JObject DetectDuplicateContent(List<CadTextRecord> records, StringComparer cmp, double minDistMm)
        {
            // Group by (layer, normalized text) and look for copies separated by >= minDistMm (classic duplicated sheet in ModelSpace)
            var groups = new Dictionary<string, List<CadTextRecord>>(cmp);
            foreach (var r in records)
            {
                if (string.IsNullOrWhiteSpace(r.NormalizedText) || r.NormalizedText.Length < 4) continue;
                string key = r.Layer + "\u001f" + r.NormalizedText;
                if (!groups.TryGetValue(key, out var list))
                    groups[key] = list = new List<CadTextRecord>();
                list.Add(r);
            }

            int repeatedTextsFarApart = 0;
            var displacementBuckets = new Dictionary<string, int>();
            var sampleDuplicates = new JArray();

            foreach (var kv in groups)
            {
                var pts = kv.Value;
                if (pts.Count < 2) continue;

                bool hasFarPair = false;
                for (int i = 0; i < pts.Count && i < 6; i++)
                {
                    for (int j = i + 1; j < pts.Count && j < 6; j++)
                    {
                        double dx = pts[j].XMm - pts[i].XMm;
                        double dy = pts[j].YMm - pts[i].YMm;
                        double dist = Math.Sqrt(dx * dx + dy * dy);
                        if (dist >= minDistMm)
                        {
                            hasFarPair = true;
                            // Bucket displacement rounded to 500 mm to detect shifted duplicate sheets
                            long bx = (long)Math.Round(Math.Abs(dx) / 500.0) * 500;
                            long by = (long)Math.Round(Math.Abs(dy) / 500.0) * 500;
                            string bKey = $"{bx}x{by}mm";
                            displacementBuckets[bKey] = displacementBuckets.TryGetValue(bKey, out int c) ? c + 1 : 1;
                        }
                    }
                }

                if (hasFarPair)
                {
                    repeatedTextsFarApart++;
                    if (sampleDuplicates.Count < 15)
                    {
                        sampleDuplicates.Add(new JObject
                        {
                            ["layer"] = pts[0].Layer,
                            ["text"] = pts[0].NormalizedText,
                            ["occurrences"] = pts.Count
                        });
                    }
                }
            }

            var topOffsets = new JArray(
                displacementBuckets.OrderByDescending(kv => kv.Value).Take(5)
                    .Select(kv => new JObject { ["offset_bucket"] = kv.Key, ["matching_texts"] = kv.Value }));

            bool likelyDuplicateSheet = displacementBuckets.Values.Any(v => v >= 10) || repeatedTextsFarApart >= 25;

            return new JObject
            {
                ["likely_duplicate_sheets"] = likelyDuplicateSheet,
                ["repeated_far_texts"] = repeatedTextsFarApart,
                ["dominant_offsets"] = topOffsets,
                ["samples"] = sampleDuplicates
            };
        }

        private static List<CadTextRecord> Deduplicate(List<CadTextRecord> records, StringComparer cmp)
        {
            var seen = new HashSet<string>(cmp);
            var unique = new List<CadTextRecord>(records.Count);
            foreach (var r in records)
            {
                string key = r.Layer + "\u001f" + r.NormalizedText;
                if (seen.Add(key))
                    unique.Add(r);
            }
            return unique;
        }

        private static List<CadTextRecord> FilterRecords(
            List<CadTextRecord> records,
            List<string> layersInclude,
            List<string> layersExclude,
            string matchMode,
            List<Regex> ignorePatterns)
        {
            bool exact = matchMode == "exact";
            IEnumerable<CadTextRecord> q = records;
            if (layersInclude.Count > 0)
            {
                q = q.Where(r => layersInclude.Any(f => exact
                    ? string.Equals(r.Layer, f, StringComparison.OrdinalIgnoreCase)
                    : r.Layer.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0));
            }
            if (layersExclude.Count > 0)
            {
                q = q.Where(r => !layersExclude.Any(f => exact
                    ? string.Equals(r.Layer, f, StringComparison.OrdinalIgnoreCase)
                    : r.Layer.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0));
            }
            if (ignorePatterns.Count > 0)
            {
                q = q.Where(r => !ignorePatterns.Any(rx => rx.IsMatch(r.NormalizedText)));
            }
            return q.ToList();
        }

        private static async Task<(string Label, List<CadTextRecord> Records)> LoadSourceAsync(
            ServerToolRegistry? registry,
            JObject args,
            string prefix,
            string shortKey,
            bool normalizeSymbols,
            CancellationToken ct)
        {
            // Support short keys 'a' / 'b' (can be int PID, file path, or open CAD document title)
            // as well as baseline_path / baseline_dwg / baseline_csv / baseline_snapshot / baseline_pid
            JToken? shortTok = args[shortKey];
            string? path = args.Value<string>($"{prefix}_path")
                ?? args.Value<string>($"{prefix}_dwg")
                ?? args.Value<string>($"{prefix}_csv")
                ?? args.Value<string>($"{prefix}_snapshot");
            int? pid = args.Value<int?>($"{prefix}_pid");
            string? openDocTitle = args.Value<string>($"{prefix}_document");

            if (shortTok != null && shortTok.Type != JTokenType.Null)
            {
                if (shortTok.Type == JTokenType.Integer && !pid.HasValue)
                    pid = shortTok.Value<int>();
                else if (shortTok.Type == JTokenType.String)
                {
                    string s = shortTok.Value<string>()?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(s))
                    {
                        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPid) && !pid.HasValue)
                            pid = parsedPid;
                        else if (File.Exists(s) && string.IsNullOrWhiteSpace(path))
                            path = s;
                        else if (string.IsNullOrWhiteSpace(openDocTitle))
                            openDocTitle = s;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                string full = Path.GetFullPath(path!);
                if (!File.Exists(full))
                    throw new ToolRefusalException($"{prefix} file not found: '{full}'.");

                string ext = Path.GetExtension(full).ToLowerInvariant();
                if (ext == ".csv")
                    return (Path.GetFileName(full), LoadFromCsv(full, normalizeSymbols));
                if (ext == ".json")
                    return (Path.GetFileName(full), LoadFromSnapshotJson(full, normalizeSymbols));
                if (ext == ".dwg")
                {
                    var extractArgs = new JObject
                    {
                        ["operation"] = "extract",
                        ["dwg_path"] = full,
                        ["include_data"] = false,
                        ["max_texts"] = 10000
                    };
                    var res = await HeadlessCadTool.HandleAsync(extractArgs, ct).ConfigureAwait(false);
                    var first = (res["results"] as JArray)?.FirstOrDefault() as JObject;
                    if (first == null || !(first.Value<bool?>("ok") ?? false))
                        throw new ToolRefusalException($"Failed to extract {prefix} DWG '{full}': {first?.Value<string>("error") ?? "unknown error"}");
                    string snapPath = first.Value<string>("snapshot_path") ?? string.Empty;
                    return (Path.GetFileName(full), LoadFromSnapshotJson(snapPath, normalizeSymbols));
                }

                throw new ToolRefusalException($"Unsupported {prefix} file extension '{ext}'. Expected .dwg, .csv, or .json.");
            }

            if (pid.HasValue || !string.IsNullOrWhiteSpace(openDocTitle))
            {
                if (registry == null)
                    throw new ToolRefusalException($"Live session comparison requires active ServerToolRegistry ({shortKey}).");

                var exportArgs = new JObject
                {
                    ["space"] = args.Value<string>("space") ?? "all",
                    ["types"] = new JArray("TEXT", "MTEXT", "ATTRIB", "ACAD_TABLE")
                };
                if (pid.HasValue) exportArgs["session_pid"] = pid.Value;
                if (!string.IsNullOrWhiteSpace(openDocTitle)) exportArgs["document"] = openDocTitle;

                var req = new ToolRequest
                {
                    RequestId = Guid.NewGuid().ToString("N"),
                    Tool = "scio_cad_export_texts",
                    Arguments = exportArgs
                };
                var resp = await registry.DispatchAsync(req, ct).ConfigureAwait(false);
                if (!resp.Ok || resp.Data == null)
                    throw new ToolRefusalException($"Failed to export texts from {prefix} CAD session: {resp.Error?.Message ?? resp.Summary}");

                string csvPath = resp.Data.Value<string>("csv_path") ?? resp.Data.Value<string>("texts_csv_path") ?? string.Empty;
                string drawing = resp.Data.Value<string>("drawing") ?? openDocTitle ?? $"pid_{pid}";
                if (string.IsNullOrWhiteSpace(csvPath) || !File.Exists(csvPath))
                    throw new ToolRefusalException($"CAD session did not produce a texts CSV for {prefix}.");

                return (pid.HasValue ? $"{drawing} (pid {pid.Value})" : drawing, LoadFromCsv(csvPath, normalizeSymbols));
            }

            throw new ToolRefusalException($"Provide '{shortKey}' (PID, open document title, or file path) or '{prefix}_dwg' / '{prefix}_csv'.");
        }

        public static List<CadTextRecord> LoadFromCsv(string csvPath, bool normalizeSymbols)
        {
            var list = new List<CadTextRecord>();
            var lines = File.ReadAllLines(csvPath, Encoding.UTF8);
            if (lines.Length < 2) return list;

            var headers = ParseCsvLine(lines[0]).Select(h => h.Trim().ToLowerInvariant()).ToList();
            int iHandle = headers.IndexOf("handle");
            int iText = headers.IndexOf("texto_norm");
            if (iText < 0) iText = headers.IndexOf("text");
            if (iText < 0) iText = headers.IndexOf("texto_raw");
            int iLayer = headers.IndexOf("capa");
            if (iLayer < 0) iLayer = headers.IndexOf("layer");
            int iX = headers.IndexOf("x_mm");
            if (iX < 0) iX = headers.IndexOf("x");
            int iY = headers.IndexOf("y_mm");
            if (iY < 0) iY = headers.IndexOf("y");
            int iX0 = headers.IndexOf("x0");
            int iY0 = headers.IndexOf("y0");
            int iX1 = headers.IndexOf("x1");
            int iY1 = headers.IndexOf("y1");
            int iLen = headers.IndexOf("length");
            int iArea = headers.IndexOf("area");
            int iBlock = headers.IndexOf("block_name");
            if (iBlock < 0) iBlock = headers.IndexOf("bloque_padre");
            int iKind = headers.IndexOf("tipo");
            if (iKind < 0) iKind = headers.IndexOf("kind");
            if (iKind < 0) iKind = headers.IndexOf("entity_type");
            if (iText < 0 && iHandle < 0) return list;

            for (int r = 1; r < lines.Length; r++)
            {
                if (string.IsNullOrWhiteSpace(lines[r])) continue;
                var cols = ParseCsvLine(lines[r]);
                string handle = iHandle >= 0 && iHandle < cols.Count ? cols[iHandle].Trim() : string.Empty;
                string raw = iText >= 0 && iText < cols.Count ? cols[iText] : string.Empty;
                string norm = NormalizeCadText(raw, normalizeSymbols);
                if (string.IsNullOrEmpty(norm) && string.IsNullOrEmpty(handle)) continue;

                double ParseD(int idx) => (idx >= 0 && idx < cols.Count && double.TryParse(cols[idx], NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) ? v : 0.0;

                list.Add(new CadTextRecord
                {
                    Handle = handle,
                    RawText = raw,
                    NormalizedText = norm,
                    Layer = iLayer >= 0 && iLayer < cols.Count ? cols[iLayer].Trim() : string.Empty,
                    BlockName = iBlock >= 0 && iBlock < cols.Count ? cols[iBlock].Trim() : string.Empty,
                    Length = ParseD(iLen),
                    Area = ParseD(iArea),
                    XMm = ParseD(iX),
                    YMm = ParseD(iY),
                    X0 = ParseD(iX0),
                    Y0 = ParseD(iY0),
                    X1 = ParseD(iX1),
                    Y1 = ParseD(iY1),
                    Kind = iKind >= 0 && iKind < cols.Count ? cols[iKind].Trim() : "TEXT"
                });
            }
            return list;
        }

        public static bool CanUseHandleDiff(List<CadTextRecord> a, List<CadTextRecord> b, out double overlapRatio)
        {
            overlapRatio = 0.0;
            var setA = new HashSet<string>(a.Where(x => !string.IsNullOrEmpty(x.Handle)).Select(x => x.Handle), StringComparer.OrdinalIgnoreCase);
            var setB = new HashSet<string>(b.Where(x => !string.IsNullOrEmpty(x.Handle)).Select(x => x.Handle), StringComparer.OrdinalIgnoreCase);
            if (setA.Count == 0 || setB.Count == 0) return false;
            int shared = setA.Count(h => setB.Contains(h));
            int denom = Math.Min(setA.Count, setB.Count);
            overlapRatio = denom > 0 ? (double)shared / denom : 0.0;
            return true;
        }

        public sealed class HandleChangeRow
        {
            public string Handle { get; set; } = string.Empty;
            public string Kind { get; set; } = string.Empty;
            public string Status { get; set; } = string.Empty; // only_in_a | only_in_b | changed
            public string Changes { get; set; } = string.Empty; // layer | moved | geometry | text | block
            public string LayerA { get; set; } = string.Empty;
            public string LayerB { get; set; } = string.Empty;
            public double MoveDist { get; set; }
            public string TextB { get; set; } = string.Empty;
        }

        public sealed class HandleDiffResult
        {
            public JObject Summary { get; set; } = new JObject();
            public List<HandleChangeRow> AllChanges { get; set; } = new List<HandleChangeRow>();
        }

        public static HandleDiffResult ComputeHandleDiff(
            string labelA,
            List<CadTextRecord> listA,
            string labelB,
            List<CadTextRecord> listB,
            double moveTol = 1.0,
            int maxItems = 50)
        {
            var mapA = new Dictionary<string, CadTextRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in listA) if (!string.IsNullOrEmpty(r.Handle) && !mapA.ContainsKey(r.Handle)) mapA[r.Handle] = r;
            var mapB = new Dictionary<string, CadTextRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in listB) if (!string.IsNullOrEmpty(r.Handle) && !mapB.ContainsKey(r.Handle)) mapB[r.Handle] = r;

            var changes = new List<HandleChangeRow>();
            int onlyA = 0, onlyB = 0, layerChg = 0, moved = 0, geomChg = 0, textChg = 0, blockChg = 0, unchanged = 0;

            foreach (var kv in mapA)
            {
                if (!mapB.TryGetValue(kv.Key, out var rb))
                {
                    onlyA++;
                    changes.Add(new HandleChangeRow { Handle = kv.Key, Kind = kv.Value.Kind, Status = "only_in_a", LayerA = kv.Value.Layer, TextB = kv.Value.NormalizedText });
                    continue;
                }

                var ra = kv.Value;
                var flags = new List<string>();
                if (!string.Equals(ra.Layer, rb.Layer, StringComparison.OrdinalIgnoreCase)) { flags.Add("layer"); layerChg++; }
                double dx = rb.XMm - ra.XMm, dy = rb.YMm - ra.YMm;
                double dPos = Math.Sqrt(dx * dx + dy * dy);
                double dBox = Math.Max(Math.Max(Math.Abs(rb.X0 - ra.X0), Math.Abs(rb.Y0 - ra.Y0)), Math.Max(Math.Abs(rb.X1 - ra.X1), Math.Abs(rb.Y1 - ra.Y1)));
                double moveDist = Math.Max(dPos, dBox);
                if (moveDist > moveTol) { flags.Add("moved"); moved++; }
                if (Math.Abs(rb.Length - ra.Length) > 0.01 || Math.Abs(rb.Area - ra.Area) > 0.01) { flags.Add("geometry"); geomChg++; }
                if (!string.Equals(ra.NormalizedText, rb.NormalizedText, StringComparison.OrdinalIgnoreCase)) { flags.Add("text"); textChg++; }
                if (!string.Equals(ra.BlockName, rb.BlockName, StringComparison.OrdinalIgnoreCase)) { flags.Add("block"); blockChg++; }

                if (flags.Count == 0) { unchanged++; continue; }
                changes.Add(new HandleChangeRow
                {
                    Handle = kv.Key,
                    Kind = rb.Kind,
                    Status = "changed",
                    Changes = string.Join("+", flags),
                    LayerA = ra.Layer,
                    LayerB = rb.Layer,
                    MoveDist = Math.Round(moveDist, 2),
                    TextB = rb.NormalizedText
                });
            }

            foreach (var kv in mapB)
            {
                if (!mapA.ContainsKey(kv.Key))
                {
                    onlyB++;
                    changes.Add(new HandleChangeRow { Handle = kv.Key, Kind = kv.Value.Kind, Status = "only_in_b", LayerB = kv.Value.Layer, TextB = kv.Value.NormalizedText });
                }
            }

            CanUseHandleDiff(listA, listB, out double overlapRatio);
            var summary = new JObject
            {
                ["mode"] = "handle",
                ["baseline"] = labelA,
                ["revised"] = labelB,
                ["entities_a"] = mapA.Count,
                ["entities_b"] = mapB.Count,
                ["handle_overlap_ratio"] = Math.Round(overlapRatio, 4),
                ["unchanged"] = unchanged,
                ["only_in_a"] = onlyA,
                ["only_in_b"] = onlyB,
                ["changed_total"] = changes.Count - onlyA - onlyB,
                ["layer_changed"] = layerChg,
                ["moved"] = moved,
                ["geometry_changed"] = geomChg,
                ["text_changed"] = textChg,
                ["block_changed"] = blockChg,
                ["identical"] = changes.Count == 0,
                ["sample_format"] = "[handle, status, changes, kind, layer_a, layer_b, move_dist, text]",
                ["sample_changes"] = new JArray(changes.Take(maxItems).Select(c => new JArray(c.Handle, c.Status, c.Changes, c.Kind, c.LayerA, c.LayerB, c.MoveDist, c.TextB)))
            };

            return new HandleDiffResult { Summary = summary, AllChanges = changes };
        }

        private static void WriteHandleDiffCsv(string path, List<HandleChangeRow> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("handle,status,changes,kind,layer_a,layer_b,move_dist,text");
            foreach (var r in rows)
            {
                sb.Append(Csv(r.Handle)).Append(',')
                  .Append(Csv(r.Status)).Append(',')
                  .Append(Csv(r.Changes)).Append(',')
                  .Append(Csv(r.Kind)).Append(',')
                  .Append(Csv(r.LayerA)).Append(',')
                  .Append(Csv(r.LayerB)).Append(',')
                  .Append(r.MoveDist.ToString("0.##", CultureInfo.InvariantCulture)).Append(',')
                  .AppendLine(Csv(r.TextB));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }

        public static List<CadTextRecord> LoadFromSnapshotJson(string jsonPath, bool normalizeSymbols)
        {
            var list = new List<CadTextRecord>();
            var root = JObject.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
            if (root["texts"] is JArray texts)
            {
                foreach (var t in texts.OfType<JObject>())
                {
                    string raw = t.Value<string>("text") ?? string.Empty;
                    string norm = NormalizeCadText(raw, normalizeSymbols);
                    if (string.IsNullOrEmpty(norm)) continue;
                    list.Add(new CadTextRecord
                    {
                        RawText = raw,
                        NormalizedText = norm,
                        Layer = (t.Value<string>("layer") ?? string.Empty).Trim(),
                        XMm = t.Value<double?>("x_mm") ?? t.Value<double?>("x") ?? 0,
                        YMm = t.Value<double?>("y_mm") ?? t.Value<double?>("y") ?? 0,
                        Kind = t.Value<string>("kind") ?? "TEXT"
                    });
                }
            }
            return list;
        }

        private static void WriteDiffCsv(string path, List<DiffChangeRow> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("estado,familia,texto,n_a,n_b,capas,lamina_ref");
            foreach (var r in rows)
            {
                string capas = string.IsNullOrEmpty(r.PreviousLayer) ? r.Layer : $"{r.PreviousLayer} -> {r.Layer}";
                sb.Append(Csv(r.EstadoEs)).Append(',')
                  .Append(Csv(r.Family)).Append(',')
                  .Append(Csv(r.Text)).Append(',')
                  .Append(r.CountA.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.CountB.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(Csv(capas)).Append(',')
                  .AppendLine(Csv(r.LaminaRef));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }

        private static List<string> ParseCsvLine(string line)
        {
            var cols = new List<string>();
            var cur = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else cur.Append(c);
                }
                else
                {
                    if (c == '"') inQuotes = true;
                    else if (c == ',') { cols.Add(cur.ToString()); cur.Clear(); }
                    else cur.Append(c);
                }
            }
            cols.Add(cur.ToString());
            return cols;
        }

        private static string Csv(string value)
        {
            string s = value ?? string.Empty;
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }
    }
}
