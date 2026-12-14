using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    /// <summary>
    /// Extracts structural beam spans (axis, width, length, angle, nearest label) by pairing
    /// parallel 2D lines from: (a) a live AutoCAD/Civil 3D session, (b) a headless .dwg file,
    /// (c) exported entities/texts CSV files, or (d) inline lines/texts arrays.
    /// Writes full beam table CSV to %USERPROFILE%\.scio\salidas\.
    /// </summary>
    public static class CadBeamsFromLinesTool
    {
        public static async Task<JObject> HandleAsync(
            ServerToolRegistry? registry,
            JObject? args,
            CancellationToken ct,
            string? outputDirOverride = null)
        {
            ct.ThrowIfCancellationRequested();
            args = args ?? new JObject();

            var targetWidths = (args["widths_mm"] as JArray)?
                .Select(t => t.Value<double>())
                .Where(w => w > 0)
                .ToList();
            double widthTol = Math.Max(5.0, args.Value<double?>("tol_mm") ?? args.Value<double?>("width_tolerance_mm") ?? 25.0);

            var options = new CadBeamPairingKit.PairingOptions
            {
                MinWidthMm = targetWidths != null && targetWidths.Count > 0 ? Math.Max(20.0, targetWidths.Min() - widthTol) : Math.Max(50.0, args.Value<double?>("min_width_mm") ?? 120.0),
                MaxWidthMm = targetWidths != null && targetWidths.Count > 0 ? targetWidths.Max() + widthTol : Math.Max(100.0, args.Value<double?>("max_width_mm") ?? 1000.0),
                TargetWidthsMm = targetWidths,
                WidthToleranceMm = widthTol,
                MinLengthMm = Math.Max(50.0, args.Value<double?>("min_length_mm") ?? 300.0),
                MinOverlapMm = Math.Max(50.0, args.Value<double?>("min_overlap_mm") ?? 300.0),
                AngleToleranceDeg = Math.Max(0.1, Math.Min(15.0, args.Value<double?>("angle_tolerance_deg") ?? 3.0)),
                LabelSearchRadiusMm = Math.Max(100.0, args.Value<double?>("label_search_radius_mm") ?? 1500.0),
                LabelRegex = args.Value<string>("label_regex"),
                MergeCollinear = args.Value<bool?>("merge_collinear") ?? true,
                MergeGapMm = Math.Max(0.0, args.Value<double?>("merge_gap_mm") ?? 600.0),
                PropagateLabels = args.Value<bool?>("propagate_labels") ?? true
            };

            string lineLayerFilter = (args.Value<string>("layer_filter") ?? args.Value<string>("line_layer") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(lineLayerFilter) && args["layers"] is JArray lArr && lArr.Count > 0)
                lineLayerFilter = lArr[0]?.ToString()?.Trim() ?? string.Empty;
            string textLayerFilter = (args.Value<string>("text_layer") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(textLayerFilter) && args["label_layers"] is JArray llArr && llArr.Count > 0)
                textLayerFilter = llArr[0]?.ToString()?.Trim() ?? string.Empty;
            int maxItems = Math.Max(0, Math.Min(2000, args.Value<int?>("max_items") ?? 50));

            var lines = new List<CadBeamPairingKit.LineSeg2D>();
            var labels = new List<CadBeamPairingKit.TextLabel2D>();
            string sourceLabel = "inline";

            if (args["lines"] is JArray inlineLines && inlineLines.Count > 0)
            {
                LoadInline(inlineLines, args["texts"] as JArray, lines, labels);
            }
            else if (!string.IsNullOrWhiteSpace(args.Value<string>("entities_csv")))
            {
                string entCsv = Path.GetFullPath(args.Value<string>("entities_csv")!);
                if (!File.Exists(entCsv))
                    throw new ToolRefusalException($"Entities CSV not found: '{entCsv}'.");
                sourceLabel = Path.GetFileName(entCsv);
                LoadLinesFromCsv(entCsv, lineLayerFilter, lines);

                string? txtCsv = args.Value<string>("texts_csv");
                if (!string.IsNullOrWhiteSpace(txtCsv) && File.Exists(txtCsv))
                    LoadTextsFromCsv(Path.GetFullPath(txtCsv!), textLayerFilter, labels);
            }
            else if (!string.IsNullOrWhiteSpace(args.Value<string>("dwg_path")))
            {
                string dwg = Path.GetFullPath(args.Value<string>("dwg_path")!);
                if (!File.Exists(dwg))
                    throw new ToolRefusalException($"DWG file not found: '{dwg}'.");
                sourceLabel = Path.GetFileName(dwg);

                var res = await HeadlessCadTool.HandleAsync(new JObject
                {
                    ["operation"] = "extract",
                    ["dwg_path"] = dwg,
                    ["include_data"] = false,
                    ["max_segments"] = 25000,
                    ["max_texts"] = 10000
                }, ct).ConfigureAwait(false);

                var first = (res["results"] as JArray)?.FirstOrDefault() as JObject;
                if (first == null || !(first.Value<bool?>("ok") ?? false))
                    throw new ToolRefusalException($"Failed to extract DWG '{dwg}': {first?.Value<string>("error") ?? "unknown error"}");

                string snapPath = first.Value<string>("snapshot_path") ?? string.Empty;
                LoadFromSnapshotJson(snapPath, lineLayerFilter, textLayerFilter, lines, labels);
            }
            else
            {
                // Default: live AutoCAD / Civil 3D session via scio_cad_export_texts
                if (registry == null)
                    throw new ToolRefusalException("Provide 'lines', 'entities_csv', 'dwg_path', or run with a live CAD session.");

                var exportArgs = new JObject
                {
                    ["space"] = args.Value<string>("space") ?? "model",
                    ["include_texts"] = true,
                    ["include_entities"] = true
                };
                if (args["document"] != null) exportArgs["document"] = args["document"];
                if (args["session_pid"] != null) exportArgs["session_pid"] = args["session_pid"];
                if (args["session_host"] != null) exportArgs["session_host"] = args["session_host"];
                if (args["bbox_mm"] != null) exportArgs["bbox_mm"] = args["bbox_mm"];
                if (args["units_override"] != null) exportArgs["units_override"] = args["units_override"];

                var resp = await registry.DispatchAsync(new ToolRequest
                {
                    RequestId = Guid.NewGuid().ToString("N"),
                    Tool = "scio_cad_export_texts",
                    Arguments = exportArgs
                }, ct).ConfigureAwait(false);

                if (!resp.Ok || resp.Data == null)
                    throw new ToolRefusalException($"Failed to read live CAD session: {resp.Error?.Message ?? resp.Summary}");

                sourceLabel = resp.Data.Value<string>("drawing") ?? "cad_session";
                string entCsv = resp.Data.Value<string>("entities_csv_path") ?? string.Empty;
                string txtCsv = resp.Data.Value<string>("texts_csv_path") ?? string.Empty;
                if (File.Exists(entCsv)) LoadLinesFromCsv(entCsv, lineLayerFilter, lines);
                if (File.Exists(txtCsv)) LoadTextsFromCsv(txtCsv, textLayerFilter, labels);
            }

            var spans = CadBeamPairingKit.ExtractBeams(lines, labels, options);

            string outDir = string.IsNullOrWhiteSpace(outputDirOverride)
                ? ScioPaths.SalidasDir()
                : outputDirOverride!;
            Directory.CreateDirectory(outDir);
            string csvPath = Path.Combine(outDir, $"cad_beams_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            WriteBeamsCsv(csvPath, spans);

            var byWidth = spans
                .GroupBy(s => (int)Math.Round(s.WidthMm / 10.0) * 10)
                .OrderByDescending(g => g.Count())
                .Take(20)
                .ToDictionary(g => g.Key + "mm", g => g.Count());

            var lengthMByWidth = spans
                .GroupBy(s => (int)Math.Round(s.WidthMm / 10.0) * 10)
                .OrderByDescending(g => g.Sum(x => x.LengthMm))
                .Take(20)
                .ToDictionary(g => g.Key + "mm", g => Math.Round(g.Sum(x => x.LengthMm) / 1000.0, 2));

            var beamsArr = new JArray();
            foreach (var s in spans.Take(maxItems))
            {
                beamsArr.Add(new JArray(s.StartX, s.StartY, s.EndX, s.EndY, s.WidthMm, s.LengthMm, s.Label));
            }

            return new JObject
            {
                ["source"] = sourceLabel,
                ["input_lines"] = lines.Count,
                ["input_labels"] = labels.Count,
                ["beams_total"] = spans.Count,
                ["beams_labeled"] = spans.Count(s => !string.IsNullOrEmpty(s.Label)),
                ["beams_returned"] = beamsArr.Count,
                ["truncated"] = spans.Count > beamsArr.Count,
                ["by_width_bucket"] = JObject.FromObject(byWidth),
                ["length_m_by_width"] = JObject.FromObject(lengthMByWidth),
                ["total_length_m"] = Math.Round(spans.Sum(s => s.LengthMm) / 1000.0, 2),
                ["csv_path"] = csvPath,
                ["beams_format"] = "[x1_mm, y1_mm, x2_mm, y2_mm, width_mm, length_mm, label]",
                ["beams"] = beamsArr
            };
        }

        private static void LoadInline(
            JArray inlineLines,
            JArray? inlineTexts,
            List<CadBeamPairingKit.LineSeg2D> lines,
            List<CadBeamPairingKit.TextLabel2D> labels)
        {
            foreach (var t in inlineLines)
            {
                if (t is JArray arr && arr.Count >= 4)
                {
                    lines.Add(new CadBeamPairingKit.LineSeg2D
                    {
                        X1 = arr[0].Value<double>(),
                        Y1 = arr[1].Value<double>(),
                        X2 = arr[2].Value<double>(),
                        Y2 = arr[3].Value<double>(),
                        Layer = arr.Count >= 5 ? arr[4].ToString() : string.Empty
                    });
                }
                else if (t is JObject obj)
                {
                    lines.Add(new CadBeamPairingKit.LineSeg2D
                    {
                        X1 = obj.Value<double>("x1"),
                        Y1 = obj.Value<double>("y1"),
                        X2 = obj.Value<double>("x2"),
                        Y2 = obj.Value<double>("y2"),
                        Layer = obj.Value<string>("layer") ?? string.Empty
                    });
                }
            }

            if (inlineTexts != null)
            {
                foreach (var t in inlineTexts)
                {
                    if (t is JArray arr && arr.Count >= 3)
                    {
                        labels.Add(new CadBeamPairingKit.TextLabel2D
                        {
                            X = arr[0].Value<double>(),
                            Y = arr[1].Value<double>(),
                            Text = arr[2].ToString(),
                            Layer = arr.Count >= 4 ? arr[3].ToString() : string.Empty
                        });
                    }
                    else if (t is JObject obj)
                    {
                        labels.Add(new CadBeamPairingKit.TextLabel2D
                        {
                            X = obj.Value<double?>("x_mm") ?? obj.Value<double?>("x") ?? 0,
                            Y = obj.Value<double?>("y_mm") ?? obj.Value<double?>("y") ?? 0,
                            Text = obj.Value<string>("text") ?? string.Empty,
                            Layer = obj.Value<string>("layer") ?? string.Empty
                        });
                    }
                }
            }
        }

        private static void LoadLinesFromCsv(string csvPath, string layerFilter, List<CadBeamPairingKit.LineSeg2D> lines)
        {
            var rows = File.ReadAllLines(csvPath, Encoding.UTF8);
            if (rows.Length < 2) return;
            var hdr = ParseCsvLine(rows[0]).Select(h => h.Trim().ToLowerInvariant()).ToList();
            int iKind = hdr.IndexOf("kind");
            int iLayer = hdr.IndexOf("layer");
            int iX1 = hdr.IndexOf("x1_mm");
            int iY1 = hdr.IndexOf("y1_mm");
            int iX2 = hdr.IndexOf("x2_mm");
            int iY2 = hdr.IndexOf("y2_mm");
            if (iX1 < 0 || iY1 < 0 || iX2 < 0 || iY2 < 0) return;

            for (int r = 1; r < rows.Length; r++)
            {
                if (string.IsNullOrWhiteSpace(rows[r])) continue;
                var cols = ParseCsvLine(rows[r]);
                if (iKind >= 0 && iKind < cols.Count)
                {
                    string k = cols[iKind].Trim().ToUpperInvariant();
                    if (k != "LINE" && k != "LWPOLYLINE") continue;
                }
                string layer = iLayer >= 0 && iLayer < cols.Count ? cols[iLayer].Trim() : string.Empty;
                if (!string.IsNullOrEmpty(layerFilter) && layer.IndexOf(layerFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (double.TryParse(cols[iX1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x1) &&
                    double.TryParse(cols[iY1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y1) &&
                    double.TryParse(cols[iX2], NumberStyles.Float, CultureInfo.InvariantCulture, out double x2) &&
                    double.TryParse(cols[iY2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y2))
                {
                    lines.Add(new CadBeamPairingKit.LineSeg2D { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Layer = layer });
                }
            }
        }

        private static void LoadTextsFromCsv(string csvPath, string layerFilter, List<CadBeamPairingKit.TextLabel2D> labels)
        {
            var recs = CadDiffTool.LoadFromCsv(csvPath, normalizeSymbols: true);
            foreach (var rec in recs)
            {
                if (!string.IsNullOrEmpty(layerFilter) && rec.Layer.IndexOf(layerFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                labels.Add(new CadBeamPairingKit.TextLabel2D
                {
                    X = rec.XMm,
                    Y = rec.YMm,
                    Text = rec.NormalizedText,
                    Layer = rec.Layer
                });
            }
        }

        private static void LoadFromSnapshotJson(
            string jsonPath,
            string lineLayerFilter,
            string textLayerFilter,
            List<CadBeamPairingKit.LineSeg2D> lines,
            List<CadBeamPairingKit.TextLabel2D> labels)
        {
            var root = JObject.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
            if (root["lines"] is JArray lArr)
            {
                foreach (var obj in lArr.OfType<JObject>())
                {
                    string layer = obj.Value<string>("layer") ?? string.Empty;
                    if (!string.IsNullOrEmpty(lineLayerFilter) && layer.IndexOf(lineLayerFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    lines.Add(new CadBeamPairingKit.LineSeg2D
                    {
                        X1 = obj.Value<double?>("x1_mm") ?? obj.Value<double?>("x1") ?? 0,
                        Y1 = obj.Value<double?>("y1_mm") ?? obj.Value<double?>("y1") ?? 0,
                        X2 = obj.Value<double?>("x2_mm") ?? obj.Value<double?>("x2") ?? 0,
                        Y2 = obj.Value<double?>("y2_mm") ?? obj.Value<double?>("y2") ?? 0,
                        Layer = layer
                    });
                }
            }
            foreach (var rec in CadDiffTool.LoadFromSnapshotJson(jsonPath, normalizeSymbols: true))
            {
                if (!string.IsNullOrEmpty(textLayerFilter) && rec.Layer.IndexOf(textLayerFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                labels.Add(new CadBeamPairingKit.TextLabel2D
                {
                    X = rec.XMm,
                    Y = rec.YMm,
                    Text = rec.NormalizedText,
                    Layer = rec.Layer
                });
            }
        }

        private static void WriteBeamsCsv(string path, List<CadBeamPairingKit.BeamSpan> spans)
        {
            var sb = new StringBuilder();
            sb.AppendLine("index,label,layer,width_mm,length_mm,angle_deg,start_x_mm,start_y_mm,end_x_mm,end_y_mm,label_distance_mm");
            for (int i = 0; i < spans.Count; i++)
            {
                var s = spans[i];
                sb.Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(Csv(s.Label)).Append(',')
                  .Append(Csv(s.Layer)).Append(',')
                  .Append(s.WidthMm.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(s.LengthMm.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(s.AngleDeg.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(s.StartX.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(s.StartY.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(s.EndX.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(s.EndY.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .AppendLine(s.LabelDistanceMm.ToString("0.#", CultureInfo.InvariantCulture));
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
