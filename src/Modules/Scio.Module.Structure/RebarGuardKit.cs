using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Structure
{
    /*
     *   +---o-------o---+
     *   |               |   "Primero dry-run, luego presupuesto, y recien se arma.
     *   |   ESTRIBO     |    Cero barras duplicadas en obra." — Marco / SCIO DC
     *   +---o-------o---+
     */
    /// <summary>
    /// Shared rebar helpers for T42-T60 & P18:
    /// - T47: skip_if_armed (existing rebar with same Comments/rule) and skip_duplicate_hosts (same type + bbox +-5mm).
    /// - T50: solid-geometry world bounds extraction (ignores offset LocationCurve).
    /// - T52: type_exact=true default in host filters.
    /// - T54: analytical dry-run weight estimation (works before Revit Regenerate/Commit).
    /// - P18: O(N) 2D spatial-grid column support classifier.
    /// - Multi-year Revit 2023-2027 Rebar.CreateFromCurves wrapper.
    /// </summary>
    internal static class RebarGuardKit
    {
        public static HashSet<long> CollectArmedHostIds(Document doc, string? commentsFilter)
        {
            var armed = new HashSet<long>();
            string commNorm = (commentsFilter ?? string.Empty).Trim();

            foreach (Rebar rb in new FilteredElementCollector(doc).OfClass(typeof(Rebar)).WhereElementIsNotElementType().Cast<Rebar>())
            {
                long hostId = IdCompat.ToInt64(rb.GetHostId());
                if (hostId <= 0) continue;

                if (string.IsNullOrEmpty(commNorm))
                {
                    armed.Add(hostId);
                    continue;
                }

                string rbComm = (rb.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(rbComm) &&
                    (string.Equals(rbComm, commNorm, StringComparison.OrdinalIgnoreCase) ||
                     rbComm.IndexOf(commNorm, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    armed.Add(hostId);
                }
            }
            return armed;
        }

        public static HashSet<long> DetectDuplicateHostIds(
            Document doc,
            IEnumerable<long> hostIds,
            double tolMm,
            out List<(long DuplicateId, long KeptId)> duplicates)
        {
            duplicates = new List<(long, long)>();
            var dupSet = new HashSet<long>();
            double tolFt = UnitKit.MmToFeet(Math.Max(0.5, tolMm));

            var seenByType = new Dictionary<long, List<(long Id, BoundingBoxXYZ Bb)>>();
            foreach (long id in hostIds.Distinct().OrderBy(x => x))
            {
                Element? el = doc.GetElement(IdCompat.FromInt64(id));
                if (el == null) continue;
                var bb = el.get_BoundingBox(null);
                if (bb == null) continue;

                long typeId = IdCompat.ToInt64(el.GetTypeId());
                if (!seenByType.TryGetValue(typeId, out var list))
                {
                    list = new List<(long, BoundingBoxXYZ)>();
                    seenByType[typeId] = list;
                }

                long matchedKeptId = -1;
                foreach (var prev in list)
                {
                    if (Math.Abs(bb.Min.X - prev.Bb.Min.X) <= tolFt &&
                        Math.Abs(bb.Min.Y - prev.Bb.Min.Y) <= tolFt &&
                        Math.Abs(bb.Min.Z - prev.Bb.Min.Z) <= tolFt &&
                        Math.Abs(bb.Max.X - prev.Bb.Max.X) <= tolFt &&
                        Math.Abs(bb.Max.Y - prev.Bb.Max.Y) <= tolFt &&
                        Math.Abs(bb.Max.Z - prev.Bb.Max.Z) <= tolFt)
                    {
                        matchedKeptId = prev.Id;
                        break;
                    }
                }

                if (matchedKeptId > 0)
                {
                    dupSet.Add(id);
                    duplicates.Add((id, matchedKeptId));
                }
                else
                {
                    list.Add((id, bb));
                }
            }

            return dupSet;
        }

        public static List<Element> FilterHosts(Document doc, BuiltInCategory bic, JObject? filter)
        {
            var list = new List<Element>();
            if (filter != null && filter["host_ids"] is JArray explicitIds && explicitIds.Count > 0)
            {
                foreach (var idTok in explicitIds)
                {
                    var el = RevitElementKit.ResolveElement(doc, idTok);
                    if (el != null) list.Add(el);
                }
                return list;
            }

            string levelFilter = (filter?.Value<string>("level") ?? string.Empty).Trim();
            string famFilter = (filter?.Value<string>("family") ?? string.Empty).Trim();
            string typeFilter = (filter?.Value<string>("type") ?? string.Empty).Trim();
            // T52: Exact type match by default so "C2" never accidentally matches "C2 ADMIN".
            bool typeExact = filter?.Value<bool?>("type_exact") ?? true;
            string paramName = (filter?.Value<string>("param_name") ?? string.Empty).Trim();
            string paramVal = (filter?.Value<string>("param_value") ?? string.Empty).Trim();

            foreach (var el in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType())
            {
                if (!string.IsNullOrEmpty(levelFilter))
                {
                    string lvlName = (el.LevelId != null && el.LevelId != ElementId.InvalidElementId)
                        ? (doc.GetElement(el.LevelId)?.Name ?? string.Empty)
                        : string.Empty;
                    if (!string.Equals(lvlName, levelFilter, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (!string.IsNullOrEmpty(famFilter) || !string.IsNullOrEmpty(typeFilter))
                {
                    var et = doc.GetElement(el.GetTypeId()) as ElementType;
                    if (!string.IsNullOrEmpty(famFilter) && (et?.FamilyName ?? string.Empty).IndexOf(famFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    if (!string.IsNullOrEmpty(typeFilter))
                    {
                        string tName = et?.Name ?? el.Name ?? string.Empty;
                        bool matchedType = typeExact
                            ? string.Equals(tName.Trim(), typeFilter, StringComparison.OrdinalIgnoreCase)
                            : tName.IndexOf(typeFilter, StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!matchedType) continue;
                    }
                }
                if (!string.IsNullOrEmpty(paramName))
                {
                    var p = RevitElementKit.FindParameter(el, paramName, includeType: true);
                    if (p == null) continue;
                    if (!string.IsNullOrEmpty(paramVal) && RevitElementKit.ReadParameterDisplay(p).IndexOf(paramVal, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                }
                list.Add(el);
            }
            return list;
        }

        public static RebarBarType? ResolveBarType(Document doc, string? name)
        {
            var all = new FilteredElementCollector(doc).OfClass(typeof(RebarBarType)).Cast<RebarBarType>().ToList();
            if (all.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(name)) return all[0];

            string q = name!.Trim();
            var exact = all.FirstOrDefault(b => string.Equals(b.Name, q, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;

            var match = RebarBarTypeMatcher.MatchExact(q, all.Select(b => b.Name ?? string.Empty).ToList());
            if (match.Ok && !string.IsNullOrEmpty(match.MatchedName))
            {
                var matched = all.FirstOrDefault(b => string.Equals((b.Name ?? string.Empty).Trim(), match.MatchedName, StringComparison.OrdinalIgnoreCase));
                if (matched != null) return matched;
            }

            return all.FirstOrDefault(b => (b.Name ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public static double GetBarDiameterMm(RebarBarType barType)
        {
            try
            {
                double nom = UnitKit.FeetToMm(barType.BarNominalDiameter);
                if (nom > 0.1) return nom;
            }
            catch { }
            try
            {
                double mod = UnitKit.FeetToMm(barType.BarModelDiameter);
                if (mod > 0.1) return mod;
            }
            catch { }
            return 12.7;
        }

        /// <summary>
        /// T54: Computes accurate rebar weight (kg) even during dry_run before Revit Regenerate()
        /// populates REBAR_ELEM_TOTAL_LENGTH, by falling back to curve lengths * quantity * linear mass.
        /// </summary>
        public static double EstimateRebarWeightKg(Document doc, Rebar rebar, IList<Curve> curves, RebarBarType barType, int quantityHint = 0)
        {
            double fromRevit = 0.0;
            try { fromRevit = QueryStructureCommand.EstimateRebarKg(doc, rebar); } catch { }
            if (fromRevit > 1e-4)
                return fromRevit;

            double singleBarFt = 0.0;
            if (curves != null)
            {
                for (int i = 0; i < curves.Count; i++)
                {
                    try { singleBarFt += curves[i].Length; } catch { }
                }
            }
            if (singleBarFt <= 1e-6) return 0.0;

            int qty = 1;
            try { qty = Math.Max(1, rebar.Quantity); } catch { }
            if (quantityHint > qty) qty = quantityHint;

            double totalLenM = UnitKit.FeetToMm(singleBarFt) / 1000.0 * qty;
            double diaM = GetBarDiameterMm(barType) / 1000.0;
            double kgPerM = Math.PI * 0.25 * diaM * diaM * 7850.0;
            return totalLenM * kgPerM;
        }

        /// <summary>
        /// T50: Extracts the true concrete solid world bounding box (ignoring offset LocationCurves
        /// or invisible analytical lines that inflate Element.get_BoundingBox).
        /// </summary>
        public static bool TryGetSolidWorldBounds(Element el, out double minX, out double minY, out double minZ, out double maxX, out double maxY, out double maxZ)
        {
            minX = minY = minZ = double.MaxValue;
            maxX = maxY = maxZ = double.MinValue;
            bool found = false;

            try
            {
                var opt = new Options
                {
                    ComputeReferences = false,
                    IncludeNonVisibleObjects = false,
                    DetailLevel = ViewDetailLevel.Coarse
                };
                GeometryElement? geom = el.get_Geometry(opt);
                if (geom != null)
                    AccumulateSolidBounds(geom, Transform.Identity, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ, ref found);
            }
            catch { }

            if (!found)
            {
                var bb = el.get_BoundingBox(null);
                if (bb == null) return false;
                minX = bb.Min.X; minY = bb.Min.Y; minZ = bb.Min.Z;
                maxX = bb.Max.X; maxY = bb.Max.Y; maxZ = bb.Max.Z;
                return true;
            }
            return true;
        }

        private static void AccumulateSolidBounds(
            GeometryElement geom,
            Transform parentXf,
            ref double minX, ref double minY, ref double minZ,
            ref double maxX, ref double maxY, ref double maxZ,
            ref bool found)
        {
            foreach (GeometryObject obj in geom)
            {
                if (obj is Solid s && s.Volume > 1e-6)
                {
                    var bb = s.GetBoundingBox();
                    if (bb == null) continue;
                    Transform xf = parentXf.Multiply(bb.Transform);
                    double x0 = bb.Min.X, y0 = bb.Min.Y, z0 = bb.Min.Z;
                    double x1 = bb.Max.X, y1 = bb.Max.Y, z1 = bb.Max.Z;
                    XYZ[] corners =
                    {
                        xf.OfPoint(new XYZ(x0, y0, z0)), xf.OfPoint(new XYZ(x1, y0, z0)),
                        xf.OfPoint(new XYZ(x0, y1, z0)), xf.OfPoint(new XYZ(x1, y1, z0)),
                        xf.OfPoint(new XYZ(x0, y0, z1)), xf.OfPoint(new XYZ(x1, y0, z1)),
                        xf.OfPoint(new XYZ(x0, y1, z1)), xf.OfPoint(new XYZ(x1, y1, z1))
                    };
                    for (int i = 0; i < corners.Length; i++)
                    {
                        var c = corners[i];
                        if (c.X < minX) minX = c.X;
                        if (c.Y < minY) minY = c.Y;
                        if (c.Z < minZ) minZ = c.Z;
                        if (c.X > maxX) maxX = c.X;
                        if (c.Y > maxY) maxY = c.Y;
                        if (c.Z > maxZ) maxZ = c.Z;
                    }
                    found = true;
                }
                else if (obj is GeometryInstance gi)
                {
                    var instGeom = gi.GetInstanceGeometry();
                    if (instGeom != null)
                        AccumulateSolidBounds(instGeom, parentXf, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ, ref found);
                }
            }
        }

        /// <summary>
        /// P18: O(N) 2D spatial-grid classifier for column supports (replaces O(N^2) SpatialRelateKit scans):
        /// populates onFoundationIds (Case A) and hasColumnAboveIds (Case B) in milliseconds.
        /// </summary>
        public static void ClassifyColumnsFastGrid(Document doc, out HashSet<long> onFoundationIds, out HashSet<long> hasColumnAboveIds)
        {
            onFoundationIds = new HashSet<long>();
            hasColumnAboveIds = new HashSet<long>();

            const double cellFt = 3.28084; // ~1.0 m grid cells
            double xyTolFt = UnitKit.MmToFeet(50.0);
            double zTolFt = UnitKit.MmToFeet(120.0);

            var colBoxes = new List<(long Id, double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)>();
            foreach (var el in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralColumns).WhereElementIsNotElementType())
            {
                var bb = el.get_BoundingBox(null);
                if (bb == null) continue;
                colBoxes.Add((IdCompat.ToInt64(el.Id), bb.Min.X, bb.Min.Y, bb.Min.Z, bb.Max.X, bb.Max.Y, bb.Max.Z));
            }

            var foundGrid = new Dictionary<(int, int), List<(double MinX, double MinY, double MaxX, double MaxY, double MaxZ)>>();
            foreach (var el in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFoundation).WhereElementIsNotElementType())
            {
                var bb = el.get_BoundingBox(null);
                if (bb == null) continue;
                int ix0 = (int)Math.Floor((bb.Min.X - xyTolFt) / cellFt);
                int ix1 = (int)Math.Floor((bb.Max.X + xyTolFt) / cellFt);
                int iy0 = (int)Math.Floor((bb.Min.Y - xyTolFt) / cellFt);
                int iy1 = (int)Math.Floor((bb.Max.Y + xyTolFt) / cellFt);
                var rec = (bb.Min.X, bb.Min.Y, bb.Max.X, bb.Max.Y, bb.Max.Z);
                for (int ix = ix0; ix <= ix1; ix++)
                {
                    for (int iy = iy0; iy <= iy1; iy++)
                    {
                        var key = (ix, iy);
                        if (!foundGrid.TryGetValue(key, out var list))
                            foundGrid[key] = list = new List<(double, double, double, double, double)>();
                        list.Add(rec);
                    }
                }
            }

            var colGrid = new Dictionary<(int, int), List<int>>();
            for (int i = 0; i < colBoxes.Count; i++)
            {
                var c = colBoxes[i];
                int ix = (int)Math.Floor(0.5 * (c.MinX + c.MaxX) / cellFt);
                int iy = (int)Math.Floor(0.5 * (c.MinY + c.MaxY) / cellFt);
                var key = (ix, iy);
                if (!colGrid.TryGetValue(key, out var list))
                    colGrid[key] = list = new List<int>();
                list.Add(i);
            }

            for (int i = 0; i < colBoxes.Count; i++)
            {
                var c = colBoxes[i];
                double cx = 0.5 * (c.MinX + c.MaxX);
                double cy = 0.5 * (c.MinY + c.MaxY);
                int ix = (int)Math.Floor(cx / cellFt);
                int iy = (int)Math.Floor(cy / cellFt);

                if (foundGrid.TryGetValue((ix, iy), out var fList))
                {
                    for (int k = 0; k < fList.Count; k++)
                    {
                        var f = fList[k];
                        if (cx >= f.MinX - xyTolFt && cx <= f.MaxX + xyTolFt &&
                            cy >= f.MinY - xyTolFt && cy <= f.MaxY + xyTolFt &&
                            Math.Abs(c.MinZ - f.MaxZ) <= zTolFt)
                        {
                            onFoundationIds.Add(c.Id);
                            break;
                        }
                    }
                }

                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        if (!colGrid.TryGetValue((ix + dx, iy + dy), out var neighbors)) continue;
                        for (int k = 0; k < neighbors.Count; k++)
                        {
                            int j = neighbors[k];
                            if (j == i) continue;
                            var upper = colBoxes[j];
                            if (Math.Abs(upper.MinZ - c.MaxZ) <= zTolFt &&
                                upper.MaxX >= c.MinX - xyTolFt && upper.MinX <= c.MaxX + xyTolFt &&
                                upper.MaxY >= c.MinY - xyTolFt && upper.MinY <= c.MaxY + xyTolFt)
                            {
                                hasColumnAboveIds.Add(c.Id);
                                break;
                            }
                        }
                    }
                }
            }
        }

        public static Rebar? CreateFromCurvesCompat(
            Document doc,
            RebarStyle style,
            RebarBarType barType,
            Element host,
            XYZ normal,
            IList<Curve> curves)
        {
            if (curves == null || curves.Count == 0) return null;
            XYZ n = normal.GetLength() < 1e-6 ? XYZ.BasisZ : normal.Normalize();
#if REVIT2027
            return Rebar.CreateFromCurves(doc, style, barType, host, n, curves, new BarTerminationsData(doc), true, true);
#else
            return Rebar.CreateFromCurves(doc, style, barType, null, null, host, n, curves, RebarHookOrientation.Right, RebarHookOrientation.Right, true, true);
#endif
        }

        public static void ApplyLayoutAndMetadata(
            Rebar rebar,
            int? fixedCount,
            double? maxSpacingFt,
            double arrayLengthFt,
            bool barsOnNormalSide,
            string partition,
            string comments)
        {
            try
            {
                var acc = rebar.GetShapeDrivenAccessor();
                if (acc != null && arrayLengthFt > 1e-4)
                {
                    if (fixedCount.HasValue && fixedCount.Value > 1)
                        acc.SetLayoutAsFixedNumber(fixedCount.Value, arrayLengthFt, barsOnNormalSide, true, true);
                    else if (maxSpacingFt.HasValue && maxSpacingFt.Value > 1e-4)
                        acc.SetLayoutAsMaximumSpacing(maxSpacingFt.Value, arrayLengthFt, barsOnNormalSide, true, true);
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(partition))
            {
                var pPart = rebar.get_Parameter(BuiltInParameter.NUMBER_PARTITION_PARAM);
                if (pPart != null && !pPart.IsReadOnly) pPart.Set(partition.Trim());
            }
            if (!string.IsNullOrWhiteSpace(comments))
            {
                var pComm = rebar.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (pComm != null && !pComm.IsReadOnly) pComm.Set(comments.Trim());
            }
        }
    }
}
