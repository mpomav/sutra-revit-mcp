using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// AutoCAD / Civil 3D block library, parametric block generator, external DWG block importer,
    /// compact batch inserter (with auto_import from library), block replacer, and block schedule tool.
    /// Follows Sutra's dry_run=true default -> confirmation_token -> commit -> post-commit re-read.
    /// </summary>
    internal static class CadBlocksCommand
    {
        public static JObject Execute(JObject args)
        {
            args = args ?? new JObject();
            string op = ((string)args["operation"] ?? "list_library").Trim().ToLowerInvariant();

            if (op == "list_library")
            {
                Document readDoc = CadDraftingKit.RequireActiveDocument(args, true, out string readTitle);
                return ListLibrary(readDoc, readTitle, args);
            }

            if (op == "schedule" && !((bool?)args["insert_table"] ?? false))
            {
                Document readDoc = CadDraftingKit.RequireActiveDocument(args, true, out string readTitle);
                return BuildSchedule(readDoc, readTitle, args, insertTable: false);
            }

            bool dryRun = (bool?)args["dry_run"] ?? true;
            Document doc = CadDraftingKit.RequireActiveDocument(args, dryRun, out string activeTitle);
            string fingerprint = CadConfirmationStore.ComputeFingerprint("cad_blocks", doc.Name, args);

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

        private static JObject ListLibrary(Document doc, string activeTitle, JObject args)
        {
            string source = ((string)args["source"] ?? "all").Trim().ToLowerInvariant();
            string query = ((string)args["query"] ?? (string)args["name_filter"] ?? "").Trim();
            string category = ((string)args["category"] ?? "").Trim();
            int limit = Math.Max(1, Math.Min(500, (int?)args["limit"] ?? 100));
            var extraPaths = ReadStringArray(args["library_paths"] as JArray);

            var inDrawing = new JArray();
            if (source == "all" || source == "drawing")
            {
                using (doc.LockDocument())
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                    foreach (ObjectId btrId in bt)
                    {
                        if (inDrawing.Count >= limit) break;
                        var btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                        if (btr.IsLayout || btr.IsAnonymous || btr.IsFromExternalReference) continue;
                        if (!string.IsNullOrEmpty(query) &&
                            btr.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
                            !CadDraftingKit.WildcardMatch(btr.Name, query))
                            continue;

                        var attTags = new JArray();
                        int entityCount = 0;
                        foreach (ObjectId entId in btr)
                        {
                            entityCount++;
                            if (tr.GetObject(entId, OpenMode.ForRead) is AttributeDefinition ad && !ad.Constant)
                                attTags.Add(ad.Tag);
                        }

                        inDrawing.Add(new JObject
                        {
                            ["name"] = btr.Name,
                            ["entity_count"] = entityCount,
                            ["attribute_tags"] = attTags
                        });
                    }
                    tr.Commit();
                }
            }

            JArray inLibrary = (source == "all" || source == "library")
                ? CadBlockLibraryStore.ListLibraryEntries(extraPaths, query, category, limit)
                : new JArray();

            return new JObject
            {
                ["operation"] = "list_library",
                ["active_document"] = activeTitle,
                ["library_root"] = CadBlockLibraryStore.LibraryRoot(),
                ["in_drawing_count"] = inDrawing.Count,
                ["in_drawing"] = inDrawing,
                ["in_library_count"] = inLibrary.Count,
                ["in_library"] = inLibrary
            };
        }

        private static JObject Preview(Document doc, string op, JObject args)
        {
            switch (op)
            {
                case "define_block":
                {
                    string name = ((string)args["block_name"] ?? "").Trim();
                    if (string.IsNullOrEmpty(name))
                        throw new ArgumentException("define_block requires a non-empty 'block_name'.");
                    int prims = CountRecipePrimitives(args);
                    int attrs = (args["attributes"] as JArray)?.Count ?? 0;
                    if (prims + attrs == 0)
                        throw new ArgumentException("define_block requires at least one primitive array (L, R, P, C, A, H, T) or 'attributes'.");

                    return new JObject
                    {
                        ["operation"] = op,
                        ["block_name"] = name,
                        ["would_create_primitives"] = prims,
                        ["would_create_attributes"] = attrs,
                        ["save_to_library"] = (bool?)args["save_to_library"] ?? false,
                        ["overwrite"] = (bool?)args["overwrite"] ?? false
                    };
                }

                case "import_from_dwg":
                {
                    var extraPaths = ReadStringArray(args["library_paths"] as JArray);
                    string dwgPath = ResolveDwgPath(args, extraPaths, out string targetName, out string sourceBlockName);
                    if (string.IsNullOrEmpty(dwgPath) || !File.Exists(dwgPath))
                        throw new FileNotFoundException("External DWG block file not found: " + (dwgPath ?? "(empty)"));

                    return new JObject
                    {
                        ["operation"] = op,
                        ["dwg_path"] = dwgPath,
                        ["block_name"] = targetName,
                        ["source_block_name"] = sourceBlockName ?? "",
                        ["overwrite"] = (bool?)args["overwrite"] ?? false,
                        ["normalize_layer_0"] = (bool?)args["normalize_layer_0"] ?? true
                    };
                }

                case "insert_batch":
                {
                    var placements = args["placements"] as JArray;
                    if (placements == null || placements.Count == 0)
                        throw new ArgumentException("insert_batch requires a non-empty 'placements' array.");

                    string defaultBlock = ((string)args["block_name"] ?? "").Trim();
                    var byBlock = new JObject();
                    foreach (JToken tok in placements)
                    {
                        string bn = tok is JObject po
                            ? ((string)(po["block"] ?? po["block_name"]) ?? defaultBlock).Trim()
                            : defaultBlock;
                        if (string.IsNullOrEmpty(bn))
                            throw new ArgumentException("Each placement requires 'block' or top-level 'block_name'.");
                        byBlock[bn] = ((int?)byBlock[bn] ?? 0) + 1;
                    }

                    return new JObject
                    {
                        ["operation"] = op,
                        ["would_insert_count"] = placements.Count,
                        ["by_block"] = byBlock,
                        ["auto_import"] = (bool?)args["auto_import"] ?? true
                    };
                }

                case "replace_block":
                {
                    string src = ((string)args["source_block"] ?? "").Trim();
                    string dst = ((string)args["target_block"] ?? "").Trim();
                    if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst))
                        throw new ArgumentException("replace_block requires both 'source_block' and 'target_block'.");

                    int matchCount = CountMatchingBlockRefs(doc, src, (string)args["layer_filter"], args["handles"] as JArray);
                    return new JObject
                    {
                        ["operation"] = op,
                        ["source_block"] = src,
                        ["target_block"] = dst,
                        ["would_replace_count"] = matchCount,
                        ["auto_import"] = (bool?)args["auto_import"] ?? true
                    };
                }

                case "schedule":
                {
                    JObject summary = BuildSchedule(doc, Path.GetFileName(doc.Name), args, insertTable: false);
                    summary["would_insert_table"] = true;
                    return summary;
                }

                default:
                    throw new ArgumentException("Unsupported cad_blocks operation '" + op + "'.");
            }
        }

        private static JObject CommitAndVerify(Document doc, string op, JObject args)
        {
            switch (op)
            {
                case "define_block":
                    return CommitDefineBlock(doc, args);
                case "import_from_dwg":
                    return CommitImportFromDwg(doc, args);
                case "insert_batch":
                    return CommitInsertBatch(doc, args);
                case "replace_block":
                    return CommitReplaceBlock(doc, args);
                case "schedule":
                    return BuildSchedule(doc, Path.GetFileName(doc.Name), args, insertTable: true);
                default:
                    throw new ArgumentException("Unsupported cad_blocks operation '" + op + "'.");
            }
        }

        private static JObject CommitDefineBlock(Document doc, JObject args)
        {
            Database db = doc.Database;
            string blockName = ((string)args["block_name"] ?? "").Trim();
            bool overwrite = (bool?)args["overwrite"] ?? false;
            bool normalizeLayer0 = (bool?)args["normalize_layer_0"] ?? true;
            bool saveToLibrary = (bool?)args["save_to_library"] ?? false;
            int createdCount = 0;

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    createdCount = DefineBlockInTransaction(db, tr, blockName, args, overwrite, normalizeLayer0);
                    tr.Commit();
                }

                string savedPath = null;
                if (saveToLibrary)
                {
                    var recipe = BuildRecipeDocument(blockName, args);
                    savedPath = CadBlockLibraryStore.SaveRecipe(blockName, recipe);
                }

                // Post-commit re-read verification
                bool verified = false;
                int verifiedEntities = 0;
                using (Transaction vtr = db.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)vtr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    if (bt.Has(blockName))
                    {
                        verified = true;
                        var btr = (BlockTableRecord)vtr.GetObject(bt[blockName], OpenMode.ForRead);
                        foreach (ObjectId _ in btr) verifiedEntities++;
                    }
                    vtr.Commit();
                }

                var result = new JObject
                {
                    ["operation"] = "define_block",
                    ["block_name"] = blockName,
                    ["created_entities"] = createdCount,
                    ["verified_entities"] = verifiedEntities,
                    ["verification_state"] = verified ? "verified" : "partial"
                };
                if (!string.IsNullOrEmpty(savedPath)) result["saved_recipe_path"] = savedPath;
                return result;
            }
        }

        private static JObject CommitImportFromDwg(Document doc, JObject args)
        {
            Database db = doc.Database;
            var extraPaths = ReadStringArray(args["library_paths"] as JArray);
            string dwgPath = ResolveDwgPath(args, extraPaths, out string targetName, out string sourceBlockName);
            if (string.IsNullOrEmpty(dwgPath) || !File.Exists(dwgPath))
                throw new FileNotFoundException("External DWG block file not found: " + (dwgPath ?? "(empty)"));

            bool overwrite = (bool?)args["overwrite"] ?? false;
            bool normalizeLayer0 = (bool?)args["normalize_layer_0"] ?? true;
            bool alreadyExisted = false;

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    if (bt.Has(targetName) && !overwrite)
                    {
                        alreadyExisted = true;
                        tr.Commit();
                    }
                    else
                    {
                        tr.Commit();
                        ImportBlockFromExternalDwg(db, dwgPath, targetName, sourceBlockName, overwrite, normalizeLayer0);
                    }
                }

                // Post-commit re-read verification
                bool verified = false;
                int entityCount = 0;
                using (Transaction vtr = db.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)vtr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    if (bt.Has(targetName))
                    {
                        verified = true;
                        var btr = (BlockTableRecord)vtr.GetObject(bt[targetName], OpenMode.ForRead);
                        foreach (ObjectId _ in btr) entityCount++;
                    }
                    vtr.Commit();
                }

                return new JObject
                {
                    ["operation"] = "import_from_dwg",
                    ["block_name"] = targetName,
                    ["dwg_path"] = dwgPath,
                    ["already_existed"] = alreadyExisted,
                    ["verified_entities"] = entityCount,
                    ["verification_state"] = verified ? "verified" : "partial"
                };
            }
        }

        private static JObject CommitInsertBatch(Document doc, JObject args)
        {
            Database db = doc.Database;
            var placements = args["placements"] as JArray ?? new JArray();
            string defaultBlock = ((string)args["block_name"] ?? "").Trim();
            string defaultLayer = ((string)args["default_layer"] ?? "").Trim();
            bool autoImport = (bool?)args["auto_import"] ?? true;
            bool normalizeLayer0 = (bool?)args["normalize_layer_0"] ?? true;
            var extraPaths = ReadStringArray(args["library_paths"] as JArray);

            var autoImported = new List<string>();
            var createdHandles = new List<string>();
            var byBlock = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var byLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // Collect all distinct block names needed
            var neededBlocks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JToken tok in placements)
            {
                string bn = tok is JObject po
                    ? ((string)(po["block"] ?? po["block_name"]) ?? defaultBlock).Trim()
                    : defaultBlock;
                if (!string.IsNullOrEmpty(bn)) neededBlocks.Add(bn);
            }

            using (doc.LockDocument())
            {
                // Auto-import missing blocks from library (DWG imports run outside main transaction cleanly)
                if (autoImport)
                {
                    var missing = new List<string>();
                    using (Transaction checkTr = db.TransactionManager.StartTransaction())
                    {
                        var bt = (BlockTable)checkTr.GetObject(db.BlockTableId, OpenMode.ForRead);
                        foreach (string bn in neededBlocks)
                        {
                            if (!bt.Has(bn)) missing.Add(bn);
                        }
                        checkTr.Commit();
                    }

                    foreach (string bn in missing)
                    {
                        if (TryAutoLoadBlock(db, bn, extraPaths, normalizeLayer0))
                            autoImported.Add(bn);
                    }
                }

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    if (!string.IsNullOrEmpty(defaultLayer) && args["layer_def"] is JObject lDef)
                    {
                        CadDraftingKit.EnsureLayer(
                            db, tr, defaultLayer,
                            (short?)(int?)(lDef["color_aci"] ?? lDef["color"]),
                            (string)(lDef["linetype"] ?? lDef["lt"]),
                            (double?)(lDef["lineweight_mm"] ?? lDef["lw"]),
                            (string)(lDef["description"] ?? lDef["desc"]),
                            (bool?)(lDef["is_plottable"] ?? lDef["plot"]));
                    }

                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    foreach (JToken tok in placements)
                    {
                        string bn;
                        Point3d pos;
                        double rot = 0.0, sx = 1.0, sy = 1.0, sz = 1.0;
                        string layer = defaultLayer;
                        JObject attrs = null;

                        if (tok is JObject po)
                        {
                            bn = ((string)(po["block"] ?? po["block_name"]) ?? defaultBlock).Trim();
                            pos = CadDraftingKit.ReadPoint3d(po["pos"] ?? po["position"], "pos");
                            rot = (double?)(po["rot"] ?? po["rotation_deg"]) ?? 0.0;
                            double sc = (double?)po["scale"] ?? 1.0;
                            sx = (double?)po["scale_x"] ?? sc;
                            sy = (double?)po["scale_y"] ?? sc;
                            sz = (double?)po["scale_z"] ?? sc;
                            string itemLayer = ((string)po["layer"] ?? "").Trim();
                            if (!string.IsNullOrEmpty(itemLayer)) layer = itemLayer;
                            attrs = (po["attrs"] ?? po["attributes"]) as JObject;
                        }
                        else if (tok is JArray arr && arr.Count >= 2)
                        {
                            bn = defaultBlock;
                            pos = new Point3d((double)arr[0], (double)arr[1], 0.0);
                            if (arr.Count >= 3 && arr[2].Type != JTokenType.Null) rot = (double)arr[2];
                            if (arr.Count >= 4 && arr[3].Type != JTokenType.Null)
                            {
                                double sc = (double)arr[3];
                                sx = sy = sz = sc;
                            }
                            if (arr.Count >= 5 && arr[4].Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)arr[4]))
                                layer = ((string)arr[4]).Trim();
                            if (arr.Count >= 6) attrs = arr[5] as JObject;
                        }
                        else
                        {
                            throw new ArgumentException("Each placement must be an object { block?, pos, rot?, scale?, layer?, attrs? } or tuple [x, y, rot?, scale?, layer?, attrs?].");
                        }

                        string handle = CadDraftingKit.AddBlockInsert(bt, ms, tr, db, bn, pos, rot, sx, sy, sz, layer, null, attrs);
                        createdHandles.Add(handle);
                        IncrementCount(byBlock, bn);
                        IncrementCount(byLayer, string.IsNullOrEmpty(layer) ? "(current)" : layer);
                    }

                    tr.Commit();
                }

                JArray verified = CadDraftingKit.VerifyHandles(db, createdHandles);
                bool returnHandles = (bool?)args["return_handles"] ?? (createdHandles.Count <= 20);

                var res = new JObject
                {
                    ["operation"] = "insert_batch",
                    ["inserted_count"] = createdHandles.Count,
                    ["verified_count"] = verified.Count,
                    ["auto_imported_blocks"] = new JArray(autoImported),
                    ["by_block"] = DictToJObject(byBlock),
                    ["by_layer"] = DictToJObject(byLayer),
                    ["verification_state"] = verified.Count == createdHandles.Count ? "verified" : "partial"
                };

                JArray bbox = CadDraftingKit.ComputeHandlesBbox(db, createdHandles);
                if (bbox != null) res["bbox"] = bbox;
                if (returnHandles) res["handles"] = verified;
                else res["handles_omitted"] = true;
                return res;
            }
        }

        private static JObject CommitReplaceBlock(Document doc, JObject args)
        {
            Database db = doc.Database;
            string src = ((string)args["source_block"] ?? "").Trim();
            string dst = ((string)args["target_block"] ?? "").Trim();
            string layerFilter = ((string)args["layer_filter"] ?? "").Trim();
            bool autoImport = (bool?)args["auto_import"] ?? true;
            bool preserveAttrs = (bool?)args["preserve_attributes"] ?? true;
            bool normalizeLayer0 = (bool?)args["normalize_layer_0"] ?? true;
            var extraPaths = ReadStringArray(args["library_paths"] as JArray);

            var handleFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (args["handles"] is JArray hArr)
            {
                foreach (JToken t in hArr)
                {
                    string h = (t?.ToString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(h)) handleFilter.Add(h);
                }
            }

            var replacedHandles = new List<string>();
            bool wasAutoImported = false;

            using (doc.LockDocument())
            {
                bool hasTarget;
                using (Transaction checkTr = db.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)checkTr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    hasTarget = bt.Has(dst);
                    checkTr.Commit();
                }

                if (!hasTarget && autoImport)
                    wasAutoImported = TryAutoLoadBlock(db, dst, extraPaths, normalizeLayer0);

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    if (!bt.Has(dst))
                        throw new ArgumentException("Target block '" + dst + "' was not found in the active drawing or library.");

                    ObjectId targetBtrId = bt[dst];
                    var targetBtr = (BlockTableRecord)tr.GetObject(targetBtrId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                    foreach (ObjectId entId in ms)
                    {
                        if (!(tr.GetObject(entId, OpenMode.ForRead) is BlockReference br) || br.IsErased) continue;
                        if (handleFilter.Count > 0 && !handleFilter.Contains(br.Handle.ToString())) continue;
                        if (!string.IsNullOrEmpty(layerFilter) && !CadDraftingKit.WildcardMatch(br.Layer, layerFilter)) continue;

                        string effName = GetEffectiveBlockName(br, tr);
                        if (!string.Equals(effName, src, StringComparison.OrdinalIgnoreCase)) continue;

                        // Save existing attribute values by tag
                        var oldAttrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (preserveAttrs && br.AttributeCollection.Count > 0)
                        {
                            foreach (ObjectId attId in br.AttributeCollection)
                            {
                                if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference ar && !ar.IsErased)
                                    oldAttrs[ar.Tag] = ar.TextString;
                            }
                        }

                        br.UpgradeOpen();
                        // Erase old attribute references before swapping definition
                        if (br.AttributeCollection.Count > 0)
                        {
                            foreach (ObjectId attId in br.AttributeCollection)
                            {
                                if (tr.GetObject(attId, OpenMode.ForWrite) is AttributeReference ar && !ar.IsErased)
                                    ar.Erase(true);
                            }
                        }

                        br.BlockTableRecord = targetBtrId;

                        if (targetBtr.HasAttributeDefinitions)
                        {
                            foreach (ObjectId id in targetBtr)
                            {
                                if (tr.GetObject(id, OpenMode.ForRead) is AttributeDefinition ad && !ad.Constant)
                                {
                                    var ar = new AttributeReference();
                                    ar.SetAttributeFromBlock(ad, br.BlockTransform);
                                    ar.Position = ad.Position.TransformBy(br.BlockTransform);
                                    if (preserveAttrs && oldAttrs.TryGetValue(ad.Tag, out string oldVal))
                                        ar.TextString = oldVal;
                                    br.AttributeCollection.AppendAttribute(ar);
                                    tr.AddNewlyCreatedDBObject(ar, true);
                                }
                            }
                        }

                        replacedHandles.Add(br.Handle.ToString());
                    }

                    tr.Commit();
                }

                JArray verified = CadDraftingKit.VerifyHandles(db, replacedHandles);
                return new JObject
                {
                    ["operation"] = "replace_block",
                    ["source_block"] = src,
                    ["target_block"] = dst,
                    ["auto_imported_target"] = wasAutoImported,
                    ["replaced_count"] = replacedHandles.Count,
                    ["verified_count"] = verified.Count,
                    ["verification_state"] = verified.Count == replacedHandles.Count ? "verified" : "partial"
                };
            }
        }

        private static JObject BuildSchedule(Document doc, string activeTitle, JObject args, bool insertTable)
        {
            Database db = doc.Database;
            string space = ((string)args["space"] ?? "model").Trim().ToLowerInvariant();
            string nameFilter = ((string)args["name_filter"] ?? "").Trim();
            string layerFilter = ((string)args["layer_filter"] ?? "").Trim();
            var attrTags = ReadStringArray(args["attribute_tags"] as JArray);

            var counts = new Dictionary<string, (string Block, string Layer, Dictionary<string, string> SampleAttrs, int Count)>(StringComparer.OrdinalIgnoreCase);
            int totalInstances = 0;

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    ObjectId msId = bt[BlockTableRecord.ModelSpace];

                    foreach (ObjectId btrId in bt)
                    {
                        var btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                        if (!btr.IsLayout || btr.IsFromExternalReference) continue;
                        bool isModel = btrId == msId;
                        if (space == "model" && !isModel) continue;
                        if (space == "paper" && isModel) continue;

                        foreach (ObjectId entId in btr)
                        {
                            if (!(tr.GetObject(entId, OpenMode.ForRead) is BlockReference br) || br.IsErased) continue;
                            string bName = GetEffectiveBlockName(br, tr);
                            if (bName.StartsWith("*", StringComparison.Ordinal)) continue;
                            if (!string.IsNullOrEmpty(nameFilter) && !CadDraftingKit.WildcardMatch(bName, nameFilter)) continue;
                            if (!string.IsNullOrEmpty(layerFilter) && !CadDraftingKit.WildcardMatch(br.Layer, layerFilter)) continue;

                            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            if (attrTags.Count > 0 && br.AttributeCollection.Count > 0)
                            {
                                foreach (ObjectId attId in br.AttributeCollection)
                                {
                                    if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference ar && !ar.IsErased)
                                        attrs[ar.Tag] = ar.TextString ?? "";
                                }
                            }

                            string key = bName + "|" + br.Layer;
                            if (attrTags.Count > 0)
                            {
                                foreach (string t in attrTags)
                                {
                                    attrs.TryGetValue(t, out string v);
                                    key += "|" + (v ?? "");
                                }
                            }

                            if (counts.TryGetValue(key, out var cur))
                                counts[key] = (cur.Block, cur.Layer, cur.SampleAttrs, cur.Count + 1);
                            else
                                counts[key] = (bName, br.Layer, attrs, 1);
                            totalInstances++;
                        }
                    }

                    string tableHandle = null;
                    var ordered = counts.Values
                        .OrderBy(x => x.Block, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(x => x.Layer, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (insertTable)
                    {
                        var ms = (BlockTableRecord)tr.GetObject(msId, OpenMode.ForWrite);
                        Point3d tblPos = CadDraftingKit.ReadPoint3dOrDefault(args["table_position"], new Point3d(0, 0, 0));
                        string tblTitle = ((string)args["table_title"] ?? "CUADRO DE BLOQUES").Trim();
                        string tblLayer = ((string)args["table_layer"] ?? "").Trim();
                        double th = (double?)args["text_height"] ?? 0.2;

                        var headers = new List<string> { "BLOQUE", "CAPA" };
                        headers.AddRange(attrTags);
                        headers.Add("CANT.");

                        var rows = new List<IList<string>>();
                        foreach (var item in ordered)
                        {
                            var r = new List<string> { item.Block, item.Layer };
                            foreach (string t in attrTags)
                            {
                                item.SampleAttrs.TryGetValue(t, out string v);
                                r.Add(v ?? "");
                            }
                            r.Add(item.Count.ToString());
                            rows.Add(r);
                        }

                        tableHandle = CadDraftingKit.AddTable(ms, tr, db, tblPos, tblTitle, headers, rows, null, th, tblLayer);
                    }

                    tr.Commit();

                    var itemsArr = new JArray();
                    foreach (var item in ordered)
                    {
                        var o = new JObject
                        {
                            ["block"] = item.Block,
                            ["layer"] = item.Layer,
                            ["count"] = item.Count
                        };
                        if (attrTags.Count > 0)
                        {
                            var ao = new JObject();
                            foreach (string t in attrTags)
                            {
                                item.SampleAttrs.TryGetValue(t, out string v);
                                ao[t] = v ?? "";
                            }
                            o["attributes"] = ao;
                        }
                        itemsArr.Add(o);
                    }

                    var res = new JObject
                    {
                        ["operation"] = "schedule",
                        ["active_document"] = activeTitle,
                        ["total_instances"] = totalInstances,
                        ["distinct_groups"] = itemsArr.Count,
                        ["items"] = itemsArr
                    };

                    if (insertTable)
                    {
                        JArray verified = CadDraftingKit.VerifyHandles(db, new[] { tableHandle });
                        res["table_handle"] = tableHandle;
                        res["verification_state"] = verified.Count == 1 ? "verified" : "partial";
                    }

                    return res;
                }
            }
        }

        private static bool TryAutoLoadBlock(Database db, string blockName, List<string> extraPaths, bool normalizeLayer0)
        {
            // 1. Check parametric recipe (*.block.json) first
            JObject recipe = CadBlockLibraryStore.FindBlockRecipe(blockName, extraPaths);
            if (recipe != null)
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    DefineBlockInTransaction(db, tr, blockName, recipe, overwrite: false, normalizeLayer0: normalizeLayer0);
                    tr.Commit();
                }
                return true;
            }

            // 2. Check external .dwg file
            string dwgPath = CadBlockLibraryStore.FindBlockDwg(blockName, extraPaths);
            if (!string.IsNullOrEmpty(dwgPath))
            {
                ImportBlockFromExternalDwg(db, dwgPath, blockName, sourceBlockName: null, overwrite: false, normalizeLayer0: normalizeLayer0);
                return true;
            }

            return false;
        }

        private static void ImportBlockFromExternalDwg(
            Database destDb,
            string dwgPath,
            string targetName,
            string sourceBlockName,
            bool overwrite,
            bool normalizeLayer0)
        {
            using (var sourceDb = new Database(false, true))
            {
                sourceDb.ReadDwgFile(dwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");

                if (!string.IsNullOrWhiteSpace(sourceBlockName))
                {
                    ObjectId srcBtrId = ObjectId.Null;
                    using (Transaction str = sourceDb.TransactionManager.StartTransaction())
                    {
                        var sbt = (BlockTable)str.GetObject(sourceDb.BlockTableId, OpenMode.ForRead);
                        if (sbt.Has(sourceBlockName.Trim()))
                            srcBtrId = sbt[sourceBlockName.Trim()];
                        str.Commit();
                    }

                    if (srcBtrId.IsNull)
                        throw new ArgumentException("Block '" + sourceBlockName + "' was not found inside '" + dwgPath + "'.");

                    var ids = new ObjectIdCollection { srcBtrId };
                    var mapping = new IdMapping();
                    DuplicateRecordCloning drc = overwrite ? DuplicateRecordCloning.Replace : DuplicateRecordCloning.Ignore;
                    destDb.WblockCloneObjects(ids, destDb.BlockTableId, mapping, drc, false);

                    // Rename if targetName differs from sourceBlockName
                    if (!string.Equals(targetName, sourceBlockName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        using (Transaction tr = destDb.TransactionManager.StartTransaction())
                        {
                            var bt = (BlockTable)tr.GetObject(destDb.BlockTableId, OpenMode.ForRead);
                            if (bt.Has(sourceBlockName.Trim()) && !bt.Has(targetName))
                            {
                                var btr = (BlockTableRecord)tr.GetObject(bt[sourceBlockName.Trim()], OpenMode.ForWrite);
                                btr.Name = targetName;
                            }
                            tr.Commit();
                        }
                    }
                }
                else
                {
                    if (overwrite)
                    {
                        using (Transaction tr = destDb.TransactionManager.StartTransaction())
                        {
                            var bt = (BlockTable)tr.GetObject(destDb.BlockTableId, OpenMode.ForRead);
                            if (bt.Has(targetName))
                            {
                                var oldBtr = (BlockTableRecord)tr.GetObject(bt[targetName], OpenMode.ForWrite);
                                foreach (ObjectId id in oldBtr)
                                {
                                    DBObject obj = tr.GetObject(id, OpenMode.ForWrite);
                                    obj.Erase(true);
                                }
                            }
                            tr.Commit();
                        }
                    }
                    destDb.Insert(targetName, sourceDb, true);
                }
            }

            if (normalizeLayer0)
            {
                using (Transaction tr = destDb.TransactionManager.StartTransaction())
                {
                    var bt = (BlockTable)tr.GetObject(destDb.BlockTableId, OpenMode.ForRead);
                    if (bt.Has(targetName))
                    {
                        var btr = (BlockTableRecord)tr.GetObject(bt[targetName], OpenMode.ForRead);
                        NormalizeBlockInnerToLayer0(btr, tr);
                    }
                    tr.Commit();
                }
            }
        }

        private static int DefineBlockInTransaction(
            Database db,
            Transaction tr,
            string blockName,
            JObject spec,
            bool overwrite,
            bool normalizeLayer0)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            BlockTableRecord btr;

            if (bt.Has(blockName))
            {
                if (!overwrite)
                    throw new InvalidOperationException("Block '" + blockName + "' already exists. Pass overwrite=true to replace its definition.");
                btr = (BlockTableRecord)tr.GetObject(bt[blockName], OpenMode.ForWrite);
                foreach (ObjectId oldId in btr)
                {
                    DBObject obj = tr.GetObject(oldId, OpenMode.ForWrite);
                    obj.Erase(true);
                }
            }
            else
            {
                bt.UpgradeOpen();
                btr = new BlockTableRecord { Name = blockName };
                bt.Add(btr);
                tr.AddNewlyCreatedDBObject(btr, true);
            }

            btr.Origin = CadDraftingKit.ReadPoint3dOrDefault(spec["base_point"], Point3d.Origin);
            string innerLayer = normalizeLayer0 ? "0" : ((string)spec["layer"] ?? "0").Trim();
            if (string.IsNullOrEmpty(innerLayer)) innerLayer = "0";
            int count = 0;

            // L: [[x1, y1, x2, y2], ...]
            if (spec["L"] is JArray lines)
            {
                foreach (JToken tok in lines)
                {
                    if (!(tok is JArray a) || a.Count < 4) continue;
                    CadDraftingKit.AddLine(btr, tr, db, new Point3d((double)a[0], (double)a[1], 0), new Point3d((double)a[2], (double)a[3], 0), innerLayer);
                    count++;
                }
            }

            // R: [[x, y, w, h, cw?], ...]
            if (spec["R"] is JArray rects)
            {
                foreach (JToken tok in rects)
                {
                    if (!(tok is JArray a) || a.Count < 4) continue;
                    double cw = a.Count >= 5 ? (double)a[4] : 0.0;
                    CadDraftingKit.AddRectangle(btr, tr, db, new Point2d((double)a[0], (double)a[1]), (double)a[2], (double)a[3], innerLayer, cw);
                    count++;
                }
            }

            // P: [[[x,y], ...]] or [{ pts, closed?, bulges?, w? }]
            if (spec["P"] is JArray plines)
            {
                foreach (JToken tok in plines)
                {
                    JArray ptsArr = tok as JArray;
                    JArray bulges = null;
                    bool closed = false;
                    double cw = 0.0;
                    if (tok is JObject po)
                    {
                        ptsArr = (po["pts"] ?? po["points"]) as JArray;
                        bulges = po["bulges"] as JArray;
                        closed = (bool?)(po["closed"] ?? po["c"]) ?? false;
                        cw = (double?)(po["w"] ?? po["constant_width"]) ?? 0.0;
                    }
                    if (ptsArr == null || ptsArr.Count < 2) continue;

                    var pl = new Polyline();
                    for (int i = 0; i < ptsArr.Count; i++)
                    {
                        Point3d p = CadDraftingKit.ReadPoint3d(ptsArr[i], "P[" + i + "]");
                        double b = (bulges != null && i < bulges.Count) ? (double)bulges[i] : 0.0;
                        pl.AddVertexAt(i, new Point2d(p.X, p.Y), b, cw, cw);
                    }
                    pl.Closed = closed;
                    CadDraftingKit.Append(btr, tr, db, pl, innerLayer);
                    count++;
                }
            }

            // C: [[cx, cy, r], ...]
            if (spec["C"] is JArray circles)
            {
                foreach (JToken tok in circles)
                {
                    if (!(tok is JArray a) || a.Count < 3) continue;
                    var c = new Circle(new Point3d((double)a[0], (double)a[1], 0), Vector3d.ZAxis, (double)a[2]);
                    CadDraftingKit.Append(btr, tr, db, c, innerLayer);
                    count++;
                }
            }

            // A: [[cx, cy, r, start_deg, end_deg], ...]
            if (spec["A"] is JArray arcs)
            {
                foreach (JToken tok in arcs)
                {
                    if (!(tok is JArray a) || a.Count < 5) continue;
                    var arc = new Arc(
                        new Point3d((double)a[0], (double)a[1], 0),
                        (double)a[2],
                        (double)a[3] * Math.PI / 180.0,
                        (double)a[4] * Math.PI / 180.0);
                    CadDraftingKit.Append(btr, tr, db, arc, innerLayer);
                    count++;
                }
            }

            // H: [{ pts, pat?, scale?, ang? }] or [[[x,y],...]]
            if (spec["H"] is JArray hatches)
            {
                foreach (JToken tok in hatches)
                {
                    JArray ptsArr = tok as JArray;
                    string pat = "SOLID";
                    double scale = 1.0, ang = 0.0;
                    if (tok is JObject ho)
                    {
                        ptsArr = (ho["pts"] ?? ho["boundary"]) as JArray;
                        pat = (string)(ho["pat"] ?? ho["pattern"]) ?? "SOLID";
                        scale = (double?)(ho["scale"] ?? ho["pattern_scale"]) ?? 1.0;
                        ang = (double?)(ho["ang"] ?? ho["pattern_angle_deg"]) ?? 0.0;
                    }
                    if (ptsArr == null || ptsArr.Count < 3) continue;
                    var poly = new List<Point2d>(ptsArr.Count);
                    for (int i = 0; i < ptsArr.Count; i++)
                    {
                        Point3d p = CadDraftingKit.ReadPoint3d(ptsArr[i], "H[" + i + "]");
                        poly.Add(new Point2d(p.X, p.Y));
                    }
                    CadDraftingKit.AddPolygonHatch(btr, tr, db, poly, pat, scale, ang, innerLayer);
                    count++;
                }
            }

            // T: [[x, y, "text", height?, align?, rot_deg?], ...]
            if (spec["T"] is JArray texts)
            {
                foreach (JToken tok in texts)
                {
                    if (!(tok is JArray a) || a.Count < 3) continue;
                    double h = a.Count >= 4 && a[3].Type != JTokenType.Null ? (double)a[3] : 0.18;
                    string align = a.Count >= 5 ? (string)a[4] : "mc";
                    double rot = a.Count >= 6 && a[5].Type != JTokenType.Null ? (double)a[5] : 0.0;
                    CadDraftingKit.AddMText(btr, tr, db, new Point3d((double)a[0], (double)a[1], 0), a[2]?.ToString() ?? "", h, 0.0, innerLayer, CadDraftingKit.ParseAttachment(align), rot);
                    count++;
                }
            }

            // attributes: [{ tag, prompt?, default?, pos: [x,y], height?, rot_deg?, layer? }]
            if (spec["attributes"] is JArray attrs)
            {
                foreach (JToken tok in attrs)
                {
                    if (!(tok is JObject ao)) continue;
                    string tag = ((string)ao["tag"] ?? "").Trim();
                    if (string.IsNullOrEmpty(tag)) continue;
                    Point3d pos = CadDraftingKit.ReadPoint3dOrDefault(ao["pos"] ?? ao["position"], Point3d.Origin);
                    string prompt = (string)ao["prompt"] ?? tag;
                    string defVal = (string)ao["default"] ?? "";
                    double h = (double?)ao["height"] ?? 0.18;
                    double rot = (double?)(ao["rot_deg"] ?? ao["rotation_deg"]) ?? 0.0;
                    string attLayer = normalizeLayer0 ? "0" : ((string)ao["layer"] ?? innerLayer);

                    var ad = new AttributeDefinition(pos, defVal, tag, prompt, db.Textstyle)
                    {
                        Height = h > 0 ? h : 0.18,
                        Rotation = rot * Math.PI / 180.0
                    };
                    CadDraftingKit.Append(btr, tr, db, ad, attLayer);
                    count++;
                }
            }

            if (normalizeLayer0)
                NormalizeBlockInnerToLayer0(btr, tr);

            return count;
        }

        private static void NormalizeBlockInnerToLayer0(BlockTableRecord btr, Transaction tr)
        {
            foreach (ObjectId id in btr)
            {
                if (!(tr.GetObject(id, OpenMode.ForRead) is Entity ent) || ent.IsErased) continue;
                ent.UpgradeOpen();
                ent.Layer = "0";
                ent.Color = Color.FromColorIndex(ColorMethod.ByBlock, 0);
                try { ent.Linetype = "ByBlock"; } catch { }
                ent.LineWeight = LineWeight.ByBlock;
            }
        }

        private static JObject BuildRecipeDocument(string blockName, JObject args)
        {
            var recipe = new JObject
            {
                ["name"] = blockName,
                ["category"] = ((string)args["category"] ?? "custom").Trim(),
                ["description"] = ((string)args["description"] ?? "").Trim()
            };
            if (args["tags"] is JArray tags) recipe["tags"] = tags.DeepClone();
            if (args["base_point"] != null) recipe["base_point"] = args["base_point"].DeepClone();
            foreach (string k in new[] { "L", "R", "P", "C", "A", "H", "T", "attributes" })
            {
                if (args[k] != null) recipe[k] = args[k].DeepClone();
            }
            return recipe;
        }

        private static int CountRecipePrimitives(JObject args)
        {
            int count = 0;
            foreach (string k in new[] { "L", "R", "P", "C", "A", "H", "T" })
            {
                if (args[k] is JArray arr) count += arr.Count;
            }
            return count;
        }

        private static string ResolveDwgPath(JObject args, List<string> extraPaths, out string targetName, out string sourceBlockName)
        {
            string rawPath = ((string)args["dwg_path"] ?? "").Trim();
            string reqBlock = ((string)args["block_name"] ?? "").Trim();
            sourceBlockName = ((string)args["source_block_name"] ?? "").Trim();
            if (string.IsNullOrEmpty(sourceBlockName)) sourceBlockName = null;

            string resolved = !string.IsNullOrEmpty(rawPath)
                ? rawPath
                : CadBlockLibraryStore.FindBlockDwg(reqBlock, extraPaths);

            if (!string.IsNullOrEmpty(reqBlock))
                targetName = reqBlock;
            else if (!string.IsNullOrEmpty(sourceBlockName))
                targetName = sourceBlockName;
            else if (!string.IsNullOrEmpty(resolved))
                targetName = Path.GetFileNameWithoutExtension(resolved);
            else
                targetName = "";

            return resolved;
        }

        private static int CountMatchingBlockRefs(Document doc, string sourceBlock, string layerFilter, JArray handlesArr)
        {
            var handleFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (handlesArr != null)
            {
                foreach (JToken t in handlesArr)
                {
                    string h = (t?.ToString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(h)) handleFilter.Add(h);
                }
            }

            int count = 0;
            using (doc.LockDocument())
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId entId in ms)
                {
                    if (!(tr.GetObject(entId, OpenMode.ForRead) is BlockReference br) || br.IsErased) continue;
                    if (handleFilter.Count > 0 && !handleFilter.Contains(br.Handle.ToString())) continue;
                    if (!string.IsNullOrEmpty(layerFilter) && !CadDraftingKit.WildcardMatch(br.Layer, layerFilter)) continue;
                    if (string.Equals(GetEffectiveBlockName(br, tr), sourceBlock, StringComparison.OrdinalIgnoreCase))
                        count++;
                }
                tr.Commit();
            }
            return count;
        }

        private static string GetEffectiveBlockName(BlockReference br, Transaction tr)
        {
            try
            {
                ObjectId id = br.IsDynamicBlock ? br.DynamicBlockTableRecord : br.BlockTableRecord;
                if (!id.IsNull && tr.GetObject(id, OpenMode.ForRead) is BlockTableRecord btr)
                    return btr.Name;
            }
            catch { }
            return br.Name;
        }

        private static List<string> ReadStringArray(JArray arr)
        {
            var list = new List<string>();
            if (arr == null) return list;
            foreach (JToken tok in arr)
            {
                string s = (tok?.ToString() ?? "").Trim();
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
            return list;
        }

        private static void IncrementCount(Dictionary<string, int> dict, string key)
        {
            dict.TryGetValue(key, out int c);
            dict[key] = c + 1;
        }

        private static JObject DictToJObject(Dictionary<string, int> dict)
        {
            var obj = new JObject();
            foreach (var kv in dict.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                obj[kv.Key] = kv.Value;
            return obj;
        }
    }
}
