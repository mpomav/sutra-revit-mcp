using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;
using Scio.Revit.Core;

namespace Scio.Cad.Commands
{
    /*
     *    "El XREF cambia de nombre cada entrega; la geometria no miente." — Marco
     */
    /// <summary>
    /// Native in-process DWG-vs-DWG diff using isolated side databases (no UI open, no active doc change).
    /// Compares two DWG files by handle (common/removed/added/modified/moved) and by normalized text content,
    /// writes full CSV to %USERPROFILE%\.scio\salidas\, and returns a compact summary (< 5 KB).
    /// </summary>
    internal static class CadSideDiffCommand
    {
        private sealed class EntitySnap
        {
            public string Handle;
            public string Type;
            public string Layer;
            public string Block;
            public double LengthMm;
            public double AreaMm2;
            public double CxMm;
            public double CyMm;
            public string TextNorm;
        }

        private sealed class TextEntry
        {
            public string Text;
            public string Layer;
            public double XMm;
            public double YMm;
        }

        private sealed class LayerStats
        {
            public int Removed;
            public int Added;
            public int Modified;
            public int Moved;
        }

        public static JObject Execute(JObject args)
        {
            var sw = Stopwatch.StartNew();
            string pathA = ((string)(args["path_a"] ?? args["baseline_dwg"] ?? args["a"]) ?? string.Empty).Trim();
            string pathB = ((string)(args["path_b"] ?? args["revised_dwg"] ?? args["b"]) ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
                throw new ArgumentException("Provide both 'path_a' and 'path_b' DWG file paths.");

            string spaceMode = ((string)args["space"] ?? "model").Trim().ToLowerInvariant();
            double? posTolM = (double?)args["position_tolerance_m"];
            double? posTolMm = (double?)args["position_tolerance_mm"];
            double moveTolMm = posTolM.HasValue
                ? Math.Max(0.1, posTolM.Value * 1000.0)
                : (posTolMm.HasValue
                    ? Math.Max(0.1, posTolMm.Value)
                    : Math.Max(0.1, (double?)args["move_tolerance_mm"] ?? 5.0));
            bool normalizeXrefPrefix = (bool?)args["normalize_xref_prefix"] ?? false;
            string unitsOverrideA = (string)(args["units_override_a"] ?? args["units_override"]);
            string unitsOverrideB = (string)(args["units_override_b"] ?? args["units_override"]);
            bool writeCsv = (bool?)args["detail_csv"] ?? true;

            var ignoreRegexes = new List<Regex>();
            JArray ignoreArr = args["layers_ignore"] as JArray ?? args["layers_exclude"] as JArray;
            if (ignoreArr != null)
            {
                foreach (var t in ignoreArr)
                {
                    string pat = (t?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(pat))
                        ignoreRegexes.Add(GlobToRegex(pat));
                }
            }

            var snapA = ExtractDrawing(pathA, spaceMode, unitsOverrideA, ignoreRegexes, normalizeXrefPrefix, out string unitsA, out List<TextEntry> textsA);
            var snapB = ExtractDrawing(pathB, spaceMode, unitsOverrideB, ignoreRegexes, normalizeXrefPrefix, out string unitsB, out List<TextEntry> textsB);

            int common = 0, removed = 0, added = 0, modified = 0, moved = 0, matchedByGeometry = 0;
            var byLayer = new Dictionary<string, LayerStats>(StringComparer.OrdinalIgnoreCase);
            var movedSamples = new List<(double Dist, string Handle, string Type, string Layer, double Ax, double Ay, double Bx, double By)>();
            var csvRows = new List<string>();
            if (writeCsv)
                csvRows.Add("status,handle,type,layer_a,layer_b,move_mm,len_a_mm,len_b_mm,text_a,text_b");

            LayerStats GetLayer(string layer)
            {
                string key = string.IsNullOrEmpty(layer) ? "0" : layer;
                if (!byLayer.TryGetValue(key, out LayerStats st))
                    byLayer[key] = st = new LayerStats();
                return st;
            }

            var unmatchedA = new List<EntitySnap>();
            var unmatchedB = new List<EntitySnap>();

            foreach (var kv in snapA)
            {
                EntitySnap a = kv.Value;
                if (!snapB.TryGetValue(kv.Key, out EntitySnap b))
                {
                    unmatchedA.Add(a);
                    continue;
                }

                common++;
                double dx = b.CxMm - a.CxMm;
                double dy = b.CyMm - a.CyMm;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                bool isMoved = dist > moveTolMm;
                bool isMod = !string.Equals(a.Type, b.Type, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(a.Layer, b.Layer, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(a.Block, b.Block, StringComparison.OrdinalIgnoreCase)
                    || Math.Abs(b.LengthMm - a.LengthMm) > Math.Max(1.0, moveTolMm * 0.5)
                    || Math.Abs(b.AreaMm2 - a.AreaMm2) > 100.0
                    || !string.Equals(a.TextNorm, b.TextNorm, StringComparison.Ordinal);

                if (isMoved)
                {
                    moved++;
                    GetLayer(b.Layer).Moved++;
                    movedSamples.Add((Math.Round(dist, 1), a.Handle, b.Type, b.Layer, Math.Round(a.CxMm, 1), Math.Round(a.CyMm, 1), Math.Round(b.CxMm, 1), Math.Round(b.CyMm, 1)));
                }
                if (isMod)
                {
                    modified++;
                    GetLayer(b.Layer).Modified++;
                }

                if (writeCsv && (isMoved || isMod))
                {
                    string st = isMoved && isMod ? "moved+modified" : (isMoved ? "moved" : "modified");
                    csvRows.Add(string.Join(",", st, Csv(a.Handle), Csv(b.Type), Csv(a.Layer), Csv(b.Layer),
                        dist.ToString("0.#", CultureInfo.InvariantCulture),
                        a.LengthMm.ToString("0.#", CultureInfo.InvariantCulture),
                        b.LengthMm.ToString("0.#", CultureInfo.InvariantCulture),
                        Csv(a.TextNorm), Csv(b.TextNorm)));
                }
            }

            foreach (var kv in snapB)
            {
                if (!snapA.ContainsKey(kv.Key))
                    unmatchedB.Add(kv.Value);
            }

            // T39: When normalize_xref_prefix is enabled, rebound/renamed XREFs get fresh handles.
            // Pair remaining unmatched entities by (type, normalized layer, normalized block) + centroid proximity
            // within moveTolMm so unchanged geometry does not inflate removed+added counts.
            if (normalizeXrefPrefix && unmatchedA.Count > 0 && unmatchedB.Count > 0)
            {
                var bucketB = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < unmatchedB.Count; i++)
                {
                    EntitySnap eb = unmatchedB[i];
                    string gKey = eb.Type + "\u001f" + eb.Layer + "\u001f" + eb.Block;
                    if (!bucketB.TryGetValue(gKey, out var list))
                        bucketB[gKey] = list = new List<int>();
                    list.Add(i);
                }

                var pairedB = new bool[unmatchedB.Count];
                var stillUnmatchedA = new List<EntitySnap>();
                double lenTol = Math.Max(1.0, moveTolMm);

                foreach (EntitySnap ea in unmatchedA)
                {
                    string gKey = ea.Type + "\u001f" + ea.Layer + "\u001f" + ea.Block;
                    int bestIdx = -1;
                    double bestDist = double.MaxValue;
                    if (bucketB.TryGetValue(gKey, out var candidates))
                    {
                        for (int ci = 0; ci < candidates.Count; ci++)
                        {
                            int bi = candidates[ci];
                            if (pairedB[bi]) continue;
                            EntitySnap eb = unmatchedB[bi];
                            double ddx = eb.CxMm - ea.CxMm;
                            double ddy = eb.CyMm - ea.CyMm;
                            double dd = Math.Sqrt(ddx * ddx + ddy * ddy);
                            if (dd > moveTolMm) continue;
                            if (Math.Abs(eb.LengthMm - ea.LengthMm) > lenTol) continue;
                            if (!string.Equals(ea.TextNorm, eb.TextNorm, StringComparison.Ordinal)) continue;
                            if (dd < bestDist)
                            {
                                bestDist = dd;
                                bestIdx = bi;
                            }
                        }
                    }

                    if (bestIdx >= 0)
                    {
                        pairedB[bestIdx] = true;
                        matchedByGeometry++;
                        common++;
                    }
                    else
                    {
                        stillUnmatchedA.Add(ea);
                    }
                }

                unmatchedA = stillUnmatchedA;
                var stillUnmatchedB = new List<EntitySnap>();
                for (int i = 0; i < unmatchedB.Count; i++)
                {
                    if (!pairedB[i]) stillUnmatchedB.Add(unmatchedB[i]);
                }
                unmatchedB = stillUnmatchedB;
            }

            foreach (EntitySnap a in unmatchedA)
            {
                removed++;
                GetLayer(a.Layer).Removed++;
                if (writeCsv)
                    csvRows.Add(string.Join(",", "removed", Csv(a.Handle), Csv(a.Type), Csv(a.Layer), "", "0",
                        a.LengthMm.ToString("0.#", CultureInfo.InvariantCulture), "", Csv(a.TextNorm), ""));
            }

            foreach (EntitySnap b in unmatchedB)
            {
                added++;
                GetLayer(b.Layer).Added++;
                if (writeCsv)
                    csvRows.Add(string.Join(",", "added", Csv(b.Handle), Csv(b.Type), "", Csv(b.Layer), "0", "",
                        b.LengthMm.ToString("0.#", CultureInfo.InvariantCulture), "", Csv(b.TextNorm)));
            }

            // Content-based text diff (handle-independent multiset)
            var countA = new Dictionary<string, List<TextEntry>>(StringComparer.Ordinal);
            foreach (var t in textsA)
            {
                if (!countA.TryGetValue(t.Text, out var l)) countA[t.Text] = l = new List<TextEntry>();
                l.Add(t);
            }
            var countB = new Dictionary<string, List<TextEntry>>(StringComparer.Ordinal);
            foreach (var t in textsB)
            {
                if (!countB.TryGetValue(t.Text, out var l)) countB[t.Text] = l = new List<TextEntry>();
                l.Add(t);
            }

            var onlyATexts = new List<TextEntry>();
            var onlyBTexts = new List<TextEntry>();
            var allTextKeys = new HashSet<string>(countA.Keys, StringComparer.Ordinal);
            foreach (var k in countB.Keys) allTextKeys.Add(k);

            foreach (var k in allTextKeys)
            {
                countA.TryGetValue(k, out var la);
                countB.TryGetValue(k, out var lb);
                int na = la != null ? la.Count : 0;
                int nb = lb != null ? lb.Count : 0;
                if (na > nb)
                {
                    for (int i = 0; i < na - nb; i++) onlyATexts.Add(la[i]);
                }
                else if (nb > na)
                {
                    for (int i = 0; i < nb - na; i++) onlyBTexts.Add(lb[i]);
                }
            }

            string csvPath = string.Empty;
            if (writeCsv)
            {
                string salidas = ScioPaths.SalidasDir();
                Directory.CreateDirectory(salidas);
                string nameA = Sanitize(Path.GetFileNameWithoutExtension(pathA));
                string nameB = Sanitize(Path.GetFileNameWithoutExtension(pathB));
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                csvPath = Path.Combine(salidas, "cad_diff_" + nameA + "_vs_" + nameB + "_" + stamp + ".csv");
                File.WriteAllLines(csvPath, csvRows, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }

            var byLayerArr = new JArray();
            foreach (var kv in byLayer
                .Where(k => k.Value.Removed + k.Value.Added + k.Value.Modified + k.Value.Moved > 0)
                .OrderByDescending(k => k.Value.Removed + k.Value.Added + k.Value.Modified + k.Value.Moved)
                .Take(40))
            {
                byLayerArr.Add(new JObject
                {
                    ["layer"] = kv.Key,
                    ["removed"] = kv.Value.Removed,
                    ["added"] = kv.Value.Added,
                    ["modified"] = kv.Value.Modified,
                    ["moved"] = kv.Value.Moved
                });
            }

            const int MaxTexts = 200;
            bool textsTruncated = onlyATexts.Count > MaxTexts || onlyBTexts.Count > MaxTexts;
            var textsOnlyAArr = new JArray(onlyATexts.Take(MaxTexts).Select(t => new JObject
            {
                ["text"] = t.Text,
                ["layer"] = t.Layer,
                ["x"] = Math.Round(t.XMm, 1),
                ["y"] = Math.Round(t.YMm, 1)
            }));
            var textsOnlyBArr = new JArray(onlyBTexts.Take(MaxTexts).Select(t => new JObject
            {
                ["text"] = t.Text,
                ["layer"] = t.Layer,
                ["x"] = Math.Round(t.XMm, 1),
                ["y"] = Math.Round(t.YMm, 1)
            }));

            var movedSampleArr = new JArray(movedSamples
                .OrderByDescending(m => m.Dist)
                .Take(50)
                .Select(m => new JArray(m.Handle, m.Type, m.Layer, m.Dist, m.Ax, m.Ay, m.Bx, m.By)));

            sw.Stop();
            var resp = new JObject
            {
                ["mode"] = "side_db_diff",
                ["a"] = new JObject { ["file"] = Path.GetFileName(pathA), ["entities"] = snapA.Count, ["units"] = unitsA },
                ["b"] = new JObject { ["file"] = Path.GetFileName(pathB), ["entities"] = snapB.Count, ["units"] = unitsB },
                ["handles"] = new JObject
                {
                    ["common"] = common,
                    ["removed"] = removed,
                    ["added"] = added,
                    ["modified"] = modified,
                    ["moved"] = moved,
                    ["matched_by_geometry"] = matchedByGeometry
                },
                ["normalize_xref_prefix"] = normalizeXrefPrefix,
                ["move_tolerance_mm"] = moveTolMm,
                ["by_layer"] = byLayerArr,
                ["texts_only_a"] = textsOnlyAArr,
                ["texts_only_b"] = textsOnlyBArr,
                ["moved_sample_format"] = "[handle, type, layer, dist_mm, ax, ay, bx, by]",
                ["moved_sample"] = movedSampleArr,
                ["texts_truncated"] = textsTruncated,
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["detail_csv"] = csvPath
            };

            CadLog.Info("cad_diff A=" + Path.GetFileName(pathA) + "(" + snapA.Count + ") B=" + Path.GetFileName(pathB) + "(" + snapB.Count + ") ms=" + sw.ElapsedMilliseconds + " bytes=" + Encoding.UTF8.GetByteCount(resp.ToString(Newtonsoft.Json.Formatting.None)));
            return resp;
        }

        private static readonly Regex XrefPrefixRegex = new Regex(@"^(?:[^$|]+\$\d+\$|[^|]+\|)+", RegexOptions.Compiled);

        private static string StripXrefPrefix(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            string stripped = XrefPrefixRegex.Replace(name, string.Empty);
            return string.IsNullOrEmpty(stripped) ? name : stripped;
        }

        private static Dictionary<string, EntitySnap> ExtractDrawing(
            string path,
            string spaceMode,
            string unitsOverrideRaw,
            List<Regex> ignoreLayers,
            bool normalizeXrefPrefix,
            out string sourceUnits,
            out List<TextEntry> texts)
        {
            var map = new Dictionary<string, EntitySnap>(StringComparer.OrdinalIgnoreCase);
            texts = new List<TextEntry>();

            using (var scope = CadSideDbScope.OpenSideFile(path))
            {
                Database db = scope.Database;
                Transaction tr = scope.Transaction;
                sourceUnits = db.Insunits.ToString();
                double scaleToMm = CadCoordKit.ResolveScaleToMm(db.Insunits, unitsOverrideRaw, out _);

                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var spaces = new List<ObjectId>();
                if (spaceMode == "model" || spaceMode == "all")
                    spaces.Add(bt[BlockTableRecord.ModelSpace]);
                if (spaceMode == "paper" || spaceMode == "all")
                {
                    foreach (ObjectId bid in bt)
                    {
                        var btr = (BlockTableRecord)tr.GetObject(bid, OpenMode.ForRead);
                        if (btr.IsLayout && bid != bt[BlockTableRecord.ModelSpace])
                            spaces.Add(bid);
                    }
                }

                foreach (ObjectId spId in spaces)
                {
                    var btr = (BlockTableRecord)tr.GetObject(spId, OpenMode.ForRead);
                    foreach (ObjectId eid in btr)
                    {
                        Entity ent = tr.GetObject(eid, OpenMode.ForRead) as Entity;
                        if (ent == null || ent.IsErased) continue;

                        string rawLayer = ent.Layer ?? "0";
                        string layer = normalizeXrefPrefix ? StripXrefPrefix(rawLayer) : rawLayer;
                        if (IsIgnored(rawLayer, ignoreLayers) || (normalizeXrefPrefix && IsIgnored(layer, ignoreLayers))) continue;

                        string handle = ent.Handle.ToString();
                        string typeName = ent.GetRXClass().DxfName;
                        string blockName = string.Empty;
                        double lenMm = 0.0, areaMm2 = 0.0, cxMm = 0.0, cyMm = 0.0;
                        string textNorm = string.Empty;

                        try
                        {
                            Extents3d ext = ent.GeometricExtents;
                            cxMm = 0.5 * (ext.MinPoint.X + ext.MaxPoint.X) * scaleToMm;
                            cyMm = 0.5 * (ext.MinPoint.Y + ext.MaxPoint.Y) * scaleToMm;
                        }
                        catch { }

                        if (ent is Curve c)
                        {
                            try { lenMm = (c.GetDistanceAtParameter(c.EndParam) - c.GetDistanceAtParameter(c.StartParam)) * scaleToMm; } catch { }
                            try { areaMm2 = c.Area * scaleToMm * scaleToMm; } catch { }
                        }
                        else if (ent is Hatch h)
                        {
                            try { areaMm2 = h.Area * scaleToMm * scaleToMm; } catch { }
                        }
                        else if (ent is DBText dt)
                        {
                            textNorm = CleanNorm(dt.TextString);
                            cxMm = dt.Position.X * scaleToMm;
                            cyMm = dt.Position.Y * scaleToMm;
                            if (!string.IsNullOrEmpty(textNorm))
                                texts.Add(new TextEntry { Text = textNorm, Layer = layer, XMm = cxMm, YMm = cyMm });
                        }
                        else if (ent is MText mt)
                        {
                            textNorm = CleanNorm(mt.Text);
                            cxMm = mt.Location.X * scaleToMm;
                            cyMm = mt.Location.Y * scaleToMm;
                            if (!string.IsNullOrEmpty(textNorm))
                                texts.Add(new TextEntry { Text = textNorm, Layer = layer, XMm = cxMm, YMm = cyMm });
                        }
                        else if (ent is BlockReference br)
                        {
                            cxMm = br.Position.X * scaleToMm;
                            cyMm = br.Position.Y * scaleToMm;
                            try
                            {
                                ObjectId dynId = br.DynamicBlockTableRecord.IsValid ? br.DynamicBlockTableRecord : br.BlockTableRecord;
                                var def = (BlockTableRecord)tr.GetObject(dynId, OpenMode.ForRead);
                                blockName = def.Name ?? br.Name ?? string.Empty;
                            }
                            catch { blockName = br.Name ?? string.Empty; }
                            if (normalizeXrefPrefix && !string.IsNullOrEmpty(blockName))
                                blockName = StripXrefPrefix(blockName);

                            if (br.AttributeCollection != null && br.AttributeCollection.Count > 0)
                            {
                                foreach (ObjectId attId in br.AttributeCollection)
                                {
                                    var ar = tr.GetObject(attId, OpenMode.ForRead) as AttributeReference;
                                    if (ar == null || ar.IsErased || ar.Invisible) continue;
                                    string attNorm = CleanNorm(ar.TextString);
                                    if (!string.IsNullOrEmpty(attNorm))
                                    {
                                        string attLayer = string.IsNullOrEmpty(ar.Layer) ? layer : (normalizeXrefPrefix ? StripXrefPrefix(ar.Layer) : ar.Layer);
                                        texts.Add(new TextEntry { Text = attNorm, Layer = attLayer, XMm = ar.Position.X * scaleToMm, YMm = ar.Position.Y * scaleToMm });
                                    }
                                }
                            }
                        }

                        map[handle] = new EntitySnap
                        {
                            Handle = handle,
                            Type = typeName,
                            Layer = layer,
                            Block = blockName,
                            LengthMm = lenMm,
                            AreaMm2 = areaMm2,
                            CxMm = cxMm,
                            CyMm = cyMm,
                            TextNorm = textNorm
                        };
                    }
                }

                scope.Complete();
            }

            return map;
        }

        private static string CleanNorm(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = CadCoordKit.CleanAutoCadText(raw, " ").Replace("\u2205", "Ø");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s;
        }

        private static bool IsIgnored(string layer, List<Regex> patterns)
        {
            for (int i = 0; i < patterns.Count; i++)
                if (patterns[i].IsMatch(layer)) return true;
            return false;
        }

        private static Regex GlobToRegex(string glob)
        {
            string escaped = Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".");
            return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }

        private static string Sanitize(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "dwg";
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
            string s = sb.ToString().Trim('_');
            return s.Length > 24 ? s.Substring(0, 24) : s;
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
