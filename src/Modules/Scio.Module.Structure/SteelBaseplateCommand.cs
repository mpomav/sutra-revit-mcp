using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Structure
{
    [ScioTool("scio_steel_baseplate", "structure", "Batch-create parametric steel column baseplates, anchor bolts, and leveling grout pads at host column bases (auto-centered & rotated from host, zero external .rfa required via OST_StructConnections DirectShape or loaded family). Idempotent per (host + detalle_id), single transaction, compact output + CSV in .scio\\salidas\\.", ReadOnly = false)]
    public sealed class SteelBaseplateCommand : IRevitCommand
    {
        [ScioParam("details", "Array of baseplate detail specs: [{ detalle_id, plate_mm:[b,l,e], bolts:{ count, diameter_mm, length_mm, grade?, pattern?, gauge_x_mm?, gauge_y_mm? }, grout_mm?, host_ids?, host_filter?:{ category?, level?, type?, param_name?, param_value? }, params?:{ WBS1..WBS5 } }].")]
        public JArray? Details { get; set; }

        [ScioParam("dry_run", "Preview counts and steel weight without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(SteelBaseplateCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            Document doc = context.RequireActiveDocument(request.TargetDocument);
            var detailsArr = request.Arguments["details"] as JArray;
            if (detailsArr == null || detailsArr.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "missing_details", "Provide a non-empty 'details' array.");

            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            // Index existing idempotent DirectShapes by key stored in Comments ("SCIO_BP|<hostKey>|<detailId>")
            var existingByKey = new Dictionary<string, List<ElementId>>(StringComparer.OrdinalIgnoreCase);
            foreach (var ds in new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Cast<DirectShape>())
            {
                string comm = ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? string.Empty;
                if (comm.StartsWith("SCIO_BP|", StringComparison.OrdinalIgnoreCase))
                {
                    if (!existingByKey.TryGetValue(comm, out var list))
                        existingByKey[comm] = list = new List<ElementId>();
                    list.Add(ds.Id);
                }
            }

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create Steel Baseplates ({detailsArr.Count} detail(s))",
                dryRun,
                d =>
                {
                    var byDetail = new JArray();
                    var unresolved = new JArray();
                    var csvRows = new List<string> { "detalle_id,host_id,host_unique_id,status,plate_id,bolts_count,plate_kg,bolts_kg,total_steel_kg,grout_m3" };
                    int totalPlates = 0, totalBolts = 0, updatedCount = 0;
                    double totalSteelKg = 0.0;

                    foreach (var detObj in detailsArr.OfType<JObject>())
                    {
                        var spec = ParseSpec(detObj);
                        var metrics = SteelBaseplateKit.Compute(spec);
                        var hosts = ResolveHosts(d, detObj, unresolved);
                        var extraParams = detObj["params"] as JObject;

                        int detPlates = 0, detBolts = 0;
                        double detKg = 0.0;

                        foreach (var host in hosts)
                        {
                            if (!TryExtractHostBase(host, out double cxFt, out double cyFt, out double zBaseFt, out double rotRad))
                            {
                                unresolved.Add(new JObject { ["detalle_id"] = spec.DetailId, ["host_id"] = IdCompat.ToInt64(host.Id), ["reason"] = "Could not extract column base geometry." });
                                continue;
                            }

                            string idempKey = $"SCIO_BP|{host.UniqueId}|{spec.DetailId}";
                            bool isUpdate = false;
                            if (existingByKey.TryGetValue(idempKey, out var oldIds) && oldIds.Count > 0)
                            {
                                isUpdate = true;
                                foreach (var oid in oldIds)
                                {
                                    try { if (d.GetElement(oid) != null) d.Delete(oid); } catch { }
                                }
                                updatedCount++;
                            }

                            var solids = BuildBaseplateSolids(spec, metrics, cxFt, cyFt, zBaseFt, rotRad);
                            var ds = DirectShape.CreateElement(d, new ElementId(BuiltInCategory.OST_StructConnections));
                            ds.ApplicationId = "Sutra.SteelBaseplate";
                            ds.ApplicationDataId = idempKey;
                            ds.Name = $"{spec.DetailId} ({spec.PlateWidthMm:0}x{spec.PlateLengthMm:0}x{spec.PlateThicknessMm:0} + {metrics.BoltPositions.Count}xØ{spec.BoltDiameterMm:0.#})";
                            ds.SetShape(solids);

                            var pComm = ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                            if (pComm != null && !pComm.IsReadOnly) pComm.Set(idempKey);

                            var pMark = ds.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
                            if (pMark != null && !pMark.IsReadOnly) pMark.Set(spec.DetailId);

                            // Write optional takeoff/WBS parameters if present on category
                            TryWriteStringOrNumber(ds, "detalle_id", spec.DetailId);
                            TryWriteStringOrNumber(ds, "peso_kg", metrics.TotalSteelWeightKg);
                            if (extraParams != null)
                            {
                                foreach (var prop in extraParams.Properties())
                                    TryWriteStringOrNumber(ds, prop.Name, prop.Value);
                            }

                            detPlates++;
                            detBolts += metrics.BoltPositions.Count;
                            detKg += metrics.TotalSteelWeightKg;
                            totalPlates++;
                            totalBolts += metrics.BoltPositions.Count;
                            totalSteelKg += metrics.TotalSteelWeightKg;

                            csvRows.Add(string.Join(",",
                                spec.DetailId,
                                IdCompat.ToInt64(host.Id).ToString(CultureInfo.InvariantCulture),
                                host.UniqueId,
                                isUpdate ? "updated" : "created",
                                IdCompat.ToInt64(ds.Id).ToString(CultureInfo.InvariantCulture),
                                metrics.BoltPositions.Count.ToString(CultureInfo.InvariantCulture),
                                metrics.PlateWeightKg.ToString("0.##", CultureInfo.InvariantCulture),
                                metrics.BoltsWeightKg.ToString("0.##", CultureInfo.InvariantCulture),
                                metrics.TotalSteelWeightKg.ToString("0.##", CultureInfo.InvariantCulture),
                                metrics.GroutVolumeM3.ToString("0.#####", CultureInfo.InvariantCulture)));
                        }

                        byDetail.Add(new JObject
                        {
                            ["detalle_id"] = spec.DetailId,
                            ["plates"] = detPlates,
                            ["bolts"] = detBolts,
                            ["unit_plate_kg"] = metrics.PlateWeightKg,
                            ["unit_bolts_kg"] = metrics.BoltsWeightKg,
                            ["total_steel_kg"] = Math.Round(detKg, 2)
                        });
                    }

                    string csvPath = Path.Combine(ScioPaths.SalidasDir(), $"steel_baseplates_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                    File.WriteAllLines(csvPath, csvRows, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

                    return new JObject
                    {
                        ["plates_total"] = totalPlates,
                        ["bolts_total"] = totalBolts,
                        ["updated_existing"] = updatedCount,
                        ["total_steel_kg"] = Math.Round(totalSteelKg, 2),
                        ["unresolved_count"] = unresolved.Count,
                        ["by_detail"] = byDetail,
                        ["unresolved_hosts"] = new JArray(unresolved.Take(30)),
                        ["csv_path"] = csvPath
                    };
                },
                (d, staged) => staged,
                $"Processed steel baseplates for {detailsArr.Count} detail(s).");
        }

        private static SteelBaseplateKit.BaseplateSpec ParseSpec(JObject obj)
        {
            var plateArr = obj["plate_mm"] as JArray;
            var boltsObj = obj["bolts"] as JObject;
            return new SteelBaseplateKit.BaseplateSpec
            {
                DetailId = (obj.Value<string>("detalle_id") ?? obj.Value<string>("detail_id") ?? "BP-01").Trim(),
                PlateWidthMm = plateArr != null && plateArr.Count >= 1 ? plateArr[0].Value<double>() : (obj.Value<double?>("width_mm") ?? 500.0),
                PlateLengthMm = plateArr != null && plateArr.Count >= 2 ? plateArr[1].Value<double>() : (obj.Value<double?>("length_mm") ?? 500.0),
                PlateThicknessMm = plateArr != null && plateArr.Count >= 3 ? plateArr[2].Value<double>() : (obj.Value<double?>("thickness_mm") ?? 19.0),
                GroutThicknessMm = obj.Value<double?>("grout_mm") ?? obj.Value<double?>("mortero_mm") ?? 25.0,
                BoltCount = boltsObj?.Value<int?>("count") ?? 4,
                BoltDiameterMm = boltsObj?.Value<double?>("diameter_mm") ?? 25.4,
                BoltLengthMm = boltsObj?.Value<double?>("length_mm") ?? 400.0,
                BoltGrade = boltsObj?.Value<string>("grade") ?? string.Empty,
                BoltPattern = boltsObj?.Value<string>("pattern") ?? "perimeter",
                PatternNx = boltsObj?.Value<int?>("nx") ?? 0,
                PatternNy = boltsObj?.Value<int?>("ny") ?? 0,
                GaugeXMm = boltsObj?.Value<double?>("gauge_x_mm") ?? boltsObj?.Value<double?>("gramil_mm") ?? 0.0,
                GaugeYMm = boltsObj?.Value<double?>("gauge_y_mm") ?? boltsObj?.Value<double?>("gramil_mm") ?? 0.0
            };
        }

        private static List<Element> ResolveHosts(Document doc, JObject detObj, JArray unresolved)
        {
            var hosts = new List<Element>();
            if (detObj["host_ids"] is JArray idArr && idArr.Count > 0)
            {
                foreach (var tok in idArr)
                {
                    var el = RevitElementKit.ResolveElement(doc, tok);
                    if (el != null) hosts.Add(el);
                    else unresolved.Add(new JObject { ["host_id"] = tok, ["reason"] = "Element not found." });
                }
                return hosts;
            }

            if (detObj["host_filter"] is JObject flt)
            {
                string catName = (flt.Value<string>("category") ?? "Structural Columns").Trim();
                var cat = RevitElementKit.ResolveDocumentCategory(doc, catName);
                if (cat == null) return hosts;

                string lvlFilter = (flt.Value<string>("level") ?? string.Empty).Trim();
                string typeFilter = (flt.Value<string>("type") ?? string.Empty).Trim();
                string pName = (flt.Value<string>("param_name") ?? string.Empty).Trim();
                string pVal = (flt.Value<string>("param_value") ?? string.Empty).Trim();

                foreach (var el in new FilteredElementCollector(doc).OfCategoryId(cat.Id).WhereElementIsNotElementType())
                {
                    if (!string.IsNullOrEmpty(lvlFilter))
                    {
                        string ln = (el.LevelId != null && el.LevelId != ElementId.InvalidElementId) ? (doc.GetElement(el.LevelId)?.Name ?? string.Empty) : string.Empty;
                        if (!string.Equals(ln, lvlFilter, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    if (!string.IsNullOrEmpty(typeFilter))
                    {
                        var et = doc.GetElement(el.GetTypeId()) as ElementType;
                        if ((et?.Name ?? el.Name ?? string.Empty).IndexOf(typeFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    }
                    if (!string.IsNullOrEmpty(pName))
                    {
                        var p = RevitElementKit.FindParameter(el, pName, includeType: true);
                        if (p == null) continue;
                        if (!string.IsNullOrEmpty(pVal) && RevitElementKit.ReadParameterDisplay(p).IndexOf(pVal, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    }
                    hosts.Add(el);
                }
            }
            return hosts;
        }

        private static bool TryExtractHostBase(Element host, out double cxFt, out double cyFt, out double zBaseFt, out double rotRad)
        {
            cxFt = cyFt = zBaseFt = rotRad = 0.0;
            var bb = host.get_BoundingBox(null);
            if (bb == null) return false;
            zBaseFt = bb.Min.Z;
            if (host.Location is LocationPoint lp)
            {
                cxFt = lp.Point.X;
                cyFt = lp.Point.Y;
                rotRad = lp.Rotation;
            }
            else
            {
                cxFt = 0.5 * (bb.Min.X + bb.Max.X);
                cyFt = 0.5 * (bb.Min.Y + bb.Max.Y);
            }
            return true;
        }

        private static List<GeometryObject> BuildBaseplateSolids(
            SteelBaseplateKit.BaseplateSpec spec,
            SteelBaseplateKit.BaseplateMetrics metrics,
            double cxFt, double cyFt, double zBaseFt, double rotRad)
        {
            var solids = new List<GeometryObject>();
            double cos = Math.Cos(rotRad), sin = Math.Sin(rotRad);
            XYZ ToWorld(double lxFt, double lyFt, double zFt) => new XYZ(cxFt + lxFt * cos - lyFt * sin, cyFt + lxFt * sin + lyFt * cos, zFt);

            double hbFt = UnitKit.MmToFeet(0.5 * spec.PlateWidthMm);
            double hlFt = UnitKit.MmToFeet(0.5 * spec.PlateLengthMm);
            double tFt = UnitKit.MmToFeet(spec.PlateThicknessMm);

            // Baseplate extruded downward from column base
            double zPlateBot = zBaseFt - tFt;
            solids.Add(CreateRectExtrusion(ToWorld, hbFt, hlFt, zPlateBot, tFt));

            // Optional leveling grout pad below baseplate
            if (spec.GroutThicknessMm > 1.0)
            {
                double gFt = UnitKit.MmToFeet(spec.GroutThicknessMm);
                solids.Add(CreateRectExtrusion(ToWorld, hbFt, hlFt, zPlateBot - gFt, gFt));
            }

            // Anchor bolts (octagonal/cylindrical prism extruded through plate into foundation)
            double rFt = UnitKit.MmToFeet(0.5 * spec.BoltDiameterMm);
            double boltLenFt = UnitKit.MmToFeet(spec.BoltLengthMm);
            double zBoltTop = zBaseFt + UnitKit.MmToFeet(50.0); // nut/projection above plate
            double zBoltBot = zBoltTop - boltLenFt;

            foreach (var bp in metrics.BoltPositions)
            {
                double bxFt = UnitKit.MmToFeet(bp.LocalX);
                double byFt = UnitKit.MmToFeet(bp.LocalY);
                solids.Add(CreateBoltPrism(ToWorld, bxFt, byFt, rFt, zBoltBot, boltLenFt));
            }

            return solids;
        }

        private static Solid CreateRectExtrusion(Func<double, double, double, XYZ> toWorld, double hb, double hl, double zBot, double height)
        {
            var p0 = toWorld(-hb, -hl, zBot);
            var p1 = toWorld(hb, -hl, zBot);
            var p2 = toWorld(hb, hl, zBot);
            var p3 = toWorld(-hb, hl, zBot);
            var loop = new CurveLoop();
            loop.Append(Line.CreateBound(p0, p1));
            loop.Append(Line.CreateBound(p1, p2));
            loop.Append(Line.CreateBound(p2, p3));
            loop.Append(Line.CreateBound(p3, p0));
            return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, XYZ.BasisZ, height);
        }

        private static Solid CreateBoltPrism(Func<double, double, double, XYZ> toWorld, double bx, double by, double r, double zBot, double height)
        {
            const int sides = 8;
            var pts = new XYZ[sides];
            for (int i = 0; i < sides; i++)
            {
                double ang = 2.0 * Math.PI * i / sides;
                pts[i] = toWorld(bx + r * Math.Cos(ang), by + r * Math.Sin(ang), zBot);
            }
            var loop = new CurveLoop();
            for (int i = 0; i < sides; i++)
                loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % sides]));
            return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, XYZ.BasisZ, height);
        }

        private static void TryWriteStringOrNumber(Element el, string paramName, JToken value)
        {
            try
            {
                var p = RevitElementKit.FindParameter(el, paramName, includeType: false);
                if (p != null && !p.IsReadOnly)
                    RevitElementKit.TrySetParameter(p, value, out _);
            }
            catch { }
        }
    }
}
