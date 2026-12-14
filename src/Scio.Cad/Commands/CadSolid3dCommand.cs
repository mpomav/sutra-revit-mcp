using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// Native AutoCAD / Civil 3D 3D solid modeling command (scio_cad_solid3d):
    ///   - inspect_solids (read-only): volume, centroid, bbox, layer for Solid3d entities
    ///   - create_primitives: batch creation of box, cylinder, cone, sphere, wedge, torus, pyramid
    ///   - extrude: extrude closed curves by handles OR inline 2D polygons into Solid3d (with height & taper)
    ///   - revolve: revolve a closed curve handle or inline polygon around a 3D axis
    ///   - boolean: union, subtract, or intersect Solid3d handles
    /// Follows Sutra's dry_run=true default -> confirmation_token -> commit -> post-commit Handle re-read.
    /// </summary>
    internal static class CadSolid3dCommand
    {
        public static JObject Execute(JObject args)
        {
            args = args ?? new JObject();
            string op = ((string)args["operation"] ?? "inspect_solids").Trim().ToLowerInvariant();

            if (op == "inspect_solids")
            {
                Document readDoc = CadDraftingKit.RequireActiveDocument(args, true, out string readTitle);
                return InspectSolids(readDoc, readTitle, args);
            }

            bool dryRun = (bool?)args["dry_run"] ?? true;
            Document doc = CadDraftingKit.RequireActiveDocument(args, dryRun, out string activeTitle);
            string fingerprint = CadConfirmationStore.ComputeFingerprint("cad_solid3d", doc.Name, args);

            if (dryRun)
            {
                string token = CadConfirmationStore.Issue(fingerprint);
                JObject preview = Preview(doc, op, args);
                preview["dry_run"] = true;
                preview["verification_state"] = "rehearsed";
                preview["active_document"] = activeTitle;
                preview["confirmation_token"] = token;
                return preview;
            }

            string tokenError = CadConfirmationStore.Consume((string)args["confirmation_token"], fingerprint);
            if (tokenError != null)
                throw new InvalidOperationException(tokenError);

            JObject committed = CommitAndVerify(doc, op, args);
            committed["dry_run"] = false;
            committed["active_document"] = activeTitle;
            return committed;
        }

        private static JObject InspectSolids(Document doc, string activeTitle, JObject args)
        {
            Database db = doc.Database;
            string layerFilter = ((string)args["layer_filter"] ?? "").Trim();
            int limit = Math.Max(1, Math.Min(500, (int?)args["limit"] ?? 100));
            var handleFilter = ReadHandleSet(args["handles"] as JArray);

            var solids = new JArray();
            double totalVolume = 0.0;

            using (doc.LockDocument())
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                foreach (ObjectId entId in ms)
                {
                    if (solids.Count >= limit) break;
                    if (!(tr.GetObject(entId, OpenMode.ForRead) is Solid3d s) || s.IsErased) continue;
                    string h = s.Handle.ToString();
                    if (handleFilter.Count > 0 && !handleFilter.Contains(h)) continue;
                    if (!string.IsNullOrEmpty(layerFilter) && !CadDraftingKit.WildcardMatch(s.Layer, layerFilter)) continue;

                    var entry = new JObject
                    {
                        ["handle"] = h,
                        ["layer"] = s.Layer
                    };

                    try
                    {
                        Solid3dMassProperties mp = s.MassProperties;
                        double vol = Math.Round(mp.Volume, 6);
                        totalVolume += mp.Volume;
                        entry["volume"] = vol;
                        entry["centroid"] = new JArray(
                            Math.Round(mp.Centroid.X, 3),
                            Math.Round(mp.Centroid.Y, 3),
                            Math.Round(mp.Centroid.Z, 3));
                    }
                    catch { }

                    try
                    {
                        Extents3d ext = s.GeometricExtents;
                        entry["bbox"] = new JArray(
                            Math.Round(ext.MinPoint.X, 3),
                            Math.Round(ext.MinPoint.Y, 3),
                            Math.Round(ext.MinPoint.Z, 3),
                            Math.Round(ext.MaxPoint.X, 3),
                            Math.Round(ext.MaxPoint.Y, 3),
                            Math.Round(ext.MaxPoint.Z, 3));
                    }
                    catch { }

                    solids.Add(entry);
                }

                tr.Commit();
            }

            return new JObject
            {
                ["operation"] = "inspect_solids",
                ["active_document"] = activeTitle,
                ["count"] = solids.Count,
                ["total_volume"] = Math.Round(totalVolume, 6),
                ["solids"] = solids
            };
        }

        private static JObject Preview(Document doc, string op, JObject args)
        {
            switch (op)
            {
                case "create_primitives":
                {
                    var items = args["items"] as JArray;
                    if (items == null || items.Count == 0)
                        throw new ArgumentException("create_primitives requires a non-empty 'items' array.");

                    var byKind = new JObject();
                    for (int i = 0; i < items.Count; i++)
                    {
                        if (!(items[i] is JObject item))
                            throw new ArgumentException($"create_primitives items[{i}] must be an object.");
                        string kind = ((string)item["kind"] ?? "").Trim().ToLowerInvariant();
                        ValidatePrimitiveSpec(item, kind, i);
                        byKind[kind] = ((int?)byKind[kind] ?? 0) + 1;
                    }

                    return new JObject
                    {
                        ["operation"] = op,
                        ["would_create_solids"] = items.Count,
                        ["by_kind"] = byKind
                    };
                }

                case "extrude":
                {
                    var handles = args["handles"] as JArray;
                    var polygons = ResolveExtrudePolygons(args);
                    int hCount = handles?.Count ?? 0;
                    int pCount = polygons?.Count ?? 0;
                    if (hCount + pCount == 0)
                        throw new ArgumentException("extrude requires 'handles' (existing closed curves) and/or 'polygons' / 'polygon' (inline 2D point arrays).");

                    double defaultHeight = (double?)args["height"] ?? 0.0;
                    if (hCount > 0 && Math.Abs(defaultHeight) < 1e-9)
                        throw new ArgumentException("extrude by 'handles' requires a non-zero 'height'.");

                    if (polygons != null)
                    {
                        for (int i = 0; i < polygons.Count; i++)
                        {
                            ParsePolygonSpec(polygons[i], defaultHeight, i, out _, out double h, out _, out _, out _);
                            if (Math.Abs(h) < 1e-9)
                                throw new ArgumentException($"extrude polygons[{i}] requires a non-zero height (item or top-level).");
                        }
                    }

                    return new JObject
                    {
                        ["operation"] = op,
                        ["from_handles"] = hCount,
                        ["from_polygons"] = pCount,
                        ["default_height"] = defaultHeight,
                        ["taper_angle_deg"] = (double?)args["taper_angle_deg"] ?? 0.0,
                        ["delete_source"] = (bool?)args["delete_source"] ?? false
                    };
                }

                case "revolve":
                {
                    string handle = ((string)args["handle"] ?? "").Trim();
                    var polygons = ResolveExtrudePolygons(args);
                    int pCount = polygons?.Count ?? 0;
                    if (string.IsNullOrEmpty(handle) && pCount == 0)
                        throw new ArgumentException("revolve requires 'handle' (closed curve) or 'polygon' / 'polygons' (at least 3 points).");
                    CadDraftingKit.ReadPoint3d(args["axis_point"], "axis_point");
                    CadDraftingKit.ReadPoint3d(args["axis_dir"], "axis_dir");
                    double angle = (double?)args["angle_deg"] ?? 360.0;
                    if (Math.Abs(angle) < 1e-6 || Math.Abs(angle) > 360.0)
                        throw new ArgumentException("revolve 'angle_deg' must be non-zero and within [-360, 360].");

                    return new JObject
                    {
                        ["operation"] = op,
                        ["source"] = !string.IsNullOrEmpty(handle) ? "handle:" + handle : $"inline_polygons:{pCount}",
                        ["angle_deg"] = angle
                    };
                }

                case "boolean":
                {
                    var opsList = ResolveBooleanSteps(args);
                    int totalTools = 0;
                    foreach (var step in opsList)
                    {
                        string boolOp = ((string)step["boolean_op"] ?? "").Trim().ToLowerInvariant();
                        if (boolOp != "union" && boolOp != "subtract" && boolOp != "intersect")
                            throw new ArgumentException("boolean requires 'boolean_op' in ['union', 'subtract', 'intersect'].");
                        if (string.IsNullOrWhiteSpace((string)step["target_handle"]))
                            throw new ArgumentException("boolean requires 'target_handle'.");
                        var tools = step["tool_handles"] as JArray;
                        if (tools == null || tools.Count == 0)
                            throw new ArgumentException("boolean requires a non-empty 'tool_handles' array.");
                        totalTools += tools.Count;
                    }

                    return new JObject
                    {
                        ["operation"] = op,
                        ["step_count"] = opsList.Count,
                        ["total_tool_count"] = totalTools
                    };
                }

                case "section":
                {
                    ResolveSectionPlane(args, out Point3d planePt, out Vector3d planeNormal);
                    return new JObject
                    {
                        ["operation"] = op,
                        ["plane_point"] = new JArray(planePt.X, planePt.Y, planePt.Z),
                        ["plane_normal"] = new JArray(Math.Round(planeNormal.X, 4), Math.Round(planeNormal.Y, 4), Math.Round(planeNormal.Z, 4)),
                        ["project_to_2d"] = (bool?)args["project_to_2d"] ?? (args["target_origin"] != null),
                        ["explode_to_curves"] = (bool?)args["explode_to_curves"] ?? true
                    };
                }

                default:
                    throw new ArgumentException("Unsupported cad_solid3d operation '" + op + "'. Supported: inspect_solids, create_primitives, extrude, revolve, boolean, section.");
            }
        }

        private static JObject CommitAndVerify(Document doc, string op, JObject args)
        {
            switch (op)
            {
                case "create_primitives": return CommitPrimitives(doc, args);
                case "extrude": return CommitExtrude(doc, args);
                case "revolve": return CommitRevolve(doc, args);
                case "boolean": return CommitBoolean(doc, args);
                case "section": return CommitSection(doc, args);
                default:
                    throw new ArgumentException("Unsupported cad_solid3d operation '" + op + "'.");
            }
        }

        private static JObject CommitPrimitives(Document doc, JObject args)
        {
            Database db = doc.Database;
            var items = args["items"] as JArray ?? new JArray();
            string defaultLayer = ((string)args["default_layer"] ?? (string)args["layer"] ?? "").Trim();
            var createdHandles = new List<string>();
            var byKind = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    EnsureOptionalLayerDef(db, tr, defaultLayer, args["layer_def"] as JObject);
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    for (int i = 0; i < items.Count; i++)
                    {
                        var item = (JObject)items[i];
                        string kind = ((string)item["kind"] ?? "").Trim().ToLowerInvariant();
                        string layer = ((string)item["layer"] ?? "").Trim();
                        if (string.IsNullOrEmpty(layer)) layer = defaultLayer;
                        short? colorAci = (short?)(int?)item["color_aci"];

                        try
                        {
                            Solid3d solid = BuildPrimitiveSolid(item, kind);
                            createdHandles.Add(CadDraftingKit.Append(ms, tr, db, solid, layer, colorAci));
                            byKind.TryGetValue(kind, out int c);
                            byKind[kind] = c + 1;
                        }
                        catch (Exception ex)
                        {
                            throw new InvalidOperationException($"create_primitives items[{i}] (kind='{kind}'): {ex.Message}", ex);
                        }
                    }

                    tr.Commit();
                }

                JArray verified = CadDraftingKit.VerifyHandles(db, createdHandles);
                bool returnHandles = (bool?)args["return_handles"] ?? (createdHandles.Count <= 30);
                var byKindObj = new JObject();
                foreach (var kv in byKind) byKindObj[kv.Key] = kv.Value;

                var res = new JObject
                {
                    ["operation"] = "create_primitives",
                    ["created_count"] = createdHandles.Count,
                    ["verified_count"] = verified.Count,
                    ["by_kind"] = byKindObj,
                    ["verification_state"] = verified.Count == createdHandles.Count ? "verified" : "partial"
                };
                if (returnHandles) res["handles"] = verified;
                else res["handles_omitted"] = true;
                return res;
            }
        }

        private static JObject CommitExtrude(Document doc, JObject args)
        {
            Database db = doc.Database;
            var handlesArr = args["handles"] as JArray;
            var polygonsArr = ResolveExtrudePolygons(args);
            double defaultHeight = (double?)args["height"] ?? 0.0;
            double defaultTaperDeg = (double?)args["taper_angle_deg"] ?? 0.0;
            double defaultBaseZ = (double?)args["base_z"] ?? 0.0;
            string defaultLayer = ((string)args["layer"] ?? (string)args["default_layer"] ?? "").Trim();
            bool deleteSource = (bool?)args["delete_source"] ?? false;

            var createdHandles = new List<string>();
            int deletedSources = 0;

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    EnsureOptionalLayerDef(db, tr, defaultLayer, args["layer_def"] as JObject);
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    // 1. Extrude from existing curve handles
                    if (handlesArr != null)
                    {
                        for (int i = 0; i < handlesArr.Count; i++)
                        {
                            string hStr = (handlesArr[i]?.ToString() ?? "").Trim();
                            if (!CadDraftingKit.TryResolveHandle(db, hStr, out ObjectId oid) || oid.IsErased)
                                throw new ArgumentException($"extrude handles[{i}] ('{hStr}') not found or erased.");

                            Entity srcEnt = tr.GetObject(oid, OpenMode.ForRead) as Entity;
                            if (srcEnt == null)
                                throw new ArgumentException($"extrude handles[{i}] ('{hStr}') is not a drawable entity.");

                            string targetLayer = !string.IsNullOrEmpty(defaultLayer) ? defaultLayer : srcEnt.Layer;
                            double taperRad = defaultTaperDeg * Math.PI / 180.0;

                            if (srcEnt is Region existingReg)
                            {
                                var solid = new Solid3d();
                                solid.SetDatabaseDefaults();
                                solid.Extrude(existingReg, defaultHeight, taperRad);
                                if (Math.Abs(defaultBaseZ) > 1e-9)
                                    solid.TransformBy(Matrix3d.Displacement(new Vector3d(0, 0, defaultBaseZ)));
                                createdHandles.Add(CadDraftingKit.Append(ms, tr, db, solid, targetLayer));
                            }
                            else if (srcEnt is Curve curve)
                            {
                                var curves = new DBObjectCollection { curve };
                                using (DBObjectCollection regions = Region.CreateFromCurves(curves))
                                {
                                    if (regions == null || regions.Count == 0)
                                        throw new InvalidOperationException($"extrude handles[{i}] ('{hStr}'): curve must be closed and planar to create a Region.");
                                    foreach (DBObject obj in regions)
                                    {
                                        if (obj is Region reg)
                                        {
                                            var solid = new Solid3d();
                                            solid.SetDatabaseDefaults();
                                            solid.Extrude(reg, defaultHeight, taperRad);
                                            if (Math.Abs(defaultBaseZ) > 1e-9)
                                                solid.TransformBy(Matrix3d.Displacement(new Vector3d(0, 0, defaultBaseZ)));
                                            createdHandles.Add(CadDraftingKit.Append(ms, tr, db, solid, targetLayer));
                                            reg.Dispose();
                                        }
                                    }
                                }
                            }
                            else
                            {
                                throw new ArgumentException($"extrude handles[{i}] ('{hStr}') must be a closed Curve or Region (got {srcEnt.GetType().Name}).");
                            }

                            if (deleteSource)
                            {
                                srcEnt.UpgradeOpen();
                                srcEnt.Erase(true);
                                deletedSources++;
                            }
                        }
                    }

                    // 2. Extrude from inline 2D polygons
                    if (polygonsArr != null)
                    {
                        for (int i = 0; i < polygonsArr.Count; i++)
                        {
                            ParsePolygonSpec(
                                polygonsArr[i],
                                defaultHeight,
                                i,
                                out List<Point2d> pts,
                                out double height,
                                out double baseZ,
                                out double? itemTaperDeg,
                                out string itemLayer);

                            double effBaseZ = baseZ != 0.0 ? baseZ : defaultBaseZ;
                            double effTaperRad = (itemTaperDeg ?? defaultTaperDeg) * Math.PI / 180.0;
                            string effLayer = !string.IsNullOrEmpty(itemLayer) ? itemLayer : defaultLayer;

                            using (var pl = BuildClosedPolyline(pts, effBaseZ))
                            {
                                var curves = new DBObjectCollection { pl };
                                using (DBObjectCollection regions = Region.CreateFromCurves(curves))
                                {
                                    if (regions == null || regions.Count == 0)
                                        throw new InvalidOperationException($"extrude polygons[{i}]: polygon could not form a valid planar Region (check for self-intersections).");

                                    foreach (DBObject obj in regions)
                                    {
                                        if (obj is Region reg)
                                        {
                                            var solid = new Solid3d();
                                            solid.SetDatabaseDefaults();
                                            solid.Extrude(reg, height, effTaperRad);
                                            createdHandles.Add(CadDraftingKit.Append(ms, tr, db, solid, effLayer));
                                            reg.Dispose();
                                        }
                                    }
                                }
                            }
                        }
                    }

                    tr.Commit();
                }

                JArray verified = CadDraftingKit.VerifyHandles(db, createdHandles);
                bool returnHandles = (bool?)args["return_handles"] ?? (createdHandles.Count <= 30);

                var res = new JObject
                {
                    ["operation"] = "extrude",
                    ["created_count"] = createdHandles.Count,
                    ["verified_count"] = verified.Count,
                    ["deleted_sources"] = deletedSources,
                    ["verification_state"] = verified.Count == createdHandles.Count ? "verified" : "partial"
                };
                if (returnHandles) res["handles"] = verified;
                else res["handles_omitted"] = true;
                return res;
            }
        }

        private static JObject CommitRevolve(Document doc, JObject args)
        {
            Database db = doc.Database;
            string handle = ((string)args["handle"] ?? "").Trim();
            var polygons = ResolveExtrudePolygons(args);
            Point3d axisPt = CadDraftingKit.ReadPoint3d(args["axis_point"], "axis_point");
            Point3d axisDirPt = CadDraftingKit.ReadPoint3d(args["axis_dir"], "axis_dir");
            Vector3d axisDir = new Vector3d(axisDirPt.X, axisDirPt.Y, axisDirPt.Z);
            if (axisDir.Length < 1e-9)
                throw new ArgumentException("revolve 'axis_dir' must be a non-zero vector.");

            double angleRad = ((double?)args["angle_deg"] ?? 360.0) * Math.PI / 180.0;
            string layer = ((string)args["layer"] ?? "").Trim();
            bool deleteSource = (bool?)args["delete_source"] ?? false;
            var createdHandles = new List<string>();

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    EnsureOptionalLayerDef(db, tr, layer, args["layer_def"] as JObject);
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    if (!string.IsNullOrEmpty(handle))
                    {
                        if (!CadDraftingKit.TryResolveHandle(db, handle, out ObjectId oid) || oid.IsErased)
                            throw new ArgumentException($"revolve handle '{handle}' not found or erased.");
                        Entity srcEnt = tr.GetObject(oid, OpenMode.ForRead) as Entity;
                        string effLayer = !string.IsNullOrEmpty(layer) ? layer : (srcEnt?.Layer ?? "0");

                        if (srcEnt is Region existingReg)
                        {
                            var solid = new Solid3d();
                            solid.SetDatabaseDefaults();
                            solid.Revolve(existingReg, axisPt, axisDir, angleRad);
                            createdHandles.Add(CadDraftingKit.Append(ms, tr, db, solid, effLayer));
                        }
                        else if (srcEnt is Curve curve)
                        {
                            using (DBObjectCollection regions = Region.CreateFromCurves(new DBObjectCollection { curve }))
                            {
                                if (regions == null || regions.Count == 0)
                                    throw new InvalidOperationException($"revolve handle '{handle}': curve could not form a closed planar Region.");
                                foreach (DBObject obj in regions)
                                {
                                    if (obj is Region reg)
                                    {
                                        var solid = new Solid3d();
                                        solid.SetDatabaseDefaults();
                                        solid.Revolve(reg, axisPt, axisDir, angleRad);
                                        createdHandles.Add(CadDraftingKit.Append(ms, tr, db, solid, effLayer));
                                        reg.Dispose();
                                    }
                                }
                            }
                        }
                        else
                        {
                            throw new ArgumentException($"revolve handle '{handle}' must be a closed Curve or Region.");
                        }

                        if (deleteSource)
                        {
                            srcEnt.UpgradeOpen();
                            srcEnt.Erase(true);
                        }
                    }
                    else if (polygons != null)
                    {
                        for (int pi = 0; pi < polygons.Count; pi++)
                        {
                            ParsePolygonSpec(polygons[pi], 1.0, pi, out List<Point2d> pts, out _, out double baseZ, out _, out string itemLayer);
                            string effLayer = !string.IsNullOrEmpty(itemLayer) ? itemLayer : layer;
                            using (var pl = BuildClosedPolyline(pts, baseZ))
                            using (DBObjectCollection regions = Region.CreateFromCurves(new DBObjectCollection { pl }))
                            {
                                if (regions == null || regions.Count == 0)
                                    throw new InvalidOperationException($"revolve polygon[{pi}] could not form a valid planar Region.");
                                foreach (DBObject obj in regions)
                                {
                                    if (obj is Region reg)
                                    {
                                        var solid = new Solid3d();
                                        solid.SetDatabaseDefaults();
                                        solid.Revolve(reg, axisPt, axisDir, angleRad);
                                        createdHandles.Add(CadDraftingKit.Append(ms, tr, db, solid, effLayer));
                                        reg.Dispose();
                                    }
                                }
                            }
                        }
                    }

                    tr.Commit();
                }

                JArray verified = CadDraftingKit.VerifyHandles(db, createdHandles);
                return new JObject
                {
                    ["operation"] = "revolve",
                    ["created_count"] = createdHandles.Count,
                    ["verified_count"] = verified.Count,
                    ["handles"] = verified,
                    ["verification_state"] = verified.Count == createdHandles.Count ? "verified" : "partial"
                };
            }
        }

        private static JObject CommitBoolean(Document doc, JObject args)
        {
            Database db = doc.Database;
            var steps = ResolveBooleanSteps(args);
            bool keepNonIntersecting = (bool?)args["keep_non_intersecting"] ?? true;

            int totalApplied = 0;
            var warnings = new JArray();
            var stepResults = new JArray();

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    foreach (JObject step in steps)
                    {
                        string boolOp = ((string)step["boolean_op"] ?? "").Trim().ToLowerInvariant();
                        string targetHandle = ((string)step["target_handle"] ?? "").Trim();
                        var toolHandles = step["tool_handles"] as JArray ?? new JArray();

                        BooleanOperationType opType;
                        switch (boolOp)
                        {
                            case "union": opType = BooleanOperationType.BoolUnite; break;
                            case "subtract": opType = BooleanOperationType.BoolSubtract; break;
                            case "intersect": opType = BooleanOperationType.BoolIntersect; break;
                            default: throw new ArgumentException("Unsupported boolean_op '" + boolOp + "'.");
                        }

                        if (!CadDraftingKit.TryResolveHandle(db, targetHandle, out ObjectId targetId) || targetId.IsErased)
                            throw new ArgumentException($"boolean target_handle '{targetHandle}' not found or erased.");
                        if (!(tr.GetObject(targetId, OpenMode.ForWrite) is Solid3d targetSolid))
                            throw new ArgumentException($"boolean target_handle '{targetHandle}' is not a Solid3d.");

                        int stepApplied = 0;
                        for (int i = 0; i < toolHandles.Count; i++)
                        {
                            string th = (toolHandles[i]?.ToString() ?? "").Trim();
                            if (!CadDraftingKit.TryResolveHandle(db, th, out ObjectId toolId) || toolId.IsErased)
                                throw new ArgumentException($"boolean tool_handles[{i}] ('{th}') not found or erased.");
                            if (toolId == targetId) continue;
                            if (!(tr.GetObject(toolId, OpenMode.ForWrite) is Solid3d toolSolid))
                                throw new ArgumentException($"boolean tool_handles[{i}] ('{th}') is not a Solid3d.");

                            // Pre-check bbox overlap for subtract when keep_non_intersecting=true
                            if (opType == BooleanOperationType.BoolSubtract && keepNonIntersecting &&
                                !SolidsExtentsOverlap(targetSolid, toolSolid))
                            {
                                warnings.Add($"tool '{th}' does not intersect target '{targetHandle}' (disjoint bboxes); kept intact.");
                                continue;
                            }

                            double? volBefore = TryGetSolidVolume(targetSolid);
                            targetSolid.BooleanOperation(opType, toolSolid);
                            double? volAfter = TryGetSolidVolume(targetSolid);

                            if (opType == BooleanOperationType.BoolSubtract &&
                                volBefore.HasValue && volAfter.HasValue &&
                                Math.Abs(volAfter.Value - volBefore.Value) < 1e-6)
                            {
                                warnings.Add($"tool '{th}' had zero volume effect on target '{targetHandle}'.");
                            }

                            toolSolid.Erase(true);
                            stepApplied++;
                            totalApplied++;
                        }

                        double? stepVol = TryGetSolidVolume(targetSolid);
                        var srObj = new JObject
                        {
                            ["boolean_op"] = boolOp,
                            ["target_handle"] = targetHandle,
                            ["applied_tools"] = stepApplied
                        };
                        if (stepVol.HasValue)
                            srObj["resulting_volume"] = Math.Round(stepVol.Value, 6);
                        stepResults.Add(srObj);
                    }

                    tr.Commit();
                }

                // Post-commit re-read verification (confirm every target still exists without overwriting per-step volumes)
                int verifiedTargets = 0;
                double? lastVol = null;
                using (Transaction vtr = db.TransactionManager.StartTransaction())
                {
                    foreach (JObject sr in stepResults)
                    {
                        string th = (string)sr["target_handle"];
                        if (CadDraftingKit.TryResolveHandle(db, th, out ObjectId tid) && !tid.IsErased &&
                            vtr.GetObject(tid, OpenMode.ForRead) is Solid3d s)
                        {
                            verifiedTargets++;
                            double? v = TryGetSolidVolume(s);
                            if (v.HasValue)
                            {
                                double rounded = Math.Round(v.Value, 6);
                                if (sr["resulting_volume"] == null) sr["resulting_volume"] = rounded;
                                lastVol = rounded;
                            }
                        }
                    }
                    vtr.Commit();
                }

                var res = new JObject
                {
                    ["operation"] = "boolean",
                    ["applied_tools"] = totalApplied,
                    ["steps"] = stepResults,
                    ["verification_state"] = verifiedTargets == stepResults.Count ? "verified" : "partial"
                };
                if (steps.Count == 1)
                {
                    res["boolean_op"] = (string)steps[0]["boolean_op"];
                    res["target_handle"] = (string)steps[0]["target_handle"];
                    if (lastVol.HasValue) res["resulting_volume"] = lastVol.Value;
                }
                if (warnings.Count > 0) res["warnings"] = warnings;
                return res;
            }
        }

        private static JObject CommitSection(Document doc, JObject args)
        {
            Database db = doc.Database;
            ResolveSectionPlane(args, out Point3d planePt, out Vector3d planeNormal);
            string layerFilter = ((string)args["layer_filter"] ?? "").Trim();
            string outLayer = ((string)args["output_layer"] ?? (string)args["layer"] ?? "SUTRA-SECTION").Trim();
            bool projectTo2d = (bool?)args["project_to_2d"] ?? (args["target_origin"] != null);
            bool centerAtTarget = (bool?)args["center_at_target"] ?? true;
            bool explodeToCurves = (bool?)args["explode_to_curves"] ?? true;
            Point3d targetOrigin = CadDraftingKit.ReadPoint3dOrDefault(args["target_origin"], Point3d.Origin);
            var handleFilter = ReadHandleSet(args["handles"] as JArray);

            BuildPlaneBasis(planeNormal, out Vector3d uAxis, out Vector3d vAxis, out Vector3d zAxis);

            int solidsTested = 0;
            int solidsIntersected = 0;
            var createdHandles = new List<string>();

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    EnsureOptionalLayerDef(db, tr, outLayer, args["layer_def"] as JObject);
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    var targetSolids = new List<ObjectId>();
                    foreach (ObjectId entId in ms)
                    {
                        if (!(tr.GetObject(entId, OpenMode.ForRead) is Solid3d s) || s.IsErased) continue;
                        if (handleFilter.Count > 0 && !handleFilter.Contains(s.Handle.ToString())) continue;
                        if (!string.IsNullOrEmpty(layerFilter) && !CadDraftingKit.WildcardMatch(s.Layer, layerFilter)) continue;
                        targetSolids.Add(entId);
                    }

                    var cutRegions = new List<Region>();
                    try
                    {
                        using (var cutPlane = new Plane(planePt, planeNormal))
                        {
                            foreach (ObjectId sId in targetSolids)
                            {
                                solidsTested++;
                                var solid = (Solid3d)tr.GetObject(sId, OpenMode.ForRead);
                                Region secReg = null;
                                try { secReg = solid.GetSection(cutPlane); } catch { }
                                if (secReg == null) continue;

                                bool hasArea = false;
                                try { hasArea = secReg.Area > 1e-6; } catch { }
                                if (!hasArea) { secReg.Dispose(); continue; }

                                solidsIntersected++;
                                cutRegions.Add(secReg);
                            }
                        }

                        // Compute projection transform (optionally centering horizontally at targetOrigin.X and aligning bottom at targetOrigin.Y)
                        Matrix3d projMatrix = Matrix3d.Identity;
                        if (projectTo2d && cutRegions.Count > 0)
                        {
                            Point3d sourceAnchor = planePt;
                            if (centerAtTarget)
                            {
                                Matrix3d rawToXy = Matrix3d.AlignCoordinateSystem(
                                    planePt, uAxis, vAxis, zAxis,
                                    Point3d.Origin, Vector3d.XAxis, Vector3d.YAxis, Vector3d.ZAxis);
                                double minU = double.PositiveInfinity, maxU = double.NegativeInfinity, minV = double.PositiveInfinity;
                                bool anyBounds = false;
                                foreach (Region r in cutRegions)
                                {
                                    try
                                    {
                                        Extents3d ext = r.GeometricExtents;
                                        Point3d[] corners =
                                        {
                                            ext.MinPoint,
                                            new Point3d(ext.MaxPoint.X, ext.MinPoint.Y, ext.MinPoint.Z),
                                            new Point3d(ext.MinPoint.X, ext.MaxPoint.Y, ext.MinPoint.Z),
                                            new Point3d(ext.MaxPoint.X, ext.MaxPoint.Y, ext.MinPoint.Z),
                                            new Point3d(ext.MinPoint.X, ext.MinPoint.Y, ext.MaxPoint.Z),
                                            new Point3d(ext.MaxPoint.X, ext.MinPoint.Y, ext.MaxPoint.Z),
                                            new Point3d(ext.MinPoint.X, ext.MaxPoint.Y, ext.MaxPoint.Z),
                                            ext.MaxPoint
                                        };
                                        foreach (Point3d c in corners)
                                        {
                                            Point3d lc = c.TransformBy(rawToXy);
                                            if (lc.X < minU) minU = lc.X;
                                            if (lc.X > maxU) maxU = lc.X;
                                            if (lc.Y < minV) minV = lc.Y;
                                            anyBounds = true;
                                        }
                                    }
                                    catch { }
                                }
                                if (anyBounds)
                                {
                                    double midU = 0.5 * (minU + maxU);
                                    sourceAnchor = planePt + uAxis * midU + vAxis * minV;
                                }
                            }

                            projMatrix = Matrix3d.AlignCoordinateSystem(
                                sourceAnchor, uAxis, vAxis, zAxis,
                                targetOrigin, Vector3d.XAxis, Vector3d.YAxis, Vector3d.ZAxis);
                        }

                        foreach (Region secReg in cutRegions)
                        {
                            if (projectTo2d) secReg.TransformBy(projMatrix);

                            if (explodeToCurves)
                            {
                                var exploded = new DBObjectCollection();
                                try
                                {
                                    secReg.Explode(exploded);
                                    foreach (DBObject obj in exploded)
                                    {
                                        if (obj is Entity ent)
                                        {
                                            ent.SetDatabaseDefaults();
                                            createdHandles.Add(CadDraftingKit.Append(ms, tr, db, ent, outLayer));
                                        }
                                        else
                                        {
                                            obj.Dispose();
                                        }
                                    }
                                }
                                finally
                                {
                                    secReg.Dispose();
                                }
                            }
                            else
                            {
                                secReg.SetDatabaseDefaults();
                                createdHandles.Add(CadDraftingKit.Append(ms, tr, db, secReg, outLayer));
                            }
                        }
                        cutRegions.Clear();
                    }
                    finally
                    {
                        foreach (Region r in cutRegions)
                        {
                            try { r.Dispose(); } catch { }
                        }
                    }

                    tr.Commit();
                }

                JArray verified = CadDraftingKit.VerifyHandles(db, createdHandles);
                bool returnHandles = (bool?)args["return_handles"] ?? (createdHandles.Count <= 30);

                var res = new JObject
                {
                    ["operation"] = "section",
                    ["output_layer"] = outLayer,
                    ["solids_tested"] = solidsTested,
                    ["solids_intersected"] = solidsIntersected,
                    ["created_count"] = createdHandles.Count,
                    ["verified_count"] = verified.Count,
                    ["projected_to_2d"] = projectTo2d,
                    ["u_axis"] = new JArray(Math.Round(uAxis.X, 4), Math.Round(uAxis.Y, 4), Math.Round(uAxis.Z, 4)),
                    ["view_direction"] = new JArray(Math.Round(zAxis.X, 4), Math.Round(zAxis.Y, 4), Math.Round(zAxis.Z, 4)),
                    ["verification_state"] = verified.Count == createdHandles.Count ? "verified" : "partial"
                };
                JArray bbox = CadDraftingKit.ComputeHandlesBbox(db, createdHandles);
                if (bbox != null) res["bbox"] = bbox;
                if (returnHandles) res["handles"] = verified;
                else res["handles_omitted"] = true;
                return res;
            }
        }

        private static JArray ResolveExtrudePolygons(JObject args)
        {
            if (args["polygons"] is JArray arr && arr.Count > 0) return arr;
            if (args["polygon"] is JArray single && single.Count >= 3)
                return new JArray { single };
            return null;
        }

        private static List<JObject> ResolveBooleanSteps(JObject args)
        {
            var list = new List<JObject>();
            if (args["booleans"] is JArray batch && batch.Count > 0)
            {
                foreach (JToken tok in batch)
                {
                    if (tok is JObject o) list.Add(o);
                }
                return list;
            }
            list.Add(args);
            return list;
        }

        private static bool SolidsExtentsOverlap(Solid3d a, Solid3d b)
        {
            try
            {
                Extents3d ea = a.GeometricExtents;
                Extents3d eb = b.GeometricExtents;
                const double tol = 1e-4;
                return ea.MinPoint.X <= eb.MaxPoint.X + tol && ea.MaxPoint.X >= eb.MinPoint.X - tol
                    && ea.MinPoint.Y <= eb.MaxPoint.Y + tol && ea.MaxPoint.Y >= eb.MinPoint.Y - tol
                    && ea.MinPoint.Z <= eb.MaxPoint.Z + tol && ea.MaxPoint.Z >= eb.MinPoint.Z - tol;
            }
            catch
            {
                return true; // If extents unavailable, allow boolean attempt
            }
        }

        private static double? TryGetSolidVolume(Solid3d s)
        {
            try { return s.MassProperties.Volume; } catch { return null; }
        }

        private static void ResolveSectionPlane(JObject args, out Point3d planePt, out Vector3d planeNormal)
        {
            string axis = ((string)args["axis"] ?? "").Trim().ToLowerInvariant();
            double offset = (double?)args["offset"] ?? 0.0;
            if (!string.IsNullOrEmpty(axis))
            {
                switch (axis)
                {
                    case "xy":
                        planePt = new Point3d(0, 0, offset);
                        planeNormal = Vector3d.ZAxis;
                        return;
                    case "xz":
                        planePt = new Point3d(0, offset, 0);
                        planeNormal = Vector3d.YAxis;
                        return;
                    case "yz":
                        planePt = new Point3d(offset, 0, 0);
                        planeNormal = Vector3d.XAxis;
                        return;
                    default:
                        throw new ArgumentException("section 'axis' must be 'xy', 'xz', or 'yz'.");
                }
            }

            planePt = CadDraftingKit.ReadPoint3d(args["plane_point"], "plane_point");
            Point3d nPt = CadDraftingKit.ReadPoint3d(args["plane_normal"], "plane_normal");
            planeNormal = new Vector3d(nPt.X, nPt.Y, nPt.Z);
            if (planeNormal.Length < 1e-9)
                throw new ArgumentException("section 'plane_normal' must be a non-zero vector.");
            planeNormal = planeNormal.GetNormal();
        }

        private static void BuildPlaneBasis(Vector3d normal, out Vector3d uAxis, out Vector3d vAxis, out Vector3d zAxis)
        {
            zAxis = normal.GetNormal();
            // Right-hand rule for vertical section planes: u = normal x Z (e.g. normal=+Y -> u=+X East right, v=+Z up)
            if (Math.Abs(zAxis.DotProduct(Vector3d.ZAxis)) < 0.99)
            {
                uAxis = zAxis.CrossProduct(Vector3d.ZAxis).GetNormal();
                vAxis = uAxis.CrossProduct(zAxis).GetNormal();
                if (vAxis.Z < 0) vAxis = -vAxis;
            }
            else
            {
                uAxis = Vector3d.XAxis;
                vAxis = zAxis.CrossProduct(uAxis).GetNormal();
            }
        }

        private static void ValidatePrimitiveSpec(JObject item, string kind, int idx)
        {
            string pfx = $"create_primitives items[{idx}] ({kind})";
            switch (kind)
            {
                case "box":
                case "wedge":
                    if (item["origin"] == null && item["center"] == null)
                        throw new ArgumentException($"{pfx} requires 'origin' or 'center'.");
                    if (((double?)(item["length_x"] ?? item["dx"] ?? item["width"]) ?? 0) <= 0 ||
                        ((double?)(item["width_y"] ?? item["dy"] ?? item["depth"]) ?? 0) <= 0 ||
                        ((double?)(item["height_z"] ?? item["dz"] ?? item["height"]) ?? 0) <= 0)
                        throw new ArgumentException($"{pfx} requires positive length_x, width_y, and height_z.");
                    return;
                case "cylinder":
                    if (item["center"] == null && item["base_center"] == null)
                        throw new ArgumentException($"{pfx} requires 'center' or 'base_center'.");
                    if (((double?)item["radius"] ?? 0) <= 0 || ((double?)(item["height"] ?? item["height_z"]) ?? 0) <= 0)
                        throw new ArgumentException($"{pfx} requires positive 'radius' and 'height'.");
                    return;
                case "cone":
                    if (item["center"] == null && item["base_center"] == null)
                        throw new ArgumentException($"{pfx} requires 'center' or 'base_center'.");
                    if (((double?)(item["base_radius"] ?? item["radius"]) ?? 0) <= 0 || ((double?)(item["height"] ?? item["height_z"]) ?? 0) <= 0)
                        throw new ArgumentException($"{pfx} requires positive 'base_radius' and 'height'.");
                    return;
                case "sphere":
                    CadDraftingKit.ReadPoint3d(item["center"], $"{pfx}.center");
                    if (((double?)item["radius"] ?? 0) <= 0)
                        throw new ArgumentException($"{pfx} requires positive 'radius'.");
                    return;
                case "torus":
                    CadDraftingKit.ReadPoint3d(item["center"], $"{pfx}.center");
                    if (((double?)item["major_radius"] ?? 0) <= 0 || ((double?)item["tube_radius"] ?? 0) <= 0)
                        throw new ArgumentException($"{pfx} requires positive 'major_radius' and 'tube_radius'.");
                    return;
                case "pyramid":
                    if (item["center"] == null && item["base_center"] == null)
                        throw new ArgumentException($"{pfx} requires 'center' or 'base_center'.");
                    if (((double?)item["radius"] ?? 0) <= 0 || ((double?)(item["height"] ?? item["height_z"]) ?? 0) <= 0)
                        throw new ArgumentException($"{pfx} requires positive 'radius' and 'height'.");
                    return;
                default:
                    throw new ArgumentException($"{pfx}: unsupported primitive kind. Supported: box, cylinder, cone, sphere, wedge, torus, pyramid.");
            }
        }

        private static Solid3d BuildPrimitiveSolid(JObject item, string kind)
        {
            var solid = new Solid3d();
            solid.SetDatabaseDefaults();
            double rotDeg = (double?)item["rotation_deg"] ?? 0.0;

            switch (kind)
            {
                case "box":
                case "wedge":
                {
                    double lx = (double?)(item["length_x"] ?? item["dx"] ?? item["width"]) ?? 0;
                    double wy = (double?)(item["width_y"] ?? item["dy"] ?? item["depth"]) ?? 0;
                    double hz = (double?)(item["height_z"] ?? item["dz"] ?? item["height"]) ?? 0;
                    if (kind == "box") solid.CreateBox(lx, wy, hz);
                    else solid.CreateWedge(lx, wy, hz);

                    Point3d targetCenter;
                    if (item["center"] != null)
                    {
                        targetCenter = CadDraftingKit.ReadPoint3d(item["center"], "center");
                    }
                    else
                    {
                        Point3d o = CadDraftingKit.ReadPoint3d(item["origin"], "origin");
                        targetCenter = new Point3d(o.X + lx * 0.5, o.Y + wy * 0.5, o.Z + hz * 0.5);
                    }

                    if (Math.Abs(rotDeg) > 1e-9)
                        solid.TransformBy(Matrix3d.Rotation(rotDeg * Math.PI / 180.0, Vector3d.ZAxis, Point3d.Origin));
                    solid.TransformBy(Matrix3d.Displacement(targetCenter - Point3d.Origin));
                    return solid;
                }

                case "cylinder":
                {
                    double r = (double)item["radius"];
                    double h = (double)(item["height"] ?? item["height_z"]);
                    solid.CreateFrustum(h, r, r, r);
                    Point3d c = ReadVerticalCenter(item, h);
                    solid.TransformBy(Matrix3d.Displacement(c - Point3d.Origin));
                    return solid;
                }

                case "cone":
                {
                    double rb = (double)(item["base_radius"] ?? item["radius"]);
                    double rt = (double?)item["top_radius"] ?? 0.0;
                    double h = (double)(item["height"] ?? item["height_z"]);
                    solid.CreateFrustum(h, rb, rb, Math.Max(0.0, rt));
                    Point3d c = ReadVerticalCenter(item, h);
                    solid.TransformBy(Matrix3d.Displacement(c - Point3d.Origin));
                    return solid;
                }

                case "sphere":
                {
                    double r = (double)item["radius"];
                    Point3d c = CadDraftingKit.ReadPoint3d(item["center"], "center");
                    solid.CreateSphere(r);
                    solid.TransformBy(Matrix3d.Displacement(c - Point3d.Origin));
                    return solid;
                }

                case "torus":
                {
                    double mr = (double)item["major_radius"];
                    double tr = (double)item["tube_radius"];
                    Point3d c = CadDraftingKit.ReadPoint3d(item["center"], "center");
                    solid.CreateTorus(mr, tr);
                    solid.TransformBy(Matrix3d.Displacement(c - Point3d.Origin));
                    return solid;
                }

                case "pyramid":
                {
                    double r = (double)item["radius"];
                    double rt = (double?)item["top_radius"] ?? 0.0;
                    double h = (double)(item["height"] ?? item["height_z"]);
                    int sides = Math.Max(3, Math.Min(32, (int?)item["sides"] ?? 4));
                    solid.CreatePyramid(h, sides, r, Math.Max(0.0, rt));
                    Point3d c = ReadVerticalCenter(item, h);
                    if (Math.Abs(rotDeg) > 1e-9)
                        solid.TransformBy(Matrix3d.Rotation(rotDeg * Math.PI / 180.0, Vector3d.ZAxis, Point3d.Origin));
                    solid.TransformBy(Matrix3d.Displacement(c - Point3d.Origin));
                    return solid;
                }

                default:
                    throw new ArgumentException("Unsupported primitive kind '" + kind + "'.");
            }
        }

        private static Point3d ReadVerticalCenter(JObject item, double height)
        {
            if (item["base_center"] != null)
            {
                Point3d bc = CadDraftingKit.ReadPoint3d(item["base_center"], "base_center");
                return new Point3d(bc.X, bc.Y, bc.Z + height * 0.5);
            }
            Point3d c = CadDraftingKit.ReadPoint3d(item["center"], "center");
            return c;
        }

        private static void ParsePolygonSpec(
            JToken tok,
            double defaultHeight,
            int idx,
            out List<Point2d> points,
            out double height,
            out double baseZ,
            out double? taperDeg,
            out string layer)
        {
            JArray ptsArr;
            height = defaultHeight;
            baseZ = 0.0;
            taperDeg = null;
            layer = null;

            if (tok is JArray raw)
            {
                ptsArr = raw;
            }
            else if (tok is JObject o)
            {
                ptsArr = (o["pts"] ?? o["points"] ?? o["boundary"]) as JArray;
                height = (double?)o["height"] ?? defaultHeight;
                baseZ = (double?)o["base_z"] ?? 0.0;
                taperDeg = (double?)o["taper_angle_deg"];
                layer = ((string)o["layer"] ?? "").Trim();
            }
            else
            {
                throw new ArgumentException($"extrude polygons[{idx}] must be an array of [x,y] points or {{ pts, height?, base_z?, taper_angle_deg?, layer? }}.");
            }

            if (ptsArr == null || ptsArr.Count < 3)
                throw new ArgumentException($"extrude polygons[{idx}] requires at least 3 points.");

            points = new List<Point2d>(ptsArr.Count);
            for (int i = 0; i < ptsArr.Count; i++)
            {
                Point3d p = CadDraftingKit.ReadPoint3d(ptsArr[i], $"extrude polygons[{idx}][{i}]");
                var pt2 = new Point2d(p.X, p.Y);
                if (points.Count == 0 || !pt2.IsEqualTo(points[points.Count - 1], new Tolerance(1e-6, 1e-6)))
                    points.Add(pt2);
            }
            if (points.Count > 1 && points[0].IsEqualTo(points[points.Count - 1], new Tolerance(1e-6, 1e-6)))
                points.RemoveAt(points.Count - 1);
            if (points.Count < 3)
                throw new ArgumentException($"extrude polygons[{idx}] requires at least 3 distinct vertices.");
        }

        private static Polyline BuildClosedPolyline(IList<Point2d> pts, double elevation)
        {
            var pl = new Polyline { Elevation = elevation };
            for (int i = 0; i < pts.Count; i++)
                pl.AddVertexAt(i, pts[i], 0.0, 0.0, 0.0);
            pl.Closed = true;
            return pl;
        }

        private static void EnsureOptionalLayerDef(Database db, Transaction tr, string layerName, JObject lDef)
        {
            if (string.IsNullOrEmpty(layerName) || lDef == null) return;
            CadDraftingKit.EnsureLayer(
                db, tr, layerName,
                (short?)(int?)(lDef["color_aci"] ?? lDef["color"]),
                (string)(lDef["linetype"] ?? lDef["lt"]),
                (double?)(lDef["lineweight_mm"] ?? lDef["lw"]),
                (string)(lDef["description"] ?? lDef["desc"]),
                (bool?)(lDef["is_plottable"] ?? lDef["plot"]));
        }

        private static HashSet<string> ReadHandleSet(JArray arr)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (arr == null) return set;
            foreach (JToken t in arr)
            {
                string s = (t?.ToString() ?? "").Trim();
                if (!string.IsNullOrEmpty(s)) set.Add(s);
            }
            return set;
        }
    }
}
