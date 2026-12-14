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
    /// T16: Cross-matches a DWG floor plan against Revit model elements by fitting a 2D rigid/similarity
    /// transformation from 3+ control point pairs, transforming CAD centroids (column rectangles, beam axes,
    /// or explicit points) into Revit coordinates, and reporting transformation residuals, matched elements
    /// with offsets, missing-in-Revit, and extra-in-Revit elements. Writes full CSV to %USERPROFILE%\.scio\salidas\.
    /// </summary>
    public static class CadMatchToModelTool
    {
        public static async Task<JObject> HandleAsync(
            ServerToolRegistry? registry,
            JObject? args,
            CancellationToken ct,
            string? outputDirOverride = null)
        {
            ct.ThrowIfCancellationRequested();
            args = args ?? new JObject();

            string mode = (args.Value<string>("mode") ?? "columns").Trim().ToLowerInvariant();
            double matchTolMm = Math.Max(5.0, args.Value<double?>("match_tolerance_mm") ?? 150.0);
            bool allowScale = args.Value<bool?>("allow_scale") ?? false;
            int maxItems = Math.Max(0, Math.Min(500, args.Value<int?>("max_items") ?? 50));

            // 1. Load Revit features (either inline revit_points or live Revit query via scio_list_elements)
            var revitFeatures = await LoadRevitFeaturesAsync(registry, args, ct).ConfigureAwait(false);

            // 2. Parse control_pairs (allowing revit_mm OR revit_id resolved from revitFeatures)
            var controlPairs = ParseControlPairs(args["control_pairs"] as JArray, revitFeatures);
            if (controlPairs.Count < 2)
                throw new ToolRefusalException("Provide at least 2 (3+ recommended) 'control_pairs': [{ cad_mm:[x,y], revit_mm:[x,y] | revit_id }].");

            var xf = CadModelMatchKit.FitRigid2D(controlPairs, allowScale);

            // 3. Load CAD features (inline cad_points/cad_lines, entities CSV, or live AutoCAD via scio_cad_export_texts)
            var cadFeatures = await LoadCadFeaturesAsync(registry, args, mode, ct).ConfigureAwait(false);

            // 4. Match transformed CAD features against Revit features
            var matchRes = CadModelMatchKit.MatchFeatures(cadFeatures, revitFeatures, xf, matchTolMm);

            // 5. Write full CSV report to .scio\salidas\
            string outDir = string.IsNullOrWhiteSpace(outputDirOverride) ? ScioPaths.SalidasDir() : outputDirOverride!;
            Directory.CreateDirectory(outDir);
            string csvPath = Path.Combine(outDir, $"cad_match_{mode}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            WriteMatchCsv(csvPath, matchRes);

            // 6. Token-optimized summary response
            var hist = new JObject
            {
                ["le_5mm"] = matchRes.Matched.Count(m => m.OffsetMm <= 5.0),
                ["5_to_20mm"] = matchRes.Matched.Count(m => m.OffsetMm > 5.0 && m.OffsetMm <= 20.0),
                ["20_to_50mm"] = matchRes.Matched.Count(m => m.OffsetMm > 20.0 && m.OffsetMm <= 50.0),
                ["gt_50mm"] = matchRes.Matched.Count(m => m.OffsetMm > 50.0)
            };

            var worstOffsets = new JArray(
                matchRes.Matched
                    .OrderByDescending(m => m.OffsetMm)
                    .Take(Math.Min(25, maxItems))
                    .Select(m => new JArray(m.Revit.Id, m.Cad.Id, m.OffsetMm, m.DxMm, m.DyMm)));

            var missingArr = new JArray(
                matchRes.MissingInRevit
                    .Take(maxItems)
                    .Select(m => new JArray(m.Id, m.X, m.Y, m.WidthMm, m.DepthMm, m.Label)));

            var extraArr = new JArray(
                matchRes.ExtraInRevit
                    .Take(maxItems)
                    .Select(e => new JArray(e.Id, e.X, e.Y, e.Label)));

            return new JObject
            {
                ["mode"] = mode,
                ["transform"] = new JObject
                {
                    ["angle_deg"] = xf.AngleDeg,
                    ["scale"] = xf.Scale,
                    ["translation_mm"] = new JArray(xf.Tx, xf.Ty),
                    ["rms_residual_mm"] = xf.RmsResidualMm,
                    ["max_residual_mm"] = xf.MaxResidualMm,
                    ["control_residuals_mm"] = new JArray(xf.ControlResidualsMm)
                },
                ["cad_total"] = cadFeatures.Count,
                ["revit_total"] = revitFeatures.Count,
                ["matched_count"] = matchRes.Matched.Count,
                ["missing_in_revit_count"] = matchRes.MissingInRevit.Count,
                ["extra_in_revit_count"] = matchRes.ExtraInRevit.Count,
                ["mean_offset_mm"] = matchRes.MeanOffsetMm,
                ["max_offset_mm"] = matchRes.MaxOffsetMm,
                ["offset_histogram"] = hist,
                ["worst_offsets_format"] = "[revit_id, cad_id, offset_mm, dx_mm, dy_mm]",
                ["worst_offsets"] = worstOffsets,
                ["missing_format"] = "[cad_id, revit_x_mm, revit_y_mm, w_mm, d_mm, label]",
                ["missing_in_revit"] = missingArr,
                ["extra_format"] = "[revit_id, x_mm, y_mm, label]",
                ["extra_in_revit"] = extraArr,
                ["csv_path"] = csvPath
            };
        }

        private static List<CadModelMatchKit.ControlPair> ParseControlPairs(JArray? arr, List<CadModelMatchKit.Feature2D> revitFeatures)
        {
            var list = new List<CadModelMatchKit.ControlPair>();
            if (arr == null) return list;
            var revById = revitFeatures.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);

            foreach (var obj in arr.OfType<JObject>())
            {
                var cadPt = obj["cad_mm"] as JArray;
                if (cadPt == null || cadPt.Count < 2) continue;

                double rx, ry;
                if (obj["revit_mm"] is JArray revPt && revPt.Count >= 2)
                {
                    rx = revPt[0].Value<double>();
                    ry = revPt[1].Value<double>();
                }
                else if (obj["revit_id"] != null && revById.TryGetValue(obj["revit_id"]!.ToString(), out var rf))
                {
                    rx = rf.X;
                    ry = rf.Y;
                }
                else
                {
                    continue;
                }

                list.Add(new CadModelMatchKit.ControlPair
                {
                    CadX = cadPt[0].Value<double>(),
                    CadY = cadPt[1].Value<double>(),
                    RevitX = rx,
                    RevitY = ry,
                    Label = obj.Value<string>("label") ?? string.Empty
                });
            }
            return list;
        }

        private static async Task<List<CadModelMatchKit.Feature2D>> LoadRevitFeaturesAsync(
            ServerToolRegistry? registry,
            JObject args,
            CancellationToken ct)
        {
            var list = new List<CadModelMatchKit.Feature2D>();

            if (args["revit_points"] is JArray inlineRev && inlineRev.Count > 0)
            {
                foreach (var t in inlineRev)
                {
                    if (t is JArray a && a.Count >= 3)
                    {
                        list.Add(new CadModelMatchKit.Feature2D
                        {
                            Id = a[0].ToString(),
                            X = a[1].Value<double>(),
                            Y = a[2].Value<double>(),
                            Label = a.Count >= 4 ? a[3].ToString() : string.Empty
                        });
                    }
                    else if (t is JObject o)
                    {
                        list.Add(new CadModelMatchKit.Feature2D
                        {
                            Id = o["id"]?.ToString() ?? string.Empty,
                            X = o.Value<double>("x_mm"),
                            Y = o.Value<double>("y_mm"),
                            Label = o.Value<string>("label") ?? o.Value<string>("type") ?? string.Empty
                        });
                    }
                }
                return list;
            }

            if (registry == null)
                throw new ToolRefusalException("Provide 'revit_points' or run with an active Revit session and 'revit_category'.");

            string revCat = (args.Value<string>("revit_category") ?? "Structural Columns").Trim();
            var listArgs = new JObject
            {
                ["category"] = revCat,
                ["fields"] = new JArray("id", "type", "bbox_mm", "location"),
                ["format"] = "rows",
                ["limit"] = 2000
            };
            if (!string.IsNullOrWhiteSpace(args.Value<string>("revit_level"))) listArgs["level"] = args["revit_level"];
            if (!string.IsNullOrWhiteSpace(args.Value<string>("revit_type"))) listArgs["type"] = args["revit_type"];
            if (!string.IsNullOrWhiteSpace(args.Value<string>("revit_family"))) listArgs["family"] = args["revit_family"];
            if (!string.IsNullOrWhiteSpace(args.Value<string>("target_document"))) listArgs["target_document"] = args["target_document"];

            var resp = await registry.DispatchAsync(new ToolRequest
            {
                RequestId = Guid.NewGuid().ToString("N"),
                Tool = "scio_list_elements",
                Arguments = listArgs,
                TargetDocument = args.Value<string>("target_document")
            }, ct).ConfigureAwait(false);

            if (!resp.Ok || resp.Data == null)
                throw new ToolRefusalException($"Failed to query Revit elements ({revCat}): {resp.Error?.Message ?? resp.Summary}");

            if (resp.Data["rows"] is JArray rows)
            {
                foreach (var r in rows.OfType<JArray>())
                {
                    if (r.Count < 3) continue;
                    string id = r[0].ToString();
                    string typeName = r[1].ToString();
                    double x = 0, y = 0;
                    bool hasCoord = false;

                    // Prefer LocationPoint/LocationCurve midpoint if available, fallback to bbox center
                    if (r.Count >= 4 && r[3] is JObject locObj)
                    {
                        if (locObj["point_mm"] is JArray pt && pt.Count >= 2)
                        {
                            x = pt[0].Value<double>();
                            y = pt[1].Value<double>();
                            hasCoord = true;
                        }
                        else if (locObj["start_mm"] is JArray p0 && locObj["end_mm"] is JArray p1 && p0.Count >= 2 && p1.Count >= 2)
                        {
                            x = 0.5 * (p0[0].Value<double>() + p1[0].Value<double>());
                            y = 0.5 * (p0[1].Value<double>() + p1[1].Value<double>());
                            hasCoord = true;
                        }
                    }
                    if (!hasCoord && r[2] is JArray bb && bb.Count >= 6)
                    {
                        x = 0.5 * (bb[0].Value<double>() + bb[3].Value<double>());
                        y = 0.5 * (bb[1].Value<double>() + bb[4].Value<double>());
                        hasCoord = true;
                    }
                    if (!hasCoord) continue;

                    list.Add(new CadModelMatchKit.Feature2D
                    {
                        Id = id,
                        X = Math.Round(x, 1),
                        Y = Math.Round(y, 1),
                        Label = typeName
                    });
                }
            }
            return list;
        }

        private static async Task<List<CadModelMatchKit.Feature2D>> LoadCadFeaturesAsync(
            ServerToolRegistry? registry,
            JObject args,
            string mode,
            CancellationToken ct)
        {
            if (args["cad_points"] is JArray inlinePts && inlinePts.Count > 0)
            {
                var pts = new List<CadModelMatchKit.Feature2D>();
                int idx = 1;
                foreach (var t in inlinePts)
                {
                    if (t is JArray a && a.Count >= 2)
                    {
                        pts.Add(new CadModelMatchKit.Feature2D
                        {
                            Id = "CAD_" + idx++,
                            X = a[0].Value<double>(),
                            Y = a[1].Value<double>(),
                            Label = a.Count >= 3 ? a[2].ToString() : string.Empty
                        });
                    }
                }
                return pts;
            }

            var lines = new List<CadBeamPairingKit.LineSeg2D>();
            if (args["cad_lines"] is JArray inlineLines && inlineLines.Count > 0)
            {
                foreach (var a in inlineLines.OfType<JArray>())
                {
                    if (a.Count < 4) continue;
                    lines.Add(new CadBeamPairingKit.LineSeg2D
                    {
                        X1 = a[0].Value<double>(), Y1 = a[1].Value<double>(),
                        X2 = a[2].Value<double>(), Y2 = a[3].Value<double>(),
                        Layer = a.Count >= 5 ? a[4].ToString() : string.Empty
                    });
                }
            }
            else
            {
                string? entCsv = args.Value<string>("cad_entities_csv");
                if (string.IsNullOrWhiteSpace(entCsv))
                {
                    if (registry == null)
                        throw new ToolRefusalException("Provide 'cad_points', 'cad_lines', 'cad_entities_csv', or run with a live CAD session.");

                    var exportArgs = new JObject
                    {
                        ["space"] = args.Value<string>("space") ?? "model",
                        ["include_texts"] = false,
                        ["include_entities"] = true,
                        ["types"] = new JArray("LINE", "LWPOLYLINE")
                    };
                    if (args["cad_layers"] != null) exportArgs["layers"] = args["cad_layers"];
                    else if (args["column_layers"] != null) exportArgs["layers"] = args["column_layers"];
                    else if (args["beam_layers"] != null) exportArgs["layers"] = args["beam_layers"];
                    if (args["cad_path"] != null) exportArgs["path"] = args["cad_path"];
                    if (args["document"] != null) exportArgs["document"] = args["document"];
                    if (args["bbox_mm"] != null) exportArgs["bbox_mm"] = args["bbox_mm"];
                    if (args["units_override"] != null) exportArgs["units_override"] = args["units_override"];
                    if (args["session_pid"] != null) exportArgs["session_pid"] = args["session_pid"];

                    var resp = await registry.DispatchAsync(new ToolRequest
                    {
                        RequestId = Guid.NewGuid().ToString("N"),
                        Tool = "scio_cad_export_texts",
                        Arguments = exportArgs
                    }, ct).ConfigureAwait(false);

                    if (!resp.Ok || resp.Data == null)
                        throw new ToolRefusalException($"Failed to read CAD entities: {resp.Error?.Message ?? resp.Summary}");

                    entCsv = resp.Data.Value<string>("entities_csv_path");
                }

                if (!string.IsNullOrWhiteSpace(entCsv) && File.Exists(entCsv))
                    LoadLinesCsv(entCsv!, lines);
            }

            if (mode == "beams")
            {
                var spans = CadBeamPairingKit.ExtractBeams(lines, null, new CadBeamPairingKit.PairingOptions
                {
                    MinWidthMm = args.Value<double?>("min_width_mm") ?? 120.0,
                    MaxWidthMm = args.Value<double?>("max_width_mm") ?? 1000.0
                });
                int idx = 1;
                return spans.Select(s => new CadModelMatchKit.Feature2D
                {
                    Id = "BEAM_" + idx++,
                    X = Math.Round(0.5 * (s.StartX + s.EndX), 1),
                    Y = Math.Round(0.5 * (s.StartY + s.EndY), 1),
                    WidthMm = s.WidthMm,
                    DepthMm = s.LengthMm,
                    Layer = s.Layer,
                    Label = s.Label
                }).ToList();
            }

            return CadModelMatchKit.ExtractColumnCentroidsFromLines(
                lines,
                minDimMm: args.Value<double?>("min_dim_mm") ?? 120.0,
                maxDimMm: args.Value<double?>("max_dim_mm") ?? 2500.0);
        }

        private static void LoadLinesCsv(string path, List<CadBeamPairingKit.LineSeg2D> lines)
        {
            var rows = File.ReadAllLines(path, Encoding.UTF8);
            if (rows.Length < 2) return;
            var hdr = rows[0].Split(',').Select(h => h.Trim().Trim('"').ToLowerInvariant()).ToList();
            int iLayer = hdr.IndexOf("layer");
            int iX1 = hdr.IndexOf("x1_mm"), iY1 = hdr.IndexOf("y1_mm"), iX2 = hdr.IndexOf("x2_mm"), iY2 = hdr.IndexOf("y2_mm");
            if (iX1 < 0 || iY1 < 0 || iX2 < 0 || iY2 < 0) return;

            for (int r = 1; r < rows.Length; r++)
            {
                if (string.IsNullOrWhiteSpace(rows[r])) continue;
                var cols = rows[r].Split(',');
                if (cols.Length <= Math.Max(Math.Max(iX1, iY1), Math.Max(iX2, iY2))) continue;
                if (double.TryParse(cols[iX1].Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double x1) &&
                    double.TryParse(cols[iY1].Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double y1) &&
                    double.TryParse(cols[iX2].Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double x2) &&
                    double.TryParse(cols[iY2].Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double y2))
                {
                    lines.Add(new CadBeamPairingKit.LineSeg2D
                    {
                        X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                        Layer = iLayer >= 0 && iLayer < cols.Length ? cols[iLayer].Trim('"') : string.Empty
                    });
                }
            }
        }

        private static void WriteMatchCsv(string path, CadModelMatchKit.MatchResult res)
        {
            var sb = new StringBuilder();
            sb.AppendLine("status,cad_id,revit_id,revit_label,cad_x_in_revit_mm,cad_y_in_revit_mm,revit_x_mm,revit_y_mm,dx_mm,dy_mm,offset_mm");
            foreach (var m in res.Matched.OrderByDescending(x => x.OffsetMm))
            {
                sb.Append("matched,")
                  .Append(m.Cad.Id).Append(',')
                  .Append(m.Revit.Id).Append(',')
                  .Append(Csv(m.Revit.Label)).Append(',')
                  .Append(m.TransformedCadX.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(m.TransformedCadY.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(m.Revit.X.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(m.Revit.Y.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(m.DxMm.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(m.DyMm.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .AppendLine(m.OffsetMm.ToString("0.#", CultureInfo.InvariantCulture));
            }
            foreach (var m in res.MissingInRevit)
            {
                sb.Append("missing_in_revit,")
                  .Append(m.Id).Append(",,,")
                  .Append(m.X.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(m.Y.ToString("0.#", CultureInfo.InvariantCulture)).AppendLine(",,,,,");
            }
            foreach (var e in res.ExtraInRevit)
            {
                sb.Append("extra_in_revit,,")
                  .Append(e.Id).Append(',')
                  .Append(Csv(e.Label)).Append(",,,")
                  .Append(e.X.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(e.Y.ToString("0.#", CultureInfo.InvariantCulture)).AppendLine(",,,");
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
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
