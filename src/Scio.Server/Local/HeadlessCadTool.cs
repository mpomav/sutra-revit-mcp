using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    /// <summary>
    /// True headless DWG extractor powered by Autodesk AutoCAD Core Console (accoreconsole.exe).
    /// Extracts layers, lines/polylines, block inserts (with attributes), texts/mtexts, and dimensions
    /// in millimeter coordinates to structured JSON snapshots without launching AutoCAD UI.
    /// </summary>
    public static class HeadlessCadTool
    {
        private static readonly int[] SupportedYears = { 2027, 2026, 2025, 2024, 2023, 2022 };

        public static async Task<JObject> HandleAsync(
            JObject? args,
            CancellationToken ct,
            string? outputDirOverride = null)
        {
            ct.ThrowIfCancellationRequested();
            args = args ?? new JObject();

            string op = (args.Value<string>("operation") ?? "extract").Trim().ToLowerInvariant();
            string outDir = string.IsNullOrWhiteSpace(outputDirOverride)
                ? Path.Combine(ScioPaths.SalidasDir(), "cad_snapshots")
                : outputDirOverride!;

            if (op == "status")
            {
                var consoles = DiscoverAcCoreConsoles();
                var cached = new JArray();
                if (Directory.Exists(outDir))
                {
                    foreach (string f in Directory.GetFiles(outDir, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(20))
                    {
                        var fi = new FileInfo(f);
                        cached.Add(new JObject
                        {
                            ["file"] = fi.Name,
                            ["path"] = fi.FullName,
                            ["size_bytes"] = fi.Length,
                            ["modified_utc"] = fi.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture)
                        });
                    }
                }
                return new JObject
                {
                    ["operation"] = "status",
                    ["accoreconsole_available"] = consoles.Count > 0,
                    ["accoreconsole_paths"] = new JArray(consoles),
                    ["snapshot_dir"] = outDir,
                    ["cached_snapshots"] = cached
                };
            }

            if (op != "extract")
                throw new ToolRefusalException($"Unsupported operation '{op}'. Expected: status, extract.");

            string? accorePath = args.Value<string>("accore_path");
            if (string.IsNullOrWhiteSpace(accorePath))
            {
                accorePath = DiscoverAcCoreConsoles().FirstOrDefault();
            }
            if (string.IsNullOrWhiteSpace(accorePath) || !File.Exists(accorePath))
            {
                throw new ToolRefusalException(
                    "AutoCAD Core Console (accoreconsole.exe) was not found. Install AutoCAD 2022-2027 or pass 'accore_path'.");
            }

            var dwgFiles = ResolveDwgInputs(args);
            if (dwgFiles.Count == 0)
            {
                throw new ToolRefusalException(
                    "Provide 'dwg_path', 'dwg_paths', or 'folder' containing at least one existing .dwg file.");
            }

            string? unitOverride = args.Value<string>("unit_override")?.Trim().ToLowerInvariant();
            int maxSegments = Math.Max(50, Math.Min(25000, args.Value<int?>("max_segments") ?? 5000));
            int maxBlocks = Math.Max(50, Math.Min(10000, args.Value<int?>("max_blocks") ?? 3000));
            int maxTexts = Math.Max(50, Math.Min(10000, args.Value<int?>("max_texts") ?? 3000));
            int timeoutSec = Math.Max(15, Math.Min(300, args.Value<int?>("timeout_sec") ?? 60));
            int maxParallel = Math.Max(1, Math.Min(4, args.Value<int?>("max_parallel") ?? 2));
            bool includeInlineData = args.Value<bool?>("include_data") ?? (dwgFiles.Count == 1);

            Directory.CreateDirectory(outDir);

            var semaphore = new SemaphoreSlim(maxParallel, maxParallel);
            var tasks = dwgFiles.Select(async dwg =>
            {
                await semaphore.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return await ExtractSingleDwgAsync(
                        accorePath!, dwg, outDir, unitOverride,
                        maxSegments, maxBlocks, maxTexts, timeoutSec, includeInlineData, ct).ConfigureAwait(false);
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToArray();

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);

            int okCount = results.Count(r => r.Value<bool>("ok"));
            int failCount = results.Length - okCount;

            return new JObject
            {
                ["operation"] = "extract",
                ["accoreconsole"] = accorePath,
                ["files_total"] = results.Length,
                ["succeeded"] = okCount,
                ["failed"] = failCount,
                ["snapshot_dir"] = outDir,
                ["results"] = new JArray(results)
            };
        }

        public static List<string> DiscoverAcCoreConsoles()
        {
            var found = new List<string>();
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (int yr in SupportedYears)
            {
                string candidate = Path.Combine(pf, "Autodesk", $"AutoCAD {yr}", "accoreconsole.exe");
                if (File.Exists(candidate))
                    found.Add(candidate);
            }
            return found;
        }

        internal static List<string> ResolveDwgInputs(JObject args)
        {
            var files = new List<string>();
            string? single = args.Value<string>("dwg_path");
            if (!string.IsNullOrWhiteSpace(single) && File.Exists(single))
                files.Add(Path.GetFullPath(single));

            if (args["dwg_paths"] is JArray arr)
            {
                foreach (var t in arr)
                {
                    string? p = t?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                        files.Add(Path.GetFullPath(p));
                }
            }

            string? folder = args.Value<string>("folder");
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                string pattern = args.Value<string>("pattern") ?? "*.dwg";
                bool recursive = args.Value<bool?>("recursive") ?? false;
                int maxFiles = Math.Max(1, Math.Min(200, args.Value<int?>("max_files") ?? 50));
                var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (string f in Directory.GetFiles(folder, pattern, opt).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Take(maxFiles))
                {
                    files.Add(Path.GetFullPath(f));
                }
            }

            return files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static async Task<JObject> ExtractSingleDwgAsync(
            string accorePath,
            string dwgPath,
            string outputDir,
            string? unitOverride,
            int maxSegments,
            int maxBlocks,
            int maxTexts,
            int timeoutSec,
            bool includeInlineData,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            string stem = SanitizeFileStem(Path.GetFileNameWithoutExtension(dwgPath));
            string hash = ComputeShortHash(dwgPath + "|" + File.GetLastWriteTimeUtc(dwgPath).Ticks);
            string snapshotPath = Path.Combine(outputDir, $"{stem}_{hash}.json");
            string workDir = Path.Combine(Path.GetTempPath(), "sutra_accore_" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Directory.CreateDirectory(workDir);

            try
            {
                string rawOutPath = Path.Combine(workDir, "raw_extract.tsv");
                string lspPath = Path.Combine(workDir, "sutra_extract.lsp");
                string scrPath = Path.Combine(workDir, "sutra_run.scr");

                File.WriteAllText(lspPath, BuildExtractorLisp(rawOutPath, maxSegments, maxBlocks, maxTexts), new UTF8Encoding(false));
                string scrContent =
                    $"(load \"{EscapeLispPath(lspPath)}\")\r\n" +
                    "(sutra-extract)\r\n" +
                    "QUIT\r\n";
                File.WriteAllText(scrPath, scrContent, new UTF8Encoding(false));

                var psi = new ProcessStartInfo
                {
                    FileName = accorePath,
                    Arguments = $"/i \"{dwgPath}\" /s \"{scrPath}\" /l en-US",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = workDir
                };

                using var proc = new Process { StartInfo = psi };
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                proc.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
                proc.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    sw.Stop();
                    return new JObject
                    {
                        ["dwg_path"] = dwgPath,
                        ["ok"] = false,
                        ["elapsed_ms"] = sw.ElapsedMilliseconds,
                        ["error"] = $"accoreconsole.exe timed out after {timeoutSec}s."
                    };
                }

                if (!File.Exists(rawOutPath))
                {
                    sw.Stop();
                    string tail = TruncateTail(stdout.ToString() + "\n" + stderr.ToString(), 600);
                    return new JObject
                    {
                        ["dwg_path"] = dwgPath,
                        ["ok"] = false,
                        ["exit_code"] = proc.ExitCode,
                        ["elapsed_ms"] = sw.ElapsedMilliseconds,
                        ["error"] = "accoreconsole.exe finished without producing extraction output.",
                        ["console_tail"] = tail
                    };
                }

                JObject snapshot = ParseRawExtractionTsv(rawOutPath, dwgPath, unitOverride);
                File.WriteAllText(snapshotPath, snapshot.ToString(Formatting.Indented), Encoding.UTF8);
                sw.Stop();

                var item = new JObject
                {
                    ["dwg_path"] = dwgPath,
                    ["dwg_name"] = Path.GetFileName(dwgPath),
                    ["ok"] = true,
                    ["elapsed_ms"] = sw.ElapsedMilliseconds,
                    ["snapshot_path"] = snapshotPath,
                    ["summary"] = snapshot["summary"]
                };
                if (includeInlineData)
                    item["snapshot"] = snapshot;

                return item;
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new JObject
                {
                    ["dwg_path"] = dwgPath,
                    ["ok"] = false,
                    ["elapsed_ms"] = sw.ElapsedMilliseconds,
                    ["error"] = ex.Message
                };
            }
            finally
            {
                try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
            }
        }

        public static JObject ParseRawExtractionTsv(string tsvPath, string dwgPath, string? unitOverride)
        {
            int insunits = 0;
            var layers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lines = new JArray();
            var blocks = new JArray();
            var texts = new JArray();
            var layerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;

            // First pass: detect INSUNITS
            string[] allLines = File.ReadAllLines(tsvPath, Encoding.UTF8);
            foreach (string raw in allLines)
            {
                if (raw.StartsWith("META\tINSUNITS\t", StringComparison.Ordinal))
                {
                    string[] parts = raw.Split('\t');
                    if (parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int u))
                        insunits = u;
                    break;
                }
            }

            double scaleToMm = ResolveScaleToMm(insunits, unitOverride, out string unitLabel);

            void TrackBbox(double x, double y)
            {
                if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y)) return;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }

            void BumpLayer(string layer)
            {
                if (string.IsNullOrWhiteSpace(layer)) layer = "0";
                layers.Add(layer);
                layerCounts[layer] = layerCounts.TryGetValue(layer, out int c) ? c + 1 : 1;
            }

            foreach (string raw in allLines)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string[] p = raw.Split('\t');
                if (p.Length < 2) continue;

                switch (p[0])
                {
                    case "LAYER":
                        if (p.Length >= 2 && !string.IsNullOrWhiteSpace(p[1]))
                            layers.Add(p[1]);
                        break;

                    case "SEG":
                        // SEG \t layer \t x1 \t y1 \t x2 \t y2
                        if (p.Length >= 6 &&
                            TryD(p[2], out double x1) && TryD(p[3], out double y1) &&
                            TryD(p[4], out double x2) && TryD(p[5], out double y2))
                        {
                            double mx1 = Math.Round(x1 * scaleToMm, 1);
                            double my1 = Math.Round(y1 * scaleToMm, 1);
                            double mx2 = Math.Round(x2 * scaleToMm, 1);
                            double my2 = Math.Round(y2 * scaleToMm, 1);
                            double len = Math.Round(Math.Sqrt((mx2 - mx1) * (mx2 - mx1) + (my2 - my1) * (my2 - my1)), 1);
                            if (len < 0.1) break;
                            string lyr = p[1];
                            BumpLayer(lyr);
                            TrackBbox(mx1, my1);
                            TrackBbox(mx2, my2);
                            lines.Add(new JObject
                            {
                                ["layer"] = lyr,
                                ["x1_mm"] = mx1,
                                ["y1_mm"] = my1,
                                ["x2_mm"] = mx2,
                                ["y2_mm"] = my2,
                                ["length_mm"] = len
                            });
                        }
                        break;

                    case "BLK":
                        // BLK \t name \t layer \t x \t y \t rot_deg \t sx \t sy \t attrs_encoded
                        if (p.Length >= 6 && TryD(p[3], out double bx) && TryD(p[4], out double by))
                        {
                            double mbx = Math.Round(bx * scaleToMm, 1);
                            double mby = Math.Round(by * scaleToMm, 1);
                            double rot = TryD(p[5], out double rDeg) ? Math.Round(rDeg, 2) : 0.0;
                            double sx = p.Length >= 7 && TryD(p[6], out double s1) ? Math.Round(s1, 4) : 1.0;
                            double sy = p.Length >= 8 && TryD(p[7], out double s2) ? Math.Round(s2, 4) : 1.0;
                            string lyr = p[2];
                            BumpLayer(lyr);
                            TrackBbox(mbx, mby);

                            var attrs = new JObject();
                            if (p.Length >= 9 && !string.IsNullOrWhiteSpace(p[8]))
                            {
                                foreach (string kv in p[8].Split(new[] { "||" }, StringSplitOptions.RemoveEmptyEntries))
                                {
                                    int eq = kv.IndexOf('=');
                                    if (eq > 0)
                                    {
                                        string k = kv.Substring(0, eq).Trim();
                                        string v = kv.Substring(eq + 1).Trim();
                                        if (!string.IsNullOrEmpty(k)) attrs[k] = v;
                                    }
                                }
                            }

                            blocks.Add(new JObject
                            {
                                ["name"] = p[1],
                                ["layer"] = lyr,
                                ["x_mm"] = mbx,
                                ["y_mm"] = mby,
                                ["rot_deg"] = rot,
                                ["scale_x"] = sx,
                                ["scale_y"] = sy,
                                ["attributes"] = attrs
                            });
                        }
                        break;

                    case "TXT":
                        // TXT \t kind \t layer \t x \t y \t height \t text
                        if (p.Length >= 7 && TryD(p[3], out double tx) && TryD(p[4], out double ty))
                        {
                            double mtx = Math.Round(tx * scaleToMm, 1);
                            double mty = Math.Round(ty * scaleToMm, 1);
                            double mh = TryD(p[5], out double h) ? Math.Round(h * scaleToMm, 1) : 0.0;
                            string lyr = p[2];
                            string txt = CleanMText(p[6]);
                            if (string.IsNullOrWhiteSpace(txt)) break;
                            BumpLayer(lyr);
                            TrackBbox(mtx, mty);
                            texts.Add(new JObject
                            {
                                ["kind"] = p[1],
                                ["layer"] = lyr,
                                ["x_mm"] = mtx,
                                ["y_mm"] = mty,
                                ["height_mm"] = mh,
                                ["text"] = txt
                            });
                        }
                        break;
                }
            }

            JToken bbox = double.IsInfinity(minX)
                ? JValue.CreateNull()
                : new JArray(Math.Round(minX, 1), Math.Round(minY, 1), Math.Round(maxX, 1), Math.Round(maxY, 1));

            var byLayer = new JObject();
            foreach (var kv in layerCounts.OrderByDescending(k => k.Value).Take(100))
                byLayer[kv.Key] = kv.Value;

            return new JObject
            {
                ["schema"] = "sutra.cad_snapshot.v1",
                ["dwg_path"] = dwgPath,
                ["dwg_name"] = Path.GetFileName(dwgPath),
                ["extracted_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["insunits"] = insunits,
                ["unit"] = unitLabel,
                ["scale_to_mm"] = scaleToMm,
                ["summary"] = new JObject
                {
                    ["layers_count"] = layers.Count,
                    ["lines_count"] = lines.Count,
                    ["blocks_count"] = blocks.Count,
                    ["texts_count"] = texts.Count,
                    ["bbox_mm"] = bbox,
                    ["entities_by_layer"] = byLayer
                },
                ["layers"] = new JArray(layers.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
                ["lines"] = lines,
                ["blocks"] = blocks,
                ["texts"] = texts
            };
        }

        internal static double ResolveScaleToMm(int insunits, string? unitOverride, out string unitLabel)
        {
            if (!string.IsNullOrWhiteSpace(unitOverride))
            {
                switch (unitOverride.Trim().ToLowerInvariant())
                {
                    case "mm": unitLabel = "mm"; return 1.0;
                    case "cm": unitLabel = "cm"; return 10.0;
                    case "m": unitLabel = "m"; return 1000.0;
                    case "in": unitLabel = "in"; return 25.4;
                    case "ft": unitLabel = "ft"; return 304.8;
                }
            }

            switch (insunits)
            {
                case 1: unitLabel = "in"; return 25.4;
                case 2: unitLabel = "ft"; return 304.8;
                case 4: unitLabel = "mm"; return 1.0;
                case 5: unitLabel = "cm"; return 10.0;
                case 6: unitLabel = "m"; return 1000.0;
                default:
                    // Unspecified (0): default to meters (common in architectural/civil CAD)
                    unitLabel = "m(default)";
                    return 1000.0;
            }
        }

        internal static string CleanMText(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string s = text.Replace("\\P", " ").Replace("\\p", " ").Replace("\r", " ").Replace("\n", " ");
            // Strip simple MTEXT formatting codes like {\fArial|...;TEXT}
            var sb = new StringBuilder(s.Length);
            bool inEscape = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '{' || c == '}') continue;
                if (c == '\\' && i + 1 < s.Length)
                {
                    char next = s[i + 1];
                    if (next == 'f' || next == 'F' || next == 'H' || next == 'C' || next == 'W' || next == 'Q' || next == 'T' || next == 'A')
                    {
                        inEscape = true;
                        continue;
                    }
                    if (next == '~') { sb.Append(' '); i++; continue; }
                }
                if (inEscape)
                {
                    if (c == ';') inEscape = false;
                    continue;
                }
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        internal static string BuildExtractorLisp(string rawOutPath, int maxSegments, int maxBlocks, int maxTexts)
        {
            string escapedOut = EscapeLispPath(rawOutPath);
            return $@"
(defun sutra-sanitize (s / r)
  (if (not (eq (type s) 'STR)) (setq s """"))
  (setq r s)
  (while (vl-string-search ""\t"" r) (setq r (vl-string-subst "" "" ""\t"" r)))
  (while (vl-string-search ""\r"" r) (setq r (vl-string-subst "" "" ""\r"" r)))
  (while (vl-string-search ""\n"" r) (setq r (vl-string-subst "" "" ""\n"" r)))
  r
)

(defun sutra-extract (/ fp tbl lay ss i n en ed et lyr p1 p2 pts k a b bname rot sx sy attStr nextEn nextEd txt h segCount blkCount txtCount)
  (vl-load-com)
  (setq fp (open ""{escapedOut}"" ""w""))
  (if fp
    (progn
      (write-line (strcat ""META\tINSUNITS\t"" (itoa (getvar ""INSUNITS""))) fp)
      (setq tbl (tblnext ""LAYER"" T))
      (while tbl
        (setq lay (cdr (assoc 2 tbl)))
        (if lay (write-line (strcat ""LAYER\t"" (sutra-sanitize lay)) fp))
        (setq tbl (tblnext ""LAYER""))
      )
      (setq segCount 0 blkCount 0 txtCount 0)
      (setq ss (ssget ""_X"" '((410 . ""Model""))))
      (if ss
        (progn
          (setq i 0 n (sslength ss))
          (while (< i n)
            (setq en (ssname ss i))
            (setq ed (entget en))
            (setq et (cdr (assoc 0 ed)))
            (setq lyr (sutra-sanitize (cdr (assoc 8 ed))))
            (cond
              ((and (= et ""LINE"") (< segCount {maxSegments}))
                (setq p1 (cdr (assoc 10 ed)) p2 (cdr (assoc 11 ed)))
                (if (and p1 p2)
                  (progn
                    (write-line (strcat ""SEG\t"" lyr ""\t"" (rtos (car p1) 2 6) ""\t"" (rtos (cadr p1) 2 6) ""\t"" (rtos (car p2) 2 6) ""\t"" (rtos (cadr p2) 2 6)) fp)
                    (setq segCount (1+ segCount))
                  )
                )
              )
              ((and (= et ""LWPOLYLINE"") (< segCount {maxSegments}))
                (setq pts nil)
                (foreach item ed
                  (if (= (car item) 10) (setq pts (cons (cdr item) pts)))
                )
                (setq pts (reverse pts))
                (setq k 0)
                (while (and (< (1+ k) (length pts)) (< segCount {maxSegments}))
                  (setq a (nth k pts) b (nth (1+ k) pts))
                  (write-line (strcat ""SEG\t"" lyr ""\t"" (rtos (car a) 2 6) ""\t"" (rtos (cadr a) 2 6) ""\t"" (rtos (car b) 2 6) ""\t"" (rtos (cadr b) 2 6)) fp)
                  (setq segCount (1+ segCount))
                  (setq k (1+ k))
                )
                (if (and (= (logand (cdr (assoc 70 ed)) 1) 1) (> (length pts) 2) (< segCount {maxSegments}))
                  (progn
                    (setq a (last pts) b (car pts))
                    (write-line (strcat ""SEG\t"" lyr ""\t"" (rtos (car a) 2 6) ""\t"" (rtos (cadr a) 2 6) ""\t"" (rtos (car b) 2 6) ""\t"" (rtos (cadr b) 2 6)) fp)
                    (setq segCount (1+ segCount))
                  )
                )
              )
              ((and (= et ""INSERT"") (< blkCount {maxBlocks}))
                (setq bname (sutra-sanitize (cdr (assoc 2 ed))))
                (setq p1 (cdr (assoc 10 ed)))
                (setq rot (if (assoc 50 ed) (* (/ 180.0 pi) (cdr (assoc 50 ed))) 0.0))
                (setq sx (if (assoc 41 ed) (cdr (assoc 41 ed)) 1.0))
                (setq sy (if (assoc 42 ed) (cdr (assoc 42 ed)) 1.0))
                (setq attStr """")
                (if (= (cdr (assoc 66 ed)) 1)
                  (progn
                    (setq nextEn (entnext en))
                    (while nextEn
                      (setq nextEd (entget nextEn))
                      (if (= (cdr (assoc 0 nextEd)) ""SEQEND"")
                        (setq nextEn nil)
                        (progn
                          (if (= (cdr (assoc 0 nextEd)) ""ATTRIB"")
                            (setq attStr (strcat attStr (sutra-sanitize (cdr (assoc 2 nextEd))) ""="" (sutra-sanitize (cdr (assoc 1 nextEd))) ""||""))
                          )
                          (setq nextEn (entnext nextEn))
                        )
                      )
                    )
                  )
                )
                (if p1
                  (progn
                    (write-line (strcat ""BLK\t"" bname ""\t"" lyr ""\t"" (rtos (car p1) 2 6) ""\t"" (rtos (cadr p1) 2 6) ""\t"" (rtos rot 2 3) ""\t"" (rtos sx 2 4) ""\t"" (rtos sy 2 4) ""\t"" attStr) fp)
                    (setq blkCount (1+ blkCount))
                  )
                )
              )
              ((and (or (= et ""TEXT"") (= et ""MTEXT"")) (< txtCount {maxTexts}))
                (setq p1 (cdr (assoc 10 ed)))
                (setq h (if (assoc 40 ed) (cdr (assoc 40 ed)) 0.0))
                (setq txt (sutra-sanitize (cdr (assoc 1 ed))))
                (if (and p1 (> (strlen txt) 0))
                  (progn
                    (write-line (strcat ""TXT\t"" et ""\t"" lyr ""\t"" (rtos (car p1) 2 6) ""\t"" (rtos (cadr p1) 2 6) ""\t"" (rtos h 2 4) ""\t"" txt) fp)
                    (setq txtCount (1+ txtCount))
                  )
                )
              )
              ((and (= et ""DIMENSION"") (< txtCount {maxTexts}))
                (setq p1 (cdr (assoc 11 ed)))
                (if (not p1) (setq p1 (cdr (assoc 10 ed))))
                (setq txt (sutra-sanitize (cdr (assoc 1 ed))))
                (if (= (strlen txt) 0)
                  (if (assoc 42 ed) (setq txt (rtos (cdr (assoc 42 ed)) 2 3)))
                )
                (if (and p1 (> (strlen txt) 0))
                  (progn
                    (write-line (strcat ""TXT\tDIM\t"" lyr ""\t"" (rtos (car p1) 2 6) ""\t"" (rtos (cadr p1) 2 6) ""\t0.0\t"" txt) fp)
                    (setq txtCount (1+ txtCount))
                  )
                )
              )
            )
            (setq i (1+ i))
          )
        )
      )
      (close fp)
    )
  )
  (princ)
)
";
        }

        private static string EscapeLispPath(string path) => path.Replace("\\", "/");

        private static bool TryD(string s, out double val) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val);

        private static string SanitizeFileStem(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.Length > 0 ? sb.ToString() : "dwg";
        }

        private static string ComputeShortHash(string input)
        {
            using var sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
            return BitConverter.ToString(bytes, 0, 4).Replace("-", "").ToLowerInvariant();
        }

        private static string TruncateTail(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Length <= maxLen ? s : s.Substring(s.Length - maxLen);
        }
    }
}
