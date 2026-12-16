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

namespace Scio.Server.Local
{
    /// <summary>
    /// T66: Compares INSERT block placements between two DWG versions (via CSVs or live CAD export),
    /// classifies removed / added / moved blocks, and cross-matches them against a Revit category
    /// so the agent gets ready-to-run move, delete, and add action lists.
    /// </summary>
    internal static class CadDiffToModelTool
    {
        private sealed class InsertRec
        {
            public string Handle = string.Empty;
            public string Block = string.Empty;
            public string Layer = string.Empty;
            public double XMm, YMm, RotDeg;
        }

        private sealed class RevitRec
        {
            public long Id;
            public string Family = string.Empty;
            public string Type = string.Empty;
            public double XMm, YMm;
        }

        public static async Task<JObject> HandleAsync(ServerToolRegistry registry, JObject args, CancellationToken ct)
        {
            string csvA = (args.Value<string>("csv_a") ?? string.Empty).Trim();
            string csvB = (args.Value<string>("csv_b") ?? string.Empty).Trim();
            string pathA = (args.Value<string>("path_a") ?? string.Empty).Trim();
            string pathB = (args.Value<string>("path_b") ?? string.Empty).Trim();
            string blockFilter = (args.Value<string>("block_filter") ?? string.Empty).Trim();
            string layerFilter = (args.Value<string>("layer_filter") ?? string.Empty).Trim();
            string revitCategory = (args.Value<string>("revit_category") ?? string.Empty).Trim();
            string revitLevel = (args.Value<string>("revit_level") ?? string.Empty).Trim();
            double matchTolMm = Math.Max(5.0, args.Value<double?>("match_tolerance_mm") ?? 150.0);
            double maxMoveMm = Math.Max(matchTolMm, args.Value<double?>("max_move_mm") ?? 2500.0);
            double offsetXMm = args.Value<double?>("offset_x_mm") ?? 0.0;
            double offsetYMm = args.Value<double?>("offset_y_mm") ?? 0.0;

            if (string.IsNullOrEmpty(csvA) && !string.IsNullOrEmpty(pathA))
                csvA = await ExportInsertsFromDwgAsync(registry, pathA, args.Value<string>("units_override"), ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(csvB) && !string.IsNullOrEmpty(pathB))
                csvB = await ExportInsertsFromDwgAsync(registry, pathB, args.Value<string>("units_override"), ct).ConfigureAwait(false);

            if (string.IsNullOrEmpty(csvA) || !File.Exists(csvA))
                throw new ToolRefusalException("Provide an existing 'csv_a' or 'path_a' DWG.");
            if (string.IsNullOrEmpty(csvB) || !File.Exists(csvB))
                throw new ToolRefusalException("Provide an existing 'csv_b' or 'path_b' DWG.");

            var insA = LoadInsertsCsv(csvA, blockFilter, layerFilter, offsetXMm, offsetYMm);
            var insB = LoadInsertsCsv(csvB, blockFilter, layerFilter, offsetXMm, offsetYMm);

            // Pair unchanged blocks within matchTolMm first, then detect moves within maxMoveMm
            var usedB = new bool[insB.Count];
            var unmatchedA = new List<InsertRec>();
            int unchanged = 0;

            foreach (var a in insA)
            {
                int best = FindNearest(a, insB, usedB, matchTolMm, requireSameBlock: true);
                if (best >= 0) { usedB[best] = true; unchanged++; }
                else unmatchedA.Add(a);
            }

            var movedBlocks = new List<(InsertRec A, InsertRec B, double Dx, double Dy, double Dist)>();
            var removedBlocks = new List<InsertRec>();
            foreach (var a in unmatchedA)
            {
                int best = FindNearest(a, insB, usedB, maxMoveMm, requireSameBlock: true);
                if (best >= 0)
                {
                    usedB[best] = true;
                    var b = insB[best];
                    double dx = b.XMm - a.XMm, dy = b.YMm - a.YMm;
                    movedBlocks.Add((a, b, dx, dy, Math.Sqrt(dx * dx + dy * dy)));
                }
                else removedBlocks.Add(a);
            }

            var addedBlocks = new List<InsertRec>();
            for (int i = 0; i < insB.Count; i++)
                if (!usedB[i]) addedBlocks.Add(insB[i]);

            // Optional cross-match with live Revit category
            var toMove = new JArray();
            var toDelete = new JArray();
            var toAdd = new JArray();
            int revitCount = 0;

            if (!string.IsNullOrEmpty(revitCategory))
            {
                var revitEls = await QueryRevitElementsAsync(registry, revitCategory, revitLevel, ct).ConfigureAwait(false);
                revitCount = revitEls.Count;
                var usedRevit = new bool[revitEls.Count];

                foreach (var mv in movedBlocks)
                {
                    int ri = FindNearestRevit(mv.A.XMm, mv.A.YMm, revitEls, usedRevit, matchTolMm * 2.0);
                    if (ri >= 0)
                    {
                        usedRevit[ri] = true;
                        toMove.Add(new JObject
                        {
                            ["id"] = revitEls[ri].Id,
                            ["block"] = mv.A.Block,
                            ["translation_mm"] = new JArray(Math.Round(mv.Dx, 1), Math.Round(mv.Dy, 1), 0.0),
                            ["distance_mm"] = Math.Round(mv.Dist, 1)
                        });
                    }
                }

                foreach (var rem in removedBlocks)
                {
                    int ri = FindNearestRevit(rem.XMm, rem.YMm, revitEls, usedRevit, matchTolMm * 2.0);
                    if (ri >= 0)
                    {
                        usedRevit[ri] = true;
                        toDelete.Add(new JObject
                        {
                            ["id"] = revitEls[ri].Id,
                            ["block"] = rem.Block,
                            ["x_mm"] = Math.Round(rem.XMm, 1),
                            ["y_mm"] = Math.Round(rem.YMm, 1)
                        });
                    }
                }
            }

            foreach (var add in addedBlocks)
            {
                toAdd.Add(new JObject
                {
                    ["block"] = add.Block,
                    ["layer"] = add.Layer,
                    ["location_mm"] = new JArray(Math.Round(add.XMm, 1), Math.Round(add.YMm, 1), 0.0),
                    ["rotation_deg"] = Math.Round(add.RotDeg, 1)
                });
            }

            return new JObject
            {
                ["inserts_a"] = insA.Count,
                ["inserts_b"] = insB.Count,
                ["unchanged"] = unchanged,
                ["moved_count"] = movedBlocks.Count,
                ["removed_count"] = removedBlocks.Count,
                ["added_count"] = addedBlocks.Count,
                ["revit_elements_scanned"] = revitCount,
                ["to_move"] = toMove,
                ["to_delete"] = toDelete,
                ["to_add"] = toAdd
            };
        }

