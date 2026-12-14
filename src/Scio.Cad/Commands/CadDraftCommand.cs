using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// General-purpose atomic AutoCAD drafting engine (setup_styles, draw_batch, draw_layered, list_blocks).
    /// Supports rich primitives (line, polyline with bulge/width, rectangle, arc, circle,
    /// hatch, mtext, callout, linear/aligned/radial/chain dimensions, block inserts with attributes,
    /// and native AutoCAD tables) plus ultra-compact layer-grouped drafting (draw_layered) to minimize
    /// LLM tokens, with dry_run=true default and post-commit handle re-read.
    /// </summary>
    internal static class CadDraftCommand
    {
        public static JObject Execute(JObject args)
        {
            string op = ((string)args["operation"] ?? "").Trim().ToLowerInvariant();
            if (op == "list_blocks")
            {
                Document readDoc = CadDraftingKit.RequireActiveDocument(args, true, out string readTitle);
                return ListBlocks(readDoc, readTitle, args);
            }

            bool dryRun = (bool?)args["dry_run"] ?? true;
            Document doc = CadDraftingKit.RequireActiveDocument(args, dryRun, out string activeTitle);
            string fingerprint = CadConfirmationStore.ComputeFingerprint("cad_draft", doc.Name, args);

            if (dryRun)
            {
                string token = CadConfirmationStore.Issue(fingerprint);
                JObject preview = Preview(op, args);
                preview["dry_run"] = true;
                preview["verification_state"] = "rehearsed";
                preview["active_document"] = activeTitle;
                preview["confirmation_token"] = token;
                if (args["criteria_ref"] != null) preview["criteria_ref"] = args["criteria_ref"].DeepClone();
                return preview;
            }

            string tokenError = CadConfirmationStore.Consume((string)args["confirmation_token"], fingerprint);
            if (tokenError != null)
                throw new InvalidOperationException(tokenError);

            JObject committed = CommitAndVerify(doc, op, args);
            committed["dry_run"] = false;
            committed["active_document"] = activeTitle;
            if (args["criteria_ref"] != null) committed["criteria_ref"] = args["criteria_ref"].DeepClone();
            return committed;
        }

        private static JObject ListBlocks(Document doc, string activeTitle, JObject args)
        {
            string filter = ((string)args["name_filter"] ?? "").Trim();
            int limit = Math.Max(1, Math.Min(500, (int?)args["limit"] ?? 100));
            var items = new JArray();

            using (doc.LockDocument())
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                foreach (ObjectId btrId in bt)
                {
                    if (items.Count >= limit) break;
                    var btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                    if (btr.IsLayout || btr.IsAnonymous || btr.IsFromExternalReference) continue;
                    if (!string.IsNullOrEmpty(filter) &&
                        btr.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    var attTags = new JArray();
                    int entityCount = 0;
                    foreach (ObjectId entId in btr)
                    {
                        entityCount++;
                        if (tr.GetObject(entId, OpenMode.ForRead) is AttributeDefinition ad && !ad.Constant)
                            attTags.Add(ad.Tag);
                    }

                    items.Add(new JObject
                    {
                        ["name"] = btr.Name,
                        ["entity_count"] = entityCount,
                        ["attribute_tags"] = attTags
                    });
                }
                tr.Commit();
            }

            return new JObject
            {
                ["operation"] = "list_blocks",
                ["active_document"] = activeTitle,
                ["count"] = items.Count,
                ["blocks"] = items
            };
        }

        private static JObject Preview(string op, JObject args)
        {
            if (op == "setup_styles")
            {
                int layers = (args["layers"] as JArray)?.Count ?? 0;
                int textStyles = (args["text_styles"] as JArray)?.Count ?? 0;
                int dimStyles = (args["dim_styles"] as JArray)?.Count ?? 0;
                if (layers + textStyles + dimStyles == 0)
                    throw new ArgumentException("setup_styles requires at least one of 'layers', 'text_styles', or 'dim_styles'.");

                return new JObject
                {
                    ["operation"] = op,
                    ["would_process_layers"] = layers,
                    ["would_process_text_styles"] = textStyles,
                    ["would_process_dim_styles"] = dimStyles
                };
            }

            if (op == "draw_batch")
            {
                var items = args["items"] as JArray ?? new JArray();
                if (items.Count == 0)
                    throw new ArgumentException("draw_batch requires a non-empty 'items' array.");

                string defaultLayer = ((string)args["default_layer"] ?? "").Trim();
                var layerByKind = args["layer_by_kind"] as JObject;
                var kindCounts = new JObject();
                var layerCounts = new JObject();
                for (int i = 0; i < items.Count; i++)
                {
                    if (!(items[i] is JObject item))
                        throw new ArgumentException($"draw_batch items[{i}] must be a JSON object.");
                    ValidateBatchItem(item, i);
                    string kind = ((string)item["kind"] ?? "unknown").Trim().ToLowerInvariant();
                    kindCounts[kind] = ((int?)kindCounts[kind] ?? 0) + 1;
                    string lyr = ResolveItemLayer(item, kind, defaultLayer, layerByKind);
                    string lyrKey = string.IsNullOrEmpty(lyr) ? "(current)" : lyr;
                    layerCounts[lyrKey] = ((int?)layerCounts[lyrKey] ?? 0) + 1;
                }

                return new JObject
                {
                    ["operation"] = op,
                    ["would_create_items"] = items.Count,
                    ["would_setup_layers"] = (args["setup_layers"] as JArray)?.Count ?? 0,
                    ["by_kind"] = kindCounts,
                    ["by_layer"] = layerCounts
                };
            }

            if (op == "draw_layered")
            {
                var layersObj = args["layers"] as JObject;
                if (layersObj == null || !layersObj.HasValues)
                    throw new ArgumentException("draw_layered requires a non-empty 'layers' object keyed by layer name.");

                var byLayer = new JObject();
                var byKind = new JObject();
                int total = 0;

                foreach (JProperty lp in layersObj.Properties())
                {
                    if (!(lp.Value is JObject lSpec))
                        throw new ArgumentException($"draw_layered layers['{lp.Name}'] must be a JSON object.");
                    ValidateCompactLayerBucket(lp.Name, lSpec);
                    int layerTotal = 0;
                    CountCompactBucket(lSpec, "L", "line", ref layerTotal, byKind);
                    CountCompactBucket(lSpec, "R", "rectangle", ref layerTotal, byKind);
                    CountCompactBucket(lSpec, "P", "polyline", ref layerTotal, byKind);
                    CountCompactBucket(lSpec, "C", "circle", ref layerTotal, byKind);
                    CountCompactBucket(lSpec, "A", "arc", ref layerTotal, byKind);
                    CountCompactBucket(lSpec, "H", "hatch", ref layerTotal, byKind);
                    CountCompactBucket(lSpec, "T", "mtext", ref layerTotal, byKind);
                    CountCompactBucket(lSpec, "DC", "dim_chain", ref layerTotal, byKind);
                    CountCompactBucket(lSpec, "DA", "dim_aligned", ref layerTotal, byKind);
                    CountCompactBucket(lSpec, "B", "insert_block", ref layerTotal, byKind);
                    byLayer[lp.Name] = layerTotal;
                    total += layerTotal;
                }

                if (total == 0)
                    throw new ArgumentException("draw_layered requires at least one primitive array (L, R, P, C, A, H, T, DC, DA, B) across 'layers'.");

                return new JObject
                {
                    ["operation"] = op,
                    ["layer_count"] = layersObj.Count,
                    ["would_create_items"] = total,
                    ["by_layer"] = byLayer,
                    ["by_kind"] = byKind
                };
            }

            throw new ArgumentException("Unsupported cad_draft operation '" + op + "'.");
        }

        private static JObject CommitAndVerify(Document doc, string op, JObject args)
        {
            Database db = doc.Database;

            if (op == "setup_styles")
            {
                var layers = args["layers"] as JArray ?? new JArray();
                var textStyles = args["text_styles"] as JArray ?? new JArray();
                var dimStyles = args["dim_styles"] as JArray ?? new JArray();

                var layerNames = new List<string>();
                var textStyleNames = new List<string>();
                var dimStyleNames = new List<string>();

                using (doc.LockDocument())
                {
                    using (Transaction tr = db.TransactionManager.StartTransaction())
                    {
                        foreach (JObject l in layers)
                        {
                            string name = ((string)l["name"] ?? "").Trim();
                            if (string.IsNullOrEmpty(name)) continue;
                            CadDraftingKit.EnsureLayer(
                                db, tr, name,
                                (short?)(int?)l["color_aci"],
                                (string)l["linetype"],
                                (double?)l["lineweight_mm"],
                                (string)l["description"],
                                (bool?)l["is_plottable"]);
                            layerNames.Add(name);
                        }

                        foreach (JObject ts in textStyles)
                        {
                            string name = ((string)ts["name"] ?? "").Trim();
                            if (string.IsNullOrEmpty(name)) continue;
                            CadDraftingKit.EnsureTextStyle(
                                db, tr, name,
                                (string)ts["font"] ?? "Arial",
                                (double?)ts["height"] ?? 0.0);
                            textStyleNames.Add(name);
                        }

                        foreach (JObject ds in dimStyles)
                        {
                            string name = ((string)ds["name"] ?? "").Trim();
                            if (string.IsNullOrEmpty(name)) continue;
                            CadDraftingKit.EnsureDimStyle(
                                db, tr, name,
                                (double?)ds["text_height"] ?? 0.18,
                                (double?)ds["arrow_size"] ?? 0.15,
                                (double?)ds["overall_scale"] ?? 1.0,
                                (int?)ds["precision"] ?? 2);
                            dimStyleNames.Add(name);
                        }

                        tr.Commit();
                    }

                    int verifiedLayers = 0;
                    using (Transaction vtr = db.TransactionManager.StartTransaction())
                    {
                        var lt = (LayerTable)vtr.GetObject(db.LayerTableId, OpenMode.ForRead);
                        foreach (string ln in layerNames)
                            if (lt.Has(ln)) verifiedLayers++;
                        vtr.Commit();
                    }

                    return new JObject
                    {
                        ["operation"] = op,
                        ["layers_processed"] = layerNames.Count,
                        ["verified_layers"] = verifiedLayers,
                        ["text_styles_processed"] = textStyleNames.Count,
                        ["dim_styles_processed"] = dimStyleNames.Count,
                        ["verification_state"] = verifiedLayers == layerNames.Count ? "verified" : "partial"
                    };
                }
            }

            if (op == "draw_batch")
            {
                var items = args["items"] as JArray ?? new JArray();
                string defaultDimStyleName = ((string)args["dim_style"] ?? "").Trim();
                string defaultLayer = ((string)args["default_layer"] ?? "").Trim();
                var layerByKind = args["layer_by_kind"] as JObject;
                var createdHandles = new List<string>();
                var byLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var byKind = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                using (doc.LockDocument())
                {
                    using (Transaction tr = db.TransactionManager.StartTransaction())
                    {
                        ApplyInlineStyles(db, tr, args["setup_layers"] as JArray, args["text_styles"] as JArray, args["dim_styles"] as JArray);

                        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                        var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                        ObjectId dimStyleId = string.IsNullOrEmpty(defaultDimStyleName)
                            ? db.Dimstyle
                            : CadDraftingKit.EnsureDimStyle(db, tr, defaultDimStyleName);

                        for (int i = 0; i < items.Count; i++)
                        {
                            var item = (JObject)items[i];
                            int before = createdHandles.Count;
                            string kind = ((string)item["kind"] ?? "").Trim().ToLowerInvariant();
                            string resolvedLayer = ResolveItemLayer(item, kind, defaultLayer, layerByKind);
                            try
                            {
                                DrawBatchItem(db, tr, bt, ms, dimStyleId, item, resolvedLayer, createdHandles);
                            }
                            catch (Exception ex)
                            {
                                throw new InvalidOperationException($"draw_batch items[{i}] (kind='{kind}', layer='{resolvedLayer}'): {ex.Message}", ex);
                            }
                            int added = createdHandles.Count - before;
                            IncrementCount(byKind, string.IsNullOrEmpty(kind) ? "unknown" : kind, added);
                            IncrementCount(byLayer, string.IsNullOrEmpty(resolvedLayer) ? "(current)" : resolvedLayer, added);
                        }
                        tr.Commit();
                    }

                    return BuildDraftCommitResult(db, op, createdHandles, byLayer, byKind, (bool?)args["return_handles"], defaultReturnThreshold: 50);
                }
            }

            if (op == "draw_layered")
            {
                var layersObj = args["layers"] as JObject ?? new JObject();
                string defaultDimStyleName = ((string)args["dim_style"] ?? "").Trim();
                var createdHandles = new List<string>();
                var byLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var byKind = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                using (doc.LockDocument())
                {
                    using (Transaction tr = db.TransactionManager.StartTransaction())
                    {
                        ApplyInlineStyles(db, tr, null, args["text_styles"] as JArray, args["dim_styles"] as JArray);

                        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                        var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                        ObjectId dimStyleId = string.IsNullOrEmpty(defaultDimStyleName)
                            ? db.Dimstyle
                            : CadDraftingKit.EnsureDimStyle(db, tr, defaultDimStyleName);

                        foreach (JProperty lp in layersObj.Properties())
                        {
                            string layerName = (lp.Name ?? "").Trim();
                            if (string.IsNullOrEmpty(layerName) || !(lp.Value is JObject lSpec)) continue;

                            CadDraftingKit.EnsureLayer(
                                db, tr, layerName,
                                (short?)(int?)(lSpec["color"] ?? lSpec["color_aci"]),
                                (string)(lSpec["linetype"] ?? lSpec["lt"]),
                                (double?)(lSpec["lw"] ?? lSpec["lineweight_mm"]),
                                (string)(lSpec["desc"] ?? lSpec["description"]),
                                (bool?)(lSpec["plot"] ?? lSpec["is_plottable"]));

                            try
                            {
                                DrawCompactLayerBucket(db, tr, bt, ms, dimStyleId, layerName, lSpec, createdHandles, byLayer, byKind);
                            }
                            catch (Exception ex)
                            {
                                throw new InvalidOperationException($"draw_layered layer '{layerName}': {ex.Message}", ex);
                            }
                        }

                        tr.Commit();
                    }

                    return BuildDraftCommitResult(db, op, createdHandles, byLayer, byKind, (bool?)args["return_handles"], defaultReturnThreshold: 20);
                }
            }

            throw new ArgumentException("Unsupported cad_draft operation '" + op + "'.");
        }

        private static void DrawBatchItem(
            Database db,
            Transaction tr,
            BlockTable bt,
            BlockTableRecord ms,
            ObjectId defaultDimStyleId,
            JObject spec,
            string resolvedLayer,
            List<string> createdHandles)
        {
            string kind = ((string)spec["kind"] ?? "").Trim().ToLowerInvariant();
            string layer = resolvedLayer ?? "";
            short? colorAci = (short?)(int?)spec["color_aci"];

            switch (kind)
            {
                case "line":
                    createdHandles.Add(CadDraftingKit.AddLine(
                        ms, tr, db,
                        CadDraftingKit.ReadPoint3d(spec["start"], "start"),
                        CadDraftingKit.ReadPoint3d(spec["end"], "end"),
                        layer, colorAci));
                    return;

                case "rectangle":
                {
                    Point3d origin = CadDraftingKit.ReadPoint3d(spec["origin"], "origin");
                    double w = (double?)spec["width"] ?? 0;
                    double h = (double?)spec["height"] ?? 0;
                    if (w <= 0 || h <= 0) throw new ArgumentException("rectangle requires positive 'width' and 'height'.");
                    double cw = (double?)spec["constant_width"] ?? 0.0;
                    createdHandles.Add(CadDraftingKit.AddRectangle(ms, tr, db, new Point2d(origin.X, origin.Y), w, h, layer, cw));
                    return;
                }

                case "polyline":
                {
                    var pts = spec["points"] as JArray;
                    if (pts == null || pts.Count < 2)
                        throw new ArgumentException("polyline requires 'points' with at least 2 points.");
                    var bulges = spec["bulges"] as JArray;
                    double cw = (double?)spec["constant_width"] ?? 0.0;
                    var pl = new Polyline();
                    for (int i = 0; i < pts.Count; i++)
                    {
                        Point3d p = CadDraftingKit.ReadPoint3d(pts[i], "points[" + i + "]");
                        double b = (bulges != null && i < bulges.Count) ? (double)bulges[i] : 0.0;
                        pl.AddVertexAt(i, new Point2d(p.X, p.Y), b, cw, cw);
                    }
                    pl.Closed = (bool?)spec["closed"] ?? false;
                    createdHandles.Add(CadDraftingKit.Append(ms, tr, db, pl, layer, colorAci));
                    return;
                }

                case "circle":
                {
                    double r = (double?)spec["radius"] ?? 0;
                    if (r <= 0) throw new ArgumentException("circle requires positive 'radius'.");
                    var c = new Circle(CadDraftingKit.ReadPoint3d(spec["center"], "center"), Vector3d.ZAxis, r);
                    createdHandles.Add(CadDraftingKit.Append(ms, tr, db, c, layer, colorAci));
                    return;
                }

                case "arc":
                {
                    double r = (double?)spec["radius"] ?? 0;
                    if (r <= 0) throw new ArgumentException("arc requires positive 'radius'.");
                    double startDeg = (double?)spec["start_angle_deg"] ?? 0.0;
                    double endDeg = (double?)spec["end_angle_deg"] ?? 90.0;
                    var arc = new Arc(
                        CadDraftingKit.ReadPoint3d(spec["center"], "center"),
                        r,
                        startDeg * Math.PI / 180.0,
                        endDeg * Math.PI / 180.0);
                    createdHandles.Add(CadDraftingKit.Append(ms, tr, db, arc, layer, colorAci));
                    return;
                }

                case "hatch":
                {
                    var ptsArr = spec["boundary"] as JArray;
                    if (ptsArr == null || ptsArr.Count < 3)
                        throw new ArgumentException("hatch requires 'boundary' with at least 3 points.");
                    var poly = new List<Point2d>(ptsArr.Count);
                    for (int i = 0; i < ptsArr.Count; i++)
                    {
                        Point3d p = CadDraftingKit.ReadPoint3d(ptsArr[i], "boundary[" + i + "]");
                        poly.Add(new Point2d(p.X, p.Y));
                    }
                    string h = CadDraftingKit.AddPolygonHatch(
                        ms, tr, db, poly,
                        (string)spec["pattern"] ?? "SOLID",
                        (double?)spec["pattern_scale"] ?? 1.0,
                        (double?)spec["pattern_angle_deg"] ?? 0.0,
                        layer, colorAci);
                    if (!string.IsNullOrEmpty(h)) createdHandles.Add(h);
                    return;
                }

                case "mtext":
                {
                    Point3d pos = CadDraftingKit.ReadPoint3d(spec["position"], "position");
                    string text = (string)spec["text"] ?? "";
                    double h = (double?)spec["height"] ?? 0.2;
                    double w = (double?)spec["width"] ?? 0.0;
                    double rot = (double?)spec["rotation_deg"] ?? 0.0;
                    bool mask = (bool?)spec["background_mask"] ?? false;
                    AttachmentPoint att = ParseAttachment((string)spec["alignment"]);
                    createdHandles.Add(CadDraftingKit.AddMText(ms, tr, db, pos, text, h, w, layer, att, rot, mask));
                    return;
                }

                case "callout":
                {
                    Point3d arrow = CadDraftingKit.ReadPoint3d(spec["arrow"], "arrow");
                    Point3d landing = CadDraftingKit.ReadPoint3d(spec["landing"], "landing");
                    string text = (string)spec["text"] ?? "";
                    double h = (double?)spec["height"] ?? 0.18;
                    double shelf = (double?)spec["landing_length"] ?? Math.Max(h * 4.0, 0.5);
                    createdHandles.AddRange(CadDraftingKit.AddCallout(ms, tr, db, arrow, landing, text, h, shelf, layer));
                    return;
                }

                case "dim_linear":
                {
                    Point3d p1 = CadDraftingKit.ReadPoint3d(spec["start"], "start");
                    Point3d p2 = CadDraftingKit.ReadPoint3d(spec["end"], "end");
                    Point3d dimPt = CadDraftingKit.ReadPoint3d(spec["dim_line_point"], "dim_line_point");
                    double rot = (double?)spec["rotation_deg"] ?? 0.0;
                    createdHandles.Add(CadDraftingKit.AddLinearDim(ms, tr, db, p1, p2, dimPt, rot, layer, defaultDimStyleId, (string)spec["text_override"]));
                    return;
                }

                case "dim_aligned":
                {
                    Point3d p1 = CadDraftingKit.ReadPoint3d(spec["start"], "start");
                    Point3d p2 = CadDraftingKit.ReadPoint3d(spec["end"], "end");
                    Point3d dimPt = CadDraftingKit.ReadPoint3d(spec["dim_line_point"], "dim_line_point");
                    createdHandles.Add(CadDraftingKit.AddAlignedDim(ms, tr, db, p1, p2, dimPt, layer, defaultDimStyleId, (string)spec["text_override"]));
                    return;
                }

                case "dim_radial":
                {
                    Point3d center = CadDraftingKit.ReadPoint3d(spec["center"], "center");
                    Point3d chord = CadDraftingKit.ReadPoint3d(spec["chord_point"], "chord_point");
                    double leaderLen = (double?)spec["leader_length"] ?? 0.5;
                    var dim = new RadialDimension(center, chord, leaderLen, (string)spec["text_override"] ?? "", defaultDimStyleId);
                    createdHandles.Add(CadDraftingKit.Append(ms, tr, db, dim, layer, colorAci));
                    return;
                }

                case "dim_chain":
                {
                    var ptsArr = spec["points"] as JArray;
                    if (ptsArr == null || ptsArr.Count < 2)
                        throw new ArgumentException("dim_chain requires 'points' with at least 2 points.");
                    var pts = new List<Point3d>(ptsArr.Count);
                    for (int i = 0; i < ptsArr.Count; i++)
                        pts.Add(CadDraftingKit.ReadPoint3d(ptsArr[i], "points[" + i + "]"));
                    double offset = (double?)spec["offset"] ?? 1.0;
                    bool includeTotal = (bool?)spec["include_total"] ?? true;
                    double? rot = (double?)spec["rotation_deg"];
                    createdHandles.AddRange(CadDraftingKit.AddDimChain(ms, tr, db, pts, offset, includeTotal, rot, layer, defaultDimStyleId));
                    return;
                }

                case "insert_block":
                {
                    string blockName = ((string)spec["block_name"] ?? "").Trim();
                    Point3d pos = CadDraftingKit.ReadPoint3d(spec["position"], "position");
                    double sx = (double?)spec["scale_x"] ?? (double?)spec["scale"] ?? 1.0;
                    double sy = (double?)spec["scale_y"] ?? (double?)spec["scale"] ?? 1.0;
                    double sz = (double?)spec["scale_z"] ?? (double?)spec["scale"] ?? 1.0;
                    double rotDeg = (double?)spec["rotation_deg"] ?? 0.0;
                    createdHandles.Add(CadDraftingKit.AddBlockInsert(
                        bt, ms, tr, db, blockName, pos, rotDeg, sx, sy, sz, layer, colorAci, spec["attributes"] as JObject));
                    return;
                }

                case "table":
                {
                    Point3d pos = CadDraftingKit.ReadPoint3d(spec["position"], "position");
                    string title = (string)spec["title"] ?? "";
                    var headers = ReadStringList(spec["headers"] as JArray);
                    var rows = new List<IList<string>>();
                    if (spec["rows"] is JArray rowsArr)
                    {
                        foreach (JToken rTok in rowsArr)
                            rows.Add(ReadStringList(rTok as JArray));
                    }
                    var colWidths = new List<double>();
                    if (spec["col_widths"] is JArray cwArr)
                    {
                        foreach (JToken wTok in cwArr) colWidths.Add((double)wTok);
                    }
                    double th = (double?)spec["height"] ?? 0.18;
                    createdHandles.Add(CadDraftingKit.AddTable(ms, tr, db, pos, title, headers, rows, colWidths, th, layer));
                    return;
                }

                default:
                    throw new ArgumentException("Unsupported draw_batch item kind '" + kind + "'.");
            }
        }

        private static AttachmentPoint ParseAttachment(string align) => CadDraftingKit.ParseAttachment(align);

        private static string ResolveItemLayer(JObject item, string kind, string defaultLayer, JObject layerByKind)
        {
            string explicitLayer = ((string)item["layer"] ?? "").Trim();
            if (!string.IsNullOrEmpty(explicitLayer)) return explicitLayer;
            if (layerByKind != null && !string.IsNullOrEmpty(kind))
            {
                string mapped = ((string)layerByKind[kind] ?? "").Trim();
                if (!string.IsNullOrEmpty(mapped)) return mapped;
            }
            return defaultLayer ?? "";
        }

        private static void ApplyInlineStyles(Database db, Transaction tr, JArray layers, JArray textStyles, JArray dimStyles)
        {
            if (layers != null)
            {
                foreach (JObject l in layers)
                {
                    string name = ((string)l["name"] ?? "").Trim();
                    if (string.IsNullOrEmpty(name)) continue;
                    CadDraftingKit.EnsureLayer(
                        db, tr, name,
                        (short?)(int?)(l["color_aci"] ?? l["color"]),
                        (string)(l["linetype"] ?? l["lt"]),
                        (double?)(l["lineweight_mm"] ?? l["lw"]),
                        (string)(l["description"] ?? l["desc"]),
                        (bool?)(l["is_plottable"] ?? l["plot"]));
                }
            }

            if (textStyles != null)
            {
                foreach (JObject ts in textStyles)
                {
                    string name = ((string)ts["name"] ?? "").Trim();
                    if (string.IsNullOrEmpty(name)) continue;
                    CadDraftingKit.EnsureTextStyle(db, tr, name, (string)ts["font"] ?? "Arial", (double?)ts["height"] ?? 0.0);
                }
            }

            if (dimStyles != null)
            {
                foreach (JObject ds in dimStyles)
                {
                    string name = ((string)ds["name"] ?? "").Trim();
                    if (string.IsNullOrEmpty(name)) continue;
                    CadDraftingKit.EnsureDimStyle(
                        db, tr, name,
                        (double?)ds["text_height"] ?? 0.18,
                        (double?)ds["arrow_size"] ?? 0.15,
                        (double?)ds["overall_scale"] ?? 1.0,
                        (int?)ds["precision"] ?? 2);
                }
            }
        }

        private static void CountCompactBucket(JObject lSpec, string key, string kind, ref int layerTotal, JObject byKind)
        {
            if (lSpec[key] is JArray arr && arr.Count > 0)
            {
                layerTotal += arr.Count;
                byKind[kind] = ((int?)byKind[kind] ?? 0) + arr.Count;
            }
        }

        private static void DrawCompactLayerBucket(
            Database db,
            Transaction tr,
            BlockTable bt,
            BlockTableRecord ms,
            ObjectId dimStyleId,
            string layer,
            JObject lSpec,
            List<string> createdHandles,
            Dictionary<string, int> byLayer,
            Dictionary<string, int> byKind)
        {
            // L: [[x1, y1, x2, y2], ...]
            if (lSpec["L"] is JArray lines)
            {
                foreach (JToken tok in lines)
                {
                    if (!(tok is JArray a) || a.Count < 4)
                        throw new ArgumentException("draw_layered L item must be [x1, y1, x2, y2].");
                    createdHandles.Add(CadDraftingKit.AddLine(
                        ms, tr, db,
                        new Point3d((double)a[0], (double)a[1], 0),
                        new Point3d((double)a[2], (double)a[3], 0),
                        layer));
                    IncrementCount(byLayer, layer, 1);
                    IncrementCount(byKind, "line", 1);
                }
            }

            // R: [[x, y, w, h, cw?], ...]
            if (lSpec["R"] is JArray rects)
            {
                foreach (JToken tok in rects)
                {
                    if (!(tok is JArray a) || a.Count < 4)
                        throw new ArgumentException("draw_layered R item must be [x, y, width, height, constant_width?].");
                    double w = (double)a[2];
                    double h = (double)a[3];
                    if (w <= 0 || h <= 0) throw new ArgumentException("draw_layered R requires positive width and height.");
                    double cw = a.Count >= 5 ? (double)a[4] : 0.0;
                    createdHandles.Add(CadDraftingKit.AddRectangle(ms, tr, db, new Point2d((double)a[0], (double)a[1]), w, h, layer, cw));
                    IncrementCount(byLayer, layer, 1);
                    IncrementCount(byKind, "rectangle", 1);
                }
            }

            // P: [[[x,y], ...]] or [{ pts: [[x,y],...], closed: true, bulges: [...], w: 0 }]
            if (lSpec["P"] is JArray plines)
            {
                foreach (JToken tok in plines)
                {
                    JArray ptsArr;
                    JArray bulges = null;
                    bool closed = false;
                    double cw = 0.0;

                    if (tok is JArray rawPts)
                    {
                        ptsArr = rawPts;
                    }
                    else if (tok is JObject pObj)
                    {
                        ptsArr = (pObj["pts"] ?? pObj["points"]) as JArray;
                        bulges = pObj["bulges"] as JArray;
                        closed = (bool?)(pObj["closed"] ?? pObj["c"]) ?? false;
                        cw = (double?)(pObj["w"] ?? pObj["constant_width"]) ?? 0.0;
                    }
                    else
                    {
                        throw new ArgumentException("draw_layered P item must be a point array or { pts, closed?, bulges?, w? }.");
                    }

                    if (ptsArr == null || ptsArr.Count < 2)
                        throw new ArgumentException("draw_layered P requires at least 2 points.");

                    var pl = new Polyline();
                    for (int i = 0; i < ptsArr.Count; i++)
                    {
                        Point3d p = CadDraftingKit.ReadPoint3d(ptsArr[i], "P[" + i + "]");
                        double b = (bulges != null && i < bulges.Count) ? (double)bulges[i] : 0.0;
                        pl.AddVertexAt(i, new Point2d(p.X, p.Y), b, cw, cw);
                    }
                    pl.Closed = closed;
                    createdHandles.Add(CadDraftingKit.Append(ms, tr, db, pl, layer));
                    IncrementCount(byLayer, layer, 1);
                    IncrementCount(byKind, "polyline", 1);
                }
            }

            // C: [[cx, cy, r], ...]
            if (lSpec["C"] is JArray circles)
            {
                foreach (JToken tok in circles)
                {
                    if (!(tok is JArray a) || a.Count < 3)
                        throw new ArgumentException("draw_layered C item must be [cx, cy, radius].");
                    double r = (double)a[2];
                    if (r <= 0) throw new ArgumentException("draw_layered C requires positive radius.");
                    var c = new Circle(new Point3d((double)a[0], (double)a[1], 0), Vector3d.ZAxis, r);
                    createdHandles.Add(CadDraftingKit.Append(ms, tr, db, c, layer));
                    IncrementCount(byLayer, layer, 1);
                    IncrementCount(byKind, "circle", 1);
                }
            }

            // A: [[cx, cy, r, start_deg, end_deg], ...]
            if (lSpec["A"] is JArray arcs)
            {
                foreach (JToken tok in arcs)
                {
                    if (!(tok is JArray a) || a.Count < 5)
                        throw new ArgumentException("draw_layered A item must be [cx, cy, radius, start_deg, end_deg].");
                    double r = (double)a[2];
                    if (r <= 0) throw new ArgumentException("draw_layered A requires positive radius.");
                    var arc = new Arc(
                        new Point3d((double)a[0], (double)a[1], 0),
                        r,
                        (double)a[3] * Math.PI / 180.0,
                        (double)a[4] * Math.PI / 180.0);
                    createdHandles.Add(CadDraftingKit.Append(ms, tr, db, arc, layer));
                    IncrementCount(byLayer, layer, 1);
                    IncrementCount(byKind, "arc", 1);
                }
            }

            // H: [{ pts: [[x,y],...], pat?: "SOLID", scale?: 1, ang?: 0 }] or [[[x,y],...]]
            if (lSpec["H"] is JArray hatches)
            {
                foreach (JToken tok in hatches)
                {
                    JArray ptsArr;
                    string pat = "SOLID";
                    double scale = 1.0;
                    double ang = 0.0;

                    if (tok is JArray rawPts)
                    {
                        ptsArr = rawPts;
                    }
                    else if (tok is JObject hObj)
                    {
                        ptsArr = (hObj["pts"] ?? hObj["boundary"]) as JArray;
                        pat = (string)(hObj["pat"] ?? hObj["pattern"]) ?? "SOLID";
                        scale = (double?)(hObj["scale"] ?? hObj["pattern_scale"]) ?? 1.0;
                        ang = (double?)(hObj["ang"] ?? hObj["pattern_angle_deg"]) ?? 0.0;
                    }
                    else
                    {
                        throw new ArgumentException("draw_layered H item must be a point array or { pts, pat?, scale?, ang? }.");
                    }

                    if (ptsArr == null || ptsArr.Count < 3)
                        throw new ArgumentException("draw_layered H requires at least 3 boundary points.");

                    var poly = new List<Point2d>(ptsArr.Count);
                    for (int i = 0; i < ptsArr.Count; i++)
                    {
                        Point3d p = CadDraftingKit.ReadPoint3d(ptsArr[i], "H[" + i + "]");
                        poly.Add(new Point2d(p.X, p.Y));
                    }
                    string hHandle = CadDraftingKit.AddPolygonHatch(ms, tr, db, poly, pat, scale, ang, layer);
                    if (!string.IsNullOrEmpty(hHandle))
                    {
                        createdHandles.Add(hHandle);
                        IncrementCount(byLayer, layer, 1);
                        IncrementCount(byKind, "hatch", 1);
                    }
                }
            }

            // T: [[x, y, "text", height?, align?, rot_deg?, width?], ...]
            if (lSpec["T"] is JArray texts)
            {
                foreach (JToken tok in texts)
                {
                    if (!(tok is JArray a) || a.Count < 3)
                        throw new ArgumentException("draw_layered T item must be [x, y, text, height?, align?, rot_deg?, width?].");
                    double x = (double)a[0];
                    double y = (double)a[1];
                    string text = a[2]?.ToString() ?? "";
                    double h = a.Count >= 4 && a[3].Type != JTokenType.Null ? (double)a[3] : 0.2;
                    string align = a.Count >= 5 ? (string)a[4] : null;
                    double rot = a.Count >= 6 && a[5].Type != JTokenType.Null ? (double)a[5] : 0.0;
                    double w = a.Count >= 7 && a[6].Type != JTokenType.Null ? (double)a[6] : 0.0;
                    createdHandles.Add(CadDraftingKit.AddMText(
                        ms, tr, db, new Point3d(x, y, 0), text, h, w, layer, CadDraftingKit.ParseAttachment(align), rot));
                    IncrementCount(byLayer, layer, 1);
                    IncrementCount(byKind, "mtext", 1);
                }
            }

            // DC: [{ pts: [[x,y],...], offset?: 1.0, total?: true, rot?: 0 }] or [[[x,y],...], offset, total?]
            if (lSpec["DC"] is JArray dimChains)
            {
                foreach (JToken tok in dimChains)
                {
                    JArray ptsArr;
                    double offset = 1.0;
                    bool includeTotal = true;
                    double? rot = null;

                    if (tok is JObject dcObj)
                    {
                        ptsArr = (dcObj["pts"] ?? dcObj["points"]) as JArray;
                        offset = (double?)dcObj["offset"] ?? 1.0;
                        includeTotal = (bool?)(dcObj["total"] ?? dcObj["include_total"]) ?? true;
                        rot = (double?)(dcObj["rot"] ?? dcObj["rotation_deg"]);
                    }
                    else if (tok is JArray dcArr && dcArr.Count >= 1 && dcArr[0] is JArray innerPts)
                    {
                        ptsArr = innerPts;
                        if (dcArr.Count >= 2 && dcArr[1].Type != JTokenType.Null) offset = (double)dcArr[1];
                        if (dcArr.Count >= 3 && dcArr[2].Type != JTokenType.Null) includeTotal = (bool)dcArr[2];
                        if (dcArr.Count >= 4 && dcArr[3].Type != JTokenType.Null) rot = (double)dcArr[3];
                    }
                    else
                    {
                        throw new ArgumentException("draw_layered DC item must be { pts, offset?, total?, rot? } or [pts, offset?, total?, rot?].");
                    }

                    if (ptsArr == null || ptsArr.Count < 2)
                        throw new ArgumentException("draw_layered DC requires at least 2 points.");

                    var pts = new List<Point3d>(ptsArr.Count);
                    for (int i = 0; i < ptsArr.Count; i++)
                        pts.Add(CadDraftingKit.ReadPoint3d(ptsArr[i], "DC[" + i + "]"));

                    List<string> dh = CadDraftingKit.AddDimChain(ms, tr, db, pts, offset, includeTotal, rot, layer, dimStyleId);
                    createdHandles.AddRange(dh);
                    IncrementCount(byLayer, layer, dh.Count);
                    IncrementCount(byKind, "dim_chain", dh.Count);
                }
            }

            // DA: [[x1, y1, x2, y2, dx, dy, override?], ...]
            if (lSpec["DA"] is JArray alignedDims)
            {
                foreach (JToken tok in alignedDims)
                {
                    if (!(tok is JArray a) || a.Count < 6)
                        throw new ArgumentException("draw_layered DA item must be [x1, y1, x2, y2, dimX, dimY, override?].");
                    string over = a.Count >= 7 ? (string)a[6] : null;
                    createdHandles.Add(CadDraftingKit.AddAlignedDim(
                        ms, tr, db,
                        new Point3d((double)a[0], (double)a[1], 0),
                        new Point3d((double)a[2], (double)a[3], 0),
                        new Point3d((double)a[4], (double)a[5], 0),
                        layer, dimStyleId, over));
                    IncrementCount(byLayer, layer, 1);
                    IncrementCount(byKind, "dim_aligned", 1);
                }
            }

            // B: [[block_name, x, y, rot_deg?, scale?, {attrs}?], ...]
            if (lSpec["B"] is JArray blocks)
            {
                foreach (JToken tok in blocks)
                {
                    if (!(tok is JArray a) || a.Count < 3)
                        throw new ArgumentException("draw_layered B item must be [block_name, x, y, rot_deg?, scale?, attributes?].");
                    string bName = (string)a[0];
                    double x = (double)a[1];
                    double y = (double)a[2];
                    double rot = a.Count >= 4 && a[3].Type != JTokenType.Null ? (double)a[3] : 0.0;
                    double sc = a.Count >= 5 && a[4].Type != JTokenType.Null ? (double)a[4] : 1.0;
                    JObject attrs = a.Count >= 6 ? a[5] as JObject : null;
                    createdHandles.Add(CadDraftingKit.AddBlockInsert(
                        bt, ms, tr, db, bName, new Point3d(x, y, 0), rot, sc, sc, sc, layer, null, attrs));
                    IncrementCount(byLayer, layer, 1);
                    IncrementCount(byKind, "insert_block", 1);
                }
            }
        }

        private static JObject BuildDraftCommitResult(
            Database db,
            string op,
            List<string> createdHandles,
            Dictionary<string, int> byLayer,
            Dictionary<string, int> byKind,
            bool? returnHandlesArg,
            int defaultReturnThreshold)
        {
            JArray verified = CadDraftingKit.VerifyHandles(db, createdHandles);
            bool includeHandles = returnHandlesArg ?? (createdHandles.Count <= defaultReturnThreshold);

            var byLayerObj = new JObject();
            foreach (var kv in byLayer) byLayerObj[kv.Key] = kv.Value;
            var byKindObj = new JObject();
            foreach (var kv in byKind) byKindObj[kv.Key] = kv.Value;

            var result = new JObject
            {
                ["operation"] = op,
                ["created_count"] = createdHandles.Count,
                ["verified_count"] = verified.Count,
                ["by_layer"] = byLayerObj,
                ["by_kind"] = byKindObj,
                ["verification_state"] = verified.Count == createdHandles.Count ? "verified" : "partial"
            };

            JArray bbox = CadDraftingKit.ComputeHandlesBbox(db, createdHandles);
            if (bbox != null) result["bbox"] = bbox;

            if (includeHandles)
            {
                result["handles"] = verified;
            }
            else
            {
                result["handles_omitted"] = true;
                result["sample_handles"] = new JArray(verified.Count > 0 ? verified[0] : "", verified.Count > 1 ? verified[verified.Count - 1] : "");
            }

            return result;
        }

        private static void IncrementCount(Dictionary<string, int> dict, string key, int delta)
        {
            if (delta <= 0) return;
            dict.TryGetValue(key, out int cur);
            dict[key] = cur + delta;
        }

        private static bool IsNumericToken(JToken tok)
            => tok != null && (tok.Type == JTokenType.Integer || tok.Type == JTokenType.Float);

        private static void ValidateBatchItem(JObject item, int idx)
        {
            string prefix = $"draw_batch items[{idx}]";
            string kind = ((string)item["kind"] ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(kind))
                throw new ArgumentException($"{prefix} requires 'kind'.");

            switch (kind)
            {
                case "line":
                    CadDraftingKit.ReadPoint3d(item["start"], $"{prefix}.start");
                    CadDraftingKit.ReadPoint3d(item["end"], $"{prefix}.end");
                    return;
                case "rectangle":
                    CadDraftingKit.ReadPoint3d(item["origin"], $"{prefix}.origin");
                    if (((double?)item["width"] ?? 0) <= 0 || ((double?)item["height"] ?? 0) <= 0)
                        throw new ArgumentException($"{prefix} (rectangle) requires positive 'width' and 'height'.");
                    return;
                case "polyline":
                {
                    var pts = item["points"] as JArray;
                    if (pts == null || pts.Count < 2)
                        throw new ArgumentException($"{prefix} (polyline) requires 'points' with at least 2 points.");
                    for (int i = 0; i < pts.Count; i++) CadDraftingKit.ReadPoint3d(pts[i], $"{prefix}.points[{i}]");
                    return;
                }
                case "circle":
                    CadDraftingKit.ReadPoint3d(item["center"], $"{prefix}.center");
                    if (((double?)item["radius"] ?? 0) <= 0)
                        throw new ArgumentException($"{prefix} (circle) requires positive 'radius'.");
                    return;
                case "arc":
                    CadDraftingKit.ReadPoint3d(item["center"], $"{prefix}.center");
                    if (((double?)item["radius"] ?? 0) <= 0)
                        throw new ArgumentException($"{prefix} (arc) requires positive 'radius'.");
                    return;
                case "hatch":
                {
                    var b = item["boundary"] as JArray;
                    if (b == null || b.Count < 3)
                        throw new ArgumentException($"{prefix} (hatch) requires 'boundary' with at least 3 points.");
                    for (int i = 0; i < b.Count; i++) CadDraftingKit.ReadPoint3d(b[i], $"{prefix}.boundary[{i}]");
                    return;
                }
                case "mtext":
                    CadDraftingKit.ReadPoint3d(item["position"], $"{prefix}.position");
                    if (item["text"] == null || item["text"].Type != JTokenType.String)
                        throw new ArgumentException($"{prefix} (mtext) requires string 'text'.");
                    return;
                case "callout":
                    CadDraftingKit.ReadPoint3d(item["arrow"], $"{prefix}.arrow");
                    CadDraftingKit.ReadPoint3d(item["landing"], $"{prefix}.landing");
                    return;
                case "dim_linear":
                case "dim_aligned":
                    CadDraftingKit.ReadPoint3d(item["start"], $"{prefix}.start");
                    CadDraftingKit.ReadPoint3d(item["end"], $"{prefix}.end");
                    CadDraftingKit.ReadPoint3d(item["dim_line_point"], $"{prefix}.dim_line_point");
                    return;
                case "dim_radial":
                    CadDraftingKit.ReadPoint3d(item["center"], $"{prefix}.center");
                    CadDraftingKit.ReadPoint3d(item["chord_point"], $"{prefix}.chord_point");
                    return;
                case "dim_chain":
                {
                    var pts = item["points"] as JArray;
                    if (pts == null || pts.Count < 2)
                        throw new ArgumentException($"{prefix} (dim_chain) requires 'points' with at least 2 points.");
                    for (int i = 0; i < pts.Count; i++) CadDraftingKit.ReadPoint3d(pts[i], $"{prefix}.points[{i}]");
                    return;
                }
                case "insert_block":
                    if (string.IsNullOrWhiteSpace((string)item["block_name"]))
                        throw new ArgumentException($"{prefix} (insert_block) requires 'block_name'.");
                    CadDraftingKit.ReadPoint3d(item["position"], $"{prefix}.position");
                    return;
                case "table":
                    CadDraftingKit.ReadPoint3d(item["position"], $"{prefix}.position");
                    return;
                default:
                    throw new ArgumentException($"{prefix} has unsupported kind '{kind}'.");
            }
        }

        private static void ValidateCompactLayerBucket(string layerName, JObject lSpec)
        {
            string pfx = $"draw_layered layer '{layerName}'";

            if (lSpec["L"] is JArray lines)
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    if (!(lines[i] is JArray a) || a.Count < 4 || !IsNumericToken(a[0]) || !IsNumericToken(a[1]) || !IsNumericToken(a[2]) || !IsNumericToken(a[3]))
                        throw new ArgumentException($"{pfx}.L[{i}] must be [x1, y1, x2, y2] with 4 numbers.");
                }
            }
            if (lSpec["R"] is JArray rects)
            {
                for (int i = 0; i < rects.Count; i++)
                {
                    if (!(rects[i] is JArray a) || a.Count < 4 || !IsNumericToken(a[0]) || !IsNumericToken(a[1]) || !IsNumericToken(a[2]) || !IsNumericToken(a[3]))
                        throw new ArgumentException($"{pfx}.R[{i}] must be [x, y, width, height, constant_width?].");
                    if ((double)a[2] <= 0 || (double)a[3] <= 0)
                        throw new ArgumentException($"{pfx}.R[{i}] requires positive width and height.");
                }
            }
            if (lSpec["P"] is JArray plines)
            {
                for (int i = 0; i < plines.Count; i++)
                {
                    JArray pts = plines[i] is JArray raw ? raw : (plines[i] as JObject)?["pts"] as JArray ?? (plines[i] as JObject)?["points"] as JArray;
                    if (pts == null || pts.Count < 2)
                        throw new ArgumentException($"{pfx}.P[{i}] requires at least 2 points.");
                    for (int j = 0; j < pts.Count; j++) CadDraftingKit.ReadPoint3d(pts[j], $"{pfx}.P[{i}][{j}]");
                }
            }
            if (lSpec["C"] is JArray circles)
            {
                for (int i = 0; i < circles.Count; i++)
                {
                    if (!(circles[i] is JArray a) || a.Count < 3 || !IsNumericToken(a[0]) || !IsNumericToken(a[1]) || !IsNumericToken(a[2]) || (double)a[2] <= 0)
                        throw new ArgumentException($"{pfx}.C[{i}] must be [cx, cy, positive_radius].");
                }
            }
            if (lSpec["A"] is JArray arcs)
            {
                for (int i = 0; i < arcs.Count; i++)
                {
                    if (!(arcs[i] is JArray a) || a.Count < 5 || !IsNumericToken(a[0]) || !IsNumericToken(a[1]) || !IsNumericToken(a[2]) || !IsNumericToken(a[3]) || !IsNumericToken(a[4]) || (double)a[2] <= 0)
                        throw new ArgumentException($"{pfx}.A[{i}] must be [cx, cy, positive_radius, start_deg, end_deg].");
                }
            }
            if (lSpec["H"] is JArray hatches)
            {
                for (int i = 0; i < hatches.Count; i++)
                {
                    JArray pts = hatches[i] is JArray raw ? raw : (hatches[i] as JObject)?["pts"] as JArray ?? (hatches[i] as JObject)?["boundary"] as JArray;
                    if (pts == null || pts.Count < 3)
                        throw new ArgumentException($"{pfx}.H[{i}] requires at least 3 boundary points.");
                    for (int j = 0; j < pts.Count; j++) CadDraftingKit.ReadPoint3d(pts[j], $"{pfx}.H[{i}][{j}]");
                }
            }
            if (lSpec["T"] is JArray texts)
            {
                for (int i = 0; i < texts.Count; i++)
                {
                    if (!(texts[i] is JArray a) || a.Count < 3 || !IsNumericToken(a[0]) || !IsNumericToken(a[1]))
                        throw new ArgumentException($"{pfx}.T[{i}] must be [x, y, text, height?, align?, rot_deg?, width?].");
                    if (a[2].Type != JTokenType.String)
                        throw new ArgumentException($"{pfx}.T[{i}][2] must be the text string (expected order: [x, y, text, height?, align?, rot_deg?, width?]).");
                    if (a.Count >= 4 && a[3].Type != JTokenType.Null && (!IsNumericToken(a[3]) || (double)a[3] <= 0))
                        throw new ArgumentException($"{pfx}.T[{i}][3] (height) must be a positive number.");
                    if (a.Count >= 5 && a[4].Type != JTokenType.Null && a[4].Type != JTokenType.String)
                        throw new ArgumentException($"{pfx}.T[{i}][4] (align) must be a string (e.g. 'tl', 'mc', 'middle_center').");
                    if (a.Count >= 6 && a[5].Type != JTokenType.Null && !IsNumericToken(a[5]))
                        throw new ArgumentException($"{pfx}.T[{i}][5] (rot_deg) must be a number.");
                    if (a.Count >= 7 && a[6].Type != JTokenType.Null && !IsNumericToken(a[6]))
                        throw new ArgumentException($"{pfx}.T[{i}][6] (width) must be a number.");
                }
            }
            if (lSpec["DC"] is JArray dimChains)
            {
                for (int i = 0; i < dimChains.Count; i++)
                {
                    JArray pts = null;
                    if (dimChains[i] is JObject dco) pts = (dco["pts"] ?? dco["points"]) as JArray;
                    else if (dimChains[i] is JArray dca && dca.Count >= 1) pts = dca[0] as JArray;
                    if (pts == null || pts.Count < 2)
                        throw new ArgumentException($"{pfx}.DC[{i}] requires at least 2 points.");
                    for (int j = 0; j < pts.Count; j++) CadDraftingKit.ReadPoint3d(pts[j], $"{pfx}.DC[{i}][{j}]");
                }
            }
            if (lSpec["DA"] is JArray alignedDims)
            {
                for (int i = 0; i < alignedDims.Count; i++)
                {
                    if (!(alignedDims[i] is JArray a) || a.Count < 6 || !IsNumericToken(a[0]) || !IsNumericToken(a[1]) || !IsNumericToken(a[2]) || !IsNumericToken(a[3]) || !IsNumericToken(a[4]) || !IsNumericToken(a[5]))
                        throw new ArgumentException($"{pfx}.DA[{i}] must be [x1, y1, x2, y2, dimX, dimY, override?].");
                }
            }
            if (lSpec["B"] is JArray blocks)
            {
                for (int i = 0; i < blocks.Count; i++)
                {
                    if (!(blocks[i] is JArray a) || a.Count < 3 || a[0].Type != JTokenType.String || !IsNumericToken(a[1]) || !IsNumericToken(a[2]))
                        throw new ArgumentException($"{pfx}.B[{i}] must be [block_name, x, y, rot_deg?, scale?, attributes?].");
                }
            }
        }

        private static List<string> ReadStringList(JArray arr)
        {
            var list = new List<string>();
            if (arr == null) return list;
            foreach (JToken tok in arr) list.Add(tok?.ToString() ?? "");
            return list;
        }
    }
}
