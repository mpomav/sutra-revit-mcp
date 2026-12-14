using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;
using Scio.Revit.Core;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// In-process AutoCAD / Civil 3D entity census.
    /// Streams full CSV to %USERPROFILE%\.scio\salidas\ so Scio.Server's SqliteIngestor
    /// automatically indexes it into scio_local.db for scio_query_local.
    /// </summary>
    internal static class CadCensoCommand
    {
        private sealed class GroupRow
        {
            public string Space;
            public string EntityType;
            public string Layer;
            public string BlockName;
            public int Count;
            public double TotalLength;
            public double TotalArea;
        }

        public static JObject Execute(JObject args)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string spaceMode = ((string)args["space"] ?? "model").Trim().ToLowerInvariant();
            string layerFilter = ((string)args["layer_filter"] ?? "").Trim();
            string unitsOverrideRaw = (string)args["units_override"];
            int maxGroups = Math.Max(1, Math.Min(500, (int?)args["max_groups"] ?? 50));

            var groups = new Dictionary<string, GroupRow>(StringComparer.Ordinal);
            var rawRows = new List<string>();
            rawRows.Add("handle,space,entity_type,layer,block_name,length,area,color_index,cx,cy,x0,y0,x1,y1,texto_norm");

            int totalEntities = 0;
            string docName = "drawing";
            string unitsStr = "";
            double scaleToMm = 1.0;
            string unitsOverride = null;
            bool isSideDb = false;

            using (var scope = CadSideDbScope.Open(args))
            {
                Database db = scope.Database;
                Transaction tr = scope.Transaction;
                isSideDb = scope.IsSideDatabase;
                docName = scope.DrawingName;
                unitsStr = db.Insunits.ToString();
                scaleToMm = CadCoordKit.ResolveScaleToMm(db.Insunits, unitsOverrideRaw, out unitsOverride);

                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var spacesToScan = new List<KeyValuePair<string, ObjectId>>();

                if (spaceMode == "model" || spaceMode == "all")
                    spacesToScan.Add(new KeyValuePair<string, ObjectId>("Model", bt[BlockTableRecord.ModelSpace]));

                if (spaceMode == "paper" || spaceMode == "all")
                {
                    foreach (ObjectId bid in bt)
                    {
                        var btr = (BlockTableRecord)tr.GetObject(bid, OpenMode.ForRead);
                        if (btr.IsLayout && bid != bt[BlockTableRecord.ModelSpace])
                            spacesToScan.Add(new KeyValuePair<string, ObjectId>(btr.Name, bid));
                    }
                }

                foreach (var sp in spacesToScan)
                {
                    var btr = (BlockTableRecord)tr.GetObject(sp.Value, OpenMode.ForRead);
                    foreach (ObjectId eid in btr)
                    {
                        Entity ent = tr.GetObject(eid, OpenMode.ForRead) as Entity;
                        if (ent == null || ent.IsErased) continue;

                        string layer = ent.Layer ?? "";
                        if (!string.IsNullOrEmpty(layerFilter) &&
                            layer.IndexOf(layerFilter, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        string typeName = ent.GetRXClass().DxfName;
                        string blockName = "";
                        if (ent is BlockReference br)
                        {
                            try
                            {
                                ObjectId dynId = br.DynamicBlockTableRecord.IsValid ? br.DynamicBlockTableRecord : br.BlockTableRecord;
                                var def = (BlockTableRecord)tr.GetObject(dynId, OpenMode.ForRead);
                                blockName = def.Name ?? "";
                            }
                            catch { blockName = br.Name ?? ""; }
                        }

                        double length = TryGetLength(ent);
                        double area = TryGetArea(ent);
                        totalEntities++;

                        string key = sp.Key + "|" + typeName + "|" + layer + "|" + blockName;
                        if (!groups.TryGetValue(key, out GroupRow g))
                        {
                            g = new GroupRow
                            {
                                Space = sp.Key,
                                EntityType = typeName,
                                Layer = layer,
                                BlockName = blockName
                            };
                            groups[key] = g;
                        }
                        g.Count++;
                        g.TotalLength += length;
                        g.TotalArea += area;

                        double cx = 0, cy = 0, x0 = 0, y0 = 0, x1 = 0, y1 = 0;
                        try
                        {
                            Extents3d ext = ent.GeometricExtents;
                            x0 = ext.MinPoint.X; y0 = ext.MinPoint.Y;
                            x1 = ext.MaxPoint.X; y1 = ext.MaxPoint.Y;
                            cx = 0.5 * (x0 + x1);
                            cy = 0.5 * (y0 + y1);
                        }
                        catch { }

                        string textoNorm = string.Empty;
                        if (ent is DBText dt)
                        {
                            textoNorm = CadCoordKit.CleanAutoCadText(dt.TextString, " ").Replace("\u2205", "Ø");
                            cx = dt.Position.X; cy = dt.Position.Y;
                        }
                        else if (ent is MText mt)
                        {
                            textoNorm = CadCoordKit.CleanAutoCadText(mt.Text, " ").Replace("\u2205", "Ø");
                            cx = mt.Location.X; cy = mt.Location.Y;
                        }
                        else if (ent is BlockReference brPos)
                        {
                            cx = brPos.Position.X; cy = brPos.Position.Y;
                        }

                        rawRows.Add(string.Join(",",
                            Csv(ent.Handle.ToString()),
                            Csv(sp.Key),
                            Csv(typeName),
                            Csv(layer),
                            Csv(blockName),
                            length.ToString("0.####", CultureInfo.InvariantCulture),
                            area.ToString("0.####", CultureInfo.InvariantCulture),
                            ent.ColorIndex.ToString(CultureInfo.InvariantCulture),
                            (cx * scaleToMm).ToString("0.##", CultureInfo.InvariantCulture),
                            (cy * scaleToMm).ToString("0.##", CultureInfo.InvariantCulture),
                            (x0 * scaleToMm).ToString("0.##", CultureInfo.InvariantCulture),
                            (y0 * scaleToMm).ToString("0.##", CultureInfo.InvariantCulture),
                            (x1 * scaleToMm).ToString("0.##", CultureInfo.InvariantCulture),
                            (y1 * scaleToMm).ToString("0.##", CultureInfo.InvariantCulture),
                            Csv(textoNorm)));
                    }
                }

                scope.Complete();
            }

            string salidasDir = Path.Combine(ScioPaths.DataRoot(), "salidas");
            Directory.CreateDirectory(salidasDir);
            string safeDoc = SanitizeFileName(Path.GetFileNameWithoutExtension(docName));
            string csvPath = Path.Combine(salidasDir, "cad_censo_" + safeDoc + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            File.WriteAllLines(csvPath, rawRows, new UTF8Encoding(false));
            sw.Stop();
            CadLog.Info("cad_censo path=" + docName + " side=" + isSideDb + " entities=" + totalEntities + " ms=" + sw.ElapsedMilliseconds);

            var sorted = groups.Values.OrderByDescending(x => x.Count).ToList();
            var sample = new JArray();
            foreach (GroupRow g in sorted.Take(maxGroups))
            {
                sample.Add(new JObject
                {
                    ["space"] = g.Space,
                    ["entity_type"] = g.EntityType,
                    ["layer"] = g.Layer,
                    ["block_name"] = g.BlockName,
                    ["count"] = g.Count,
                    ["total_length"] = Math.Round(g.TotalLength, 4),
                    ["total_area"] = Math.Round(g.TotalArea, 4)
                });
            }

            var resp = new JObject
            {
                ["document"] = docName,
                ["is_side_database"] = isSideDb,
                ["units"] = unitsStr,
                ["source_units"] = unitsStr,
                ["scale_to_mm"] = scaleToMm,
                ["space"] = spaceMode,
                ["total_entities"] = totalEntities,
                ["total_groups"] = sorted.Count,
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["csv_path"] = csvPath,
                ["top_groups"] = sample
            };
            if (!string.IsNullOrEmpty(unitsOverride)) resp["units_override"] = unitsOverride;
            return resp;
        }

        private static double TryGetLength(Entity ent)
        {
            try
            {
                if (ent is Curve c)
                    return c.GetDistanceAtParameter(c.EndParam) - c.GetDistanceAtParameter(c.StartParam);
            }
            catch { }
            return 0.0;
        }

        private static double TryGetArea(Entity ent)
        {
            try
            {
                if (ent is Curve c && c.Closed) return c.Area;
                if (ent is Hatch h) return h.Area;
                if (ent is Region r) return r.Area;
            }
            catch { }
            return 0.0;
        }

        private static string Csv(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            if (v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + v.Replace("\"", "\"\"") + "\"";
            return v;
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "drawing";
            var sb = new StringBuilder();
            foreach (char c in name)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.ToString();
        }
    }
}