        private static async Task<string> ExportInsertsFromDwgAsync(ServerToolRegistry registry, string dwgPath, string? unitsOverride, CancellationToken ct)
        {
            var expArgs = new JObject
            {
                ["path"] = dwgPath,
                ["types"] = new JArray("INSERT"),
                ["include_entities"] = true
            };
            if (!string.IsNullOrEmpty(unitsOverride)) expArgs["units_override"] = unitsOverride;
            var req = new ToolRequest { RequestId = Guid.NewGuid().ToString("N"), Tool = "scio_cad_export_texts", Arguments = expArgs, TimeoutMs = 120_000 };
            var resp = await registry.DispatchAsync(req, ct).ConfigureAwait(false);
            if (!resp.Ok || resp.Data is not JObject d)
                throw new ToolRefusalException($"Failed to export INSERTs from '{dwgPath}': {resp.Error?.Message ?? resp.Summary}");
            return d.Value<string>("entities_csv_path") ?? d.Value<string>("csv_path") ?? string.Empty;
        }

        private static async Task<List<RevitRec>> QueryRevitElementsAsync(ServerToolRegistry registry, string category, string level, CancellationToken ct)
        {
            var qArgs = new JObject { ["category"] = category, ["include_location"] = true, ["limit"] = 2000 };
            if (!string.IsNullOrEmpty(level)) qArgs["level"] = level;
            var req = new ToolRequest { RequestId = Guid.NewGuid().ToString("N"), Tool = "scio_list_elements", Arguments = qArgs, TimeoutMs = 60_000 };
            var resp = await registry.DispatchAsync(req, ct).ConfigureAwait(false);
            var list = new List<RevitRec>();
            if (!resp.Ok || resp.Data is not JObject d || d["elements"] is not JArray arr) return list;

            foreach (var el in arr.OfType<JObject>())
            {
                double x = 0, y = 0;
                if (el["point_mm"] is JArray pt && pt.Count >= 2) { x = pt[0].Value<double>(); y = pt[1].Value<double>(); }
                else if (el["bbox_mm"] is JArray bb && bb.Count >= 4) { x = 0.5 * (bb[0].Value<double>() + bb[3].Value<double>()); y = 0.5 * (bb[1].Value<double>() + bb[4].Value<double>()); }
                else continue;

                list.Add(new RevitRec
                {
                    Id = el.Value<long>("id"),
                    Family = el.Value<string>("family") ?? string.Empty,
                    Type = el.Value<string>("type") ?? string.Empty,
                    XMm = x,
                    YMm = y
                });
            }
            return list;
        }

        private static List<InsertRec> LoadInsertsCsv(string path, string blockFilter, string layerFilter, double offX, double offY)
        {
            var list = new List<InsertRec>();
            var lines = File.ReadAllLines(path, Encoding.UTF8);
            if (lines.Length < 2) return list;
            var hdr = lines[0].TrimStart('\uFEFF').Split(',').Select(h => h.Trim().Trim('"').ToLowerInvariant()).ToArray();
            int iKind = Array.IndexOf(hdr, "kind"); if (iKind < 0) iKind = Array.IndexOf(hdr, "tipo");
            int iLayer = Array.IndexOf(hdr, "layer"); if (iLayer < 0) iLayer = Array.IndexOf(hdr, "capa");
            int iX = Array.IndexOf(hdr, "x1_mm"); if (iX < 0) iX = Array.IndexOf(hdr, "x_mm");
            int iY = Array.IndexOf(hdr, "y1_mm"); if (iY < 0) iY = Array.IndexOf(hdr, "y_mm");
            int iRot = Array.IndexOf(hdr, "rot_deg");
            int iBlk = Array.IndexOf(hdr, "block"); if (iBlk < 0) iBlk = Array.IndexOf(hdr, "texto_norm");
            int iHandle = Array.IndexOf(hdr, "handle");

            for (int i = 1; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i])) continue;
                var cols = lines[i].Split(',').Select(c => c.Trim().Trim('"')).ToArray();
                if (iKind >= 0 && iKind < cols.Length && !cols[iKind].Equals("INSERT", StringComparison.OrdinalIgnoreCase)) continue;
                string blk = iBlk >= 0 && iBlk < cols.Length ? cols[iBlk] : string.Empty;
                string lay = iLayer >= 0 && iLayer < cols.Length ? cols[iLayer] : string.Empty;
                if (!string.IsNullOrEmpty(blockFilter) && blk.IndexOf(blockFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (!string.IsNullOrEmpty(layerFilter) && lay.IndexOf(layerFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (iX < 0 || iY < 0 || iX >= cols.Length || iY >= cols.Length) continue;
                if (!double.TryParse(cols[iX], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)) continue;
                if (!double.TryParse(cols[iY], NumberStyles.Float, CultureInfo.InvariantCulture, out double y)) continue;
                double rot = 0.0;
                if (iRot >= 0 && iRot < cols.Length) double.TryParse(cols[iRot], NumberStyles.Float, CultureInfo.InvariantCulture, out rot);

                list.Add(new InsertRec
                {
                    Handle = iHandle >= 0 && iHandle < cols.Length ? cols[iHandle] : string.Empty,
                    Block = blk,
                    Layer = lay,
                    XMm = x + offX,
                    YMm = y + offY,
                    RotDeg = rot
                });
            }
            return list;
        }

        private static int FindNearest(InsertRec a, List<InsertRec> listB, bool[] usedB, double maxDist, bool requireSameBlock)
        {
            int best = -1; double bestD = maxDist;
            for (int i = 0; i < listB.Count; i++)
            {
                if (usedB[i]) continue;
                if (requireSameBlock && !string.Equals(a.Block, listB[i].Block, StringComparison.OrdinalIgnoreCase)) continue;
                double dx = listB[i].XMm - a.XMm, dy = listB[i].YMm - a.YMm;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d <= bestD) { bestD = d; best = i; }
            }
            return best;
        }

        private static int FindNearestRevit(double xMm, double yMm, List<RevitRec> list, bool[] used, double maxDist)
        {
            int best = -1; double bestD = maxDist;
            for (int i = 0; i < list.Count; i++)
            {
                if (used[i]) continue;
                double dx = list[i].XMm - xMm, dy = list[i].YMm - yMm;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d <= bestD) { bestD = d; best = i; }
            }
            return best;
        }
    }
}
