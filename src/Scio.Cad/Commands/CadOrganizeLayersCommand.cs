using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// Comprehensive layer organizer for AutoCAD / Civil 3D that classifies and normalizes
    /// entities BOTH outside blocks (ModelSpace / PaperSpace) AND inside BlockTableRecord
    /// definitions, plus layer auditing and layer merging.
    /// Follows Sutra's dry_run=true default -> confirmation_token -> commit -> post-commit re-read.
    /// </summary>
    internal static class CadOrganizeLayersCommand
    {
        private sealed class LayerRule
        {
            public HashSet<string> EntityTypes;
            public string SourceLayerPattern;
            public string BlockNamePattern;
            public string TextPattern;
            public string TargetLayer;
            public short? ColorAci;
            public string Linetype;
            public double? LineweightMm;
        }

        public static JObject Execute(JObject args)
        {
            args = args ?? new JObject();
            string op = ((string)args["operation"] ?? "audit").Trim().ToLowerInvariant();

            if (op == "audit")
            {
                Document readDoc = CadDraftingKit.RequireActiveDocument(args, true, out string readTitle);
                return Audit(readDoc, readTitle, args);
            }

            bool dryRun = (bool?)args["dry_run"] ?? true;
            Document doc = CadDraftingKit.RequireActiveDocument(args, dryRun, out string activeTitle);
            string fingerprint = CadConfirmationStore.ComputeFingerprint("cad_organize_layers", doc.Name, args);

            if (dryRun)
            {
                string token = CadConfirmationStore.Issue(fingerprint);
                JObject preview = ExecuteInternal(doc, op, args, applyChanges: false);
                preview["dry_run"] = true;
                preview["verification_state"] = "rehearsed";
                preview["active_document"] = activeTitle;
                preview["confirmation_token"] = token;
                return preview;
            }

            string tokenError = CadConfirmationStore.Consume((string)args["confirmation_token"], fingerprint);
            if (tokenError != null)
                throw new InvalidOperationException(tokenError);

            JObject committed = ExecuteInternal(doc, op, args, applyChanges: true);
            committed["dry_run"] = false;
            committed["active_document"] = activeTitle;
            return committed;
        }

        private static JObject Audit(Document doc, string activeTitle, JObject args)
        {
            Database db = doc.Database;
            bool includeAnon = (bool?)args["include_anonymous"] ?? false;
            int limit = Math.Max(1, Math.Min(500, (int?)args["limit"] ?? 100));

            var allLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var spaceByLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var blockByLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int spaceNonByLayer = 0;
            int blockNonByLayer = 0;
            int blocksAudited = 0;
            var mixedBlocks = new JArray();

            using (doc.LockDocument())
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                foreach (ObjectId lId in lt)
                {
                    if (tr.GetObject(lId, OpenMode.ForRead) is LayerTableRecord ltr)
                        allLayers.Add(ltr.Name);
                }

                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                foreach (ObjectId btrId in bt)
                {
                    var btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                    if (btr.IsFromExternalReference) continue;

                    if (btr.IsLayout)
                    {
                        foreach (ObjectId entId in btr)
                        {
                            if (!(tr.GetObject(entId, OpenMode.ForRead) is Entity ent) || ent.IsErased) continue;
                            Increment(spaceByLayer, ent.Layer);
                            if (HasNonByLayerOverride(ent)) spaceNonByLayer++;
                        }
                    }
                    else
                    {
                        if (!includeAnon && btr.IsAnonymous) continue;
                        blocksAudited++;
                        var innerLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        int innerCount = 0;
                        int innerOverrides = 0;

                        foreach (ObjectId entId in btr)
                        {
                            if (!(tr.GetObject(entId, OpenMode.ForRead) is Entity ent) || ent.IsErased) continue;
                            innerCount++;
                            innerLayers.Add(ent.Layer);
                            Increment(blockByLayer, ent.Layer);
                            if (HasNonByLayerOverride(ent))
                            {
                                blockNonByLayer++;
                                innerOverrides++;
                            }
                        }

                        bool hasNonZero = innerLayers.Any(l => !string.Equals(l, "0", StringComparison.OrdinalIgnoreCase));
                        if (innerCount > 0 && (hasNonZero || innerOverrides > 0) && mixedBlocks.Count < limit)
                        {
                            mixedBlocks.Add(new JObject
                            {
                                ["block"] = btr.Name,
                                ["entity_count"] = innerCount,
                                ["layers"] = new JArray(innerLayers.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
                                ["non_bylayer_overrides"] = innerOverrides
                            });
                        }
                    }
                }
                tr.Commit();
            }

            var emptyLayers = allLayers
                .Where(l => !spaceByLayer.ContainsKey(l) && !blockByLayer.ContainsKey(l)
                    && !string.Equals(l, "0", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(l, "Defpoints", StringComparison.OrdinalIgnoreCase))
                .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new JObject
            {
                ["operation"] = "audit",
                ["active_document"] = activeTitle,
                ["total_layers"] = allLayers.Count,
                ["empty_layers_count"] = emptyLayers.Count,
                ["empty_layers"] = new JArray(emptyLayers.Take(limit)),
                ["space_entities_by_layer"] = ToSortedJObject(spaceByLayer, limit),
                ["block_entities_by_layer"] = ToSortedJObject(blockByLayer, limit),
                ["non_bylayer_overrides"] = new JObject
                {
                    ["space"] = spaceNonByLayer,
                    ["blocks"] = blockNonByLayer
                },
                ["blocks_audited"] = blocksAudited,
                ["blocks_needing_organization"] = mixedBlocks
            };
        }

        private static JObject ExecuteInternal(Document doc, string op, JObject args, bool applyChanges)
        {
            if (op == "organize")
                return Organize(doc, args, applyChanges);
            if (op == "merge_layers")
                return MergeLayers(doc, args, applyChanges);

            throw new ArgumentException("Unsupported cad_organize_layers operation '" + op + "'. Supported: audit, organize, merge_layers.");
        }

        private static JObject Organize(Document doc, JObject args, bool applyChanges)
        {
            Database db = doc.Database;
            string scope = ((string)args["scope"] ?? "all").Trim().ToLowerInvariant();
            bool doModel = scope == "all" || scope == "model";
            bool doPaper = scope == "all" || scope == "paper";
            bool doBlocks = scope == "all" || scope == "blocks";

            string blockInnerMode = ((string)args["block_inner_mode"] ?? "by_layer_0").Trim().ToLowerInvariant();
            string blockInnerProps = ((string)args["block_inner_props"] ?? (blockInnerMode == "by_layer_0" ? "byblock" : "bylayer")).Trim().ToLowerInvariant();
            bool normalizeByLayer = (bool?)args["normalize_bylayer"] ?? true;
            bool syncAttributes = (bool?)args["sync_attributes"] ?? true;
            bool includeAnon = (bool?)args["include_anonymous"] ?? false;
            bool unlockLayers = (bool?)args["unlock_layers"] ?? false;
            bool purgeEmpty = (bool?)args["purge_empty_layers"] ?? false;
            string blockFilter = ((string)args["block_filter"] ?? "").Trim();

            var excludeBlocks = new List<string>();
            if (args["exclude_blocks"] is JArray exArr)
            {
                foreach (JToken t in exArr)
                {
                    string pat = (t?.ToString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(pat)) excludeBlocks.Add(pat);
                }
            }

            var layerMap = ParseLayerMap(args["layer_map"] as JObject);
            var rules = ParseRules(args["rules"] as JArray);
            var layerDefs = args["layer_definitions"] as JArray;

            int spaceLayerMoves = 0;
            int spacePropNormalized = 0;
            int blockLayerMoves = 0;
            int blockPropNormalized = 0;
            int blocksModified = 0;
            int attrsSynced = 0;
            int skippedLocked = 0;
            int purgedLayers = 0;
            var targetCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var unlockedTemp = new List<ObjectId>();

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    var lockedLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    foreach (ObjectId lId in lt)
                    {
                        var ltr = (LayerTableRecord)tr.GetObject(lId, OpenMode.ForRead);
                        if (ltr.IsLocked)
                        {
                            if (applyChanges && unlockLayers)
                            {
                                ltr.UpgradeOpen();
                                ltr.IsLocked = false;
                                unlockedTemp.Add(lId);
                            }
                            else
                            {
                                lockedLayers.Add(ltr.Name);
                            }
                        }
                    }

                    // Ensure explicit layer definitions and rule target layers first
                    if (applyChanges)
                    {
                        EnsureLayerDefinitions(db, tr, layerDefs, rules);
                    }

                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    ObjectId modelSpaceId = bt[BlockTableRecord.ModelSpace];

                    foreach (ObjectId btrId in bt)
                    {
                        var btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                        if (btr.IsFromExternalReference) continue;

                        if (btr.IsLayout)
                        {
                            bool isModel = btrId == modelSpaceId;
                            if (isModel && !doModel) continue;
                            if (!isModel && !doPaper) continue;

                            foreach (ObjectId entId in btr)
                            {
                                if (!(tr.GetObject(entId, OpenMode.ForRead) is Entity ent) || ent.IsErased) continue;
                                if (lockedLayers.Contains(ent.Layer)) { skippedLocked++; continue; }

                                string targetLayer = ResolveTargetLayer(ent, tr, layerMap, rules);
                                bool layerChanged = !string.IsNullOrEmpty(targetLayer) &&
                                    !string.Equals(ent.Layer, targetLayer, StringComparison.OrdinalIgnoreCase);
                                bool needsNorm = normalizeByLayer && HasNonByLayerOverride(ent);

                                if (layerChanged || needsNorm)
                                {
                                    if (applyChanges)
                                    {
                                        ent.UpgradeOpen();
                                        if (layerChanged)
                                        {
                                            CadDraftingKit.EnsureLayer(db, tr, targetLayer);
                                            ent.Layer = targetLayer;
                                        }
                                        if (needsNorm) NormalizeEntityProperties(ent, "bylayer");
                                    }
                                    if (layerChanged) spaceLayerMoves++;
                                    if (needsNorm) spacePropNormalized++;
                                }

                                string effectiveLayer = layerChanged ? targetLayer : ent.Layer;
                                Increment(targetCounts, effectiveLayer);

                                if (syncAttributes && ent is BlockReference br && br.AttributeCollection.Count > 0)
                                {
                                    foreach (ObjectId attId in br.AttributeCollection)
                                    {
                                        if (!(tr.GetObject(attId, OpenMode.ForRead) is AttributeReference ar) || ar.IsErased) continue;
                                        bool attLayerDiff = !string.Equals(ar.Layer, effectiveLayer, StringComparison.OrdinalIgnoreCase);
                                        bool attNorm = normalizeByLayer && HasNonByLayerOverride(ar);
                                        if (attLayerDiff || attNorm)
                                        {
                                            if (applyChanges)
                                            {
                                                ar.UpgradeOpen();
                                                if (attLayerDiff)
                                                {
                                                    CadDraftingKit.EnsureLayer(db, tr, effectiveLayer);
                                                    ar.Layer = effectiveLayer;
                                                }
                                                if (attNorm) NormalizeEntityProperties(ar, "bylayer");
                                            }
                                            attrsSynced++;
                                        }
                                    }
                                }
                            }
                        }
                        else if (doBlocks && blockInnerMode != "keep")
                        {
                            if (!includeAnon && btr.IsAnonymous) continue;
                            if (!string.IsNullOrEmpty(blockFilter) && !CadDraftingKit.WildcardMatch(btr.Name, blockFilter)) continue;
                            if (excludeBlocks.Any(ex => CadDraftingKit.WildcardMatch(btr.Name, ex))) continue;

                            bool thisBlockTouched = false;
                            foreach (ObjectId entId in btr)
                            {
                                if (!(tr.GetObject(entId, OpenMode.ForRead) is Entity ent) || ent.IsErased) continue;
                                if (lockedLayers.Contains(ent.Layer)) { skippedLocked++; continue; }

                                string targetLayer = null;
                                if (blockInnerMode == "by_layer_0")
                                {
                                    targetLayer = "0";
                                }
                                else if (blockInnerMode == "by_rules")
                                {
                                    targetLayer = ResolveTargetLayer(ent, tr, layerMap, rules);
                                }

                                bool layerChanged = !string.IsNullOrEmpty(targetLayer) &&
                                    !string.Equals(ent.Layer, targetLayer, StringComparison.OrdinalIgnoreCase);
                                bool needsNorm = blockInnerProps != "keep" && NeedsPropertyNormalization(ent, blockInnerProps);

                                if (layerChanged || needsNorm)
                                {
                                    if (applyChanges)
                                    {
                                        ent.UpgradeOpen();
                                        if (layerChanged)
                                        {
                                            CadDraftingKit.EnsureLayer(db, tr, targetLayer);
                                            ent.Layer = targetLayer;
                                        }
                                        if (needsNorm) NormalizeEntityProperties(ent, blockInnerProps);
                                    }
                                    if (layerChanged) blockLayerMoves++;
                                    if (needsNorm) blockPropNormalized++;
                                    thisBlockTouched = true;
                                }
                            }

                            if (thisBlockTouched) blocksModified++;
                        }
                    }

                    // Restore temporarily unlocked layers
                    if (applyChanges && unlockedTemp.Count > 0)
                    {
                        foreach (ObjectId lId in unlockedTemp)
                        {
                            if (tr.GetObject(lId, OpenMode.ForWrite) is LayerTableRecord ltr)
                                ltr.IsLocked = true;
                        }
                    }

                    if (applyChanges && purgeEmpty)
                    {
                        purgedLayers = PurgeEmptyLayers(db, tr);
                    }

                    tr.Commit();
                }

                var result = new JObject
                {
                    ["operation"] = "organize",
                    ["scope"] = scope,
                    ["block_inner_mode"] = blockInnerMode,
                    [applyChanges ? "space_layer_moves" : "would_move_space_entities"] = spaceLayerMoves,
                    [applyChanges ? "space_props_normalized" : "would_normalize_space_props"] = spacePropNormalized,
                    [applyChanges ? "block_layer_moves" : "would_move_block_entities"] = blockLayerMoves,
                    [applyChanges ? "block_props_normalized" : "would_normalize_block_props"] = blockPropNormalized,
                    [applyChanges ? "blocks_modified" : "would_modify_blocks"] = blocksModified,
                    [applyChanges ? "attributes_synced" : "would_sync_attributes"] = attrsSynced,
                    ["skipped_locked_entities"] = skippedLocked,
                    ["resulting_space_layers"] = ToSortedJObject(targetCounts, 100)
                };

                if (applyChanges)
                {
                    if (purgeEmpty) result["purged_empty_layers"] = purgedLayers;
                    // Post-commit re-read verification
                    int verifiedLayerCount = CountUsedLayers(db);
                    result["verified_active_layers"] = verifiedLayerCount;
                    result["verification_state"] = "verified";
                }

                return result;
            }
        }

        private static JObject MergeLayers(Document doc, JObject args, bool applyChanges)
        {
            var srcArr = args["source_layers"] as JArray;
            string targetLayer = ((string)args["target_layer"] ?? "").Trim();
            if (srcArr == null || srcArr.Count == 0)
                throw new ArgumentException("merge_layers requires a non-empty 'source_layers' array.");
            if (string.IsNullOrEmpty(targetLayer))
                throw new ArgumentException("merge_layers requires a non-empty 'target_layer'.");

            var patterns = new List<string>();
            foreach (JToken t in srcArr)
            {
                string s = (t?.ToString() ?? "").Trim();
                if (!string.IsNullOrEmpty(s)) patterns.Add(s);
            }

            bool includeBlocks = (bool?)args["include_blocks"] ?? true;
            bool normalizeByLayer = (bool?)args["normalize_bylayer"] ?? true;
            bool deleteSources = (bool?)args["delete_source_layers"] ?? true;

            Database db = doc.Database;
            var matchedLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int spaceMoved = 0, blockMoved = 0, deletedLayers = 0;

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    foreach (ObjectId lId in lt)
                    {
                        var ltr = (LayerTableRecord)tr.GetObject(lId, OpenMode.ForRead);
                        if (string.Equals(ltr.Name, targetLayer, StringComparison.OrdinalIgnoreCase)) continue;
                        if (patterns.Any(p => CadDraftingKit.WildcardMatch(ltr.Name, p)))
                            matchedLayers.Add(ltr.Name);
                    }

                    if (applyChanges)
                    {
                        var tDef = args["target_layer_def"] as JObject;
                        CadDraftingKit.EnsureLayer(
                            db, tr, targetLayer,
                            (short?)(int?)tDef?["color_aci"],
                            (string)tDef?["linetype"],
                            (double?)tDef?["lineweight_mm"],
                            (string)tDef?["description"],
                            (bool?)tDef?["is_plottable"]);
                    }

                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    foreach (ObjectId btrId in bt)
                    {
                        var btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                        if (btr.IsFromExternalReference) continue;
                        if (!btr.IsLayout && !includeBlocks) continue;

                        foreach (ObjectId entId in btr)
                        {
                            if (!(tr.GetObject(entId, OpenMode.ForRead) is Entity ent) || ent.IsErased) continue;
                            if (!matchedLayers.Contains(ent.Layer)) continue;

                            if (applyChanges)
                            {
                                ent.UpgradeOpen();
                                ent.Layer = targetLayer;
                                if (normalizeByLayer) NormalizeEntityProperties(ent, "bylayer");
                            }
                            if (btr.IsLayout) spaceMoved++;
                            else blockMoved++;

                            if (ent is BlockReference br && br.AttributeCollection.Count > 0)
                            {
                                foreach (ObjectId attId in br.AttributeCollection)
                                {
                                    if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference ar && !ar.IsErased && matchedLayers.Contains(ar.Layer))
                                    {
                                        if (applyChanges)
                                        {
                                            ar.UpgradeOpen();
                                            ar.Layer = targetLayer;
                                            if (normalizeByLayer) NormalizeEntityProperties(ar, "bylayer");
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (applyChanges && deleteSources && matchedLayers.Count > 0)
                    {
                        // Ensure current layer is not being deleted
                        var clayerRec = (LayerTableRecord)tr.GetObject(db.Clayer, OpenMode.ForRead);
                        if (matchedLayers.Contains(clayerRec.Name) && lt.Has(targetLayer))
                            db.Clayer = lt[targetLayer];

                        var idsToPurge = new ObjectIdCollection();
                        foreach (string ln in matchedLayers)
                        {
                            if (string.Equals(ln, "0", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(ln, "Defpoints", StringComparison.OrdinalIgnoreCase)) continue;
                            if (lt.Has(ln)) idsToPurge.Add(lt[ln]);
                        }
                        if (idsToPurge.Count > 0)
                        {
                            db.Purge(idsToPurge);
                            foreach (ObjectId id in idsToPurge)
                            {
                                DBObject obj = tr.GetObject(id, OpenMode.ForWrite);
                                obj.Erase(true);
                                deletedLayers++;
                            }
                        }
                    }

                    tr.Commit();
                }

                var res = new JObject
                {
                    ["operation"] = "merge_layers",
                    ["target_layer"] = targetLayer,
                    ["matched_source_layers"] = new JArray(matchedLayers.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
                    [applyChanges ? "space_entities_moved" : "would_move_space_entities"] = spaceMoved,
                    [applyChanges ? "block_entities_moved" : "would_move_block_entities"] = blockMoved
                };

                if (applyChanges)
                {
                    res["deleted_source_layers"] = deletedLayers;
                    bool targetExists = false;
                    using (Transaction vtr = db.TransactionManager.StartTransaction())
                    {
                        var lt = (LayerTable)vtr.GetObject(db.LayerTableId, OpenMode.ForRead);
                        targetExists = lt.Has(targetLayer);
                        vtr.Commit();
                    }
                    res["verification_state"] = targetExists ? "verified" : "partial";
                }
                return res;
            }
        }

        private static List<KeyValuePair<string, string>> ParseLayerMap(JObject mapObj)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (mapObj == null) return list;
            foreach (JProperty p in mapObj.Properties())
            {
                string target = (p.Value?.ToString() ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(p.Name) && !string.IsNullOrEmpty(target))
                    list.Add(new KeyValuePair<string, string>(p.Name.Trim(), target));
            }
            return list;
        }

        private static List<LayerRule> ParseRules(JArray rulesArr)
        {
            var list = new List<LayerRule>();
            if (rulesArr == null) return list;
            foreach (JToken tok in rulesArr)
            {
                if (!(tok is JObject o)) continue;
                string target = ((string)o["target_layer"] ?? "").Trim();
                if (string.IsNullOrEmpty(target)) continue;

                var rule = new LayerRule
                {
                    TargetLayer = target,
                    SourceLayerPattern = ((string)o["source_layer_pattern"] ?? "").Trim(),
                    BlockNamePattern = ((string)o["block_name_pattern"] ?? "").Trim(),
                    TextPattern = ((string)o["text_pattern"] ?? "").Trim(),
                    ColorAci = (short?)(int?)o["color_aci"],
                    Linetype = (string)o["linetype"],
                    LineweightMm = (double?)o["lineweight_mm"]
                };

                if (o["entity_types"] is JArray etArr && etArr.Count > 0)
                {
                    rule.EntityTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (JToken et in etArr)
                    {
                        string s = (et?.ToString() ?? "").Trim().ToUpperInvariant();
                        if (!string.IsNullOrEmpty(s)) rule.EntityTypes.Add(s);
                    }
                }
                list.Add(rule);
            }
            return list;
        }

        private static void EnsureLayerDefinitions(Database db, Transaction tr, JArray layerDefs, List<LayerRule> rules)
        {
            if (layerDefs != null)
            {
                foreach (JToken tok in layerDefs)
                {
                    if (!(tok is JObject l)) continue;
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

            foreach (LayerRule r in rules)
            {
                if (r.ColorAci.HasValue || !string.IsNullOrEmpty(r.Linetype) || r.LineweightMm.HasValue)
                    CadDraftingKit.EnsureLayer(db, tr, r.TargetLayer, r.ColorAci, r.Linetype, r.LineweightMm);
            }
        }

        private static string ResolveTargetLayer(
            Entity ent,
            Transaction tr,
            List<KeyValuePair<string, string>> layerMap,
            List<LayerRule> rules)
        {
            // 1. Explicit rules first (most specific)
            if (rules.Count > 0)
            {
                string dxfType = GetNormalizedEntityType(ent);
                string blockName = null;
                if (ent is BlockReference br)
                    blockName = GetEffectiveBlockName(br, tr);

                string textVal = null;
                if (ent is DBText dt) textVal = dt.TextString ?? "";
                else if (ent is MText mt) textVal = mt.Text ?? mt.Contents ?? "";

                foreach (LayerRule r in rules)
                {
                    if (r.EntityTypes != null && !r.EntityTypes.Contains(dxfType))
                        continue;
                    if (!string.IsNullOrEmpty(r.SourceLayerPattern) &&
                        !CadDraftingKit.WildcardMatch(ent.Layer, r.SourceLayerPattern))
                        continue;
                    if (!string.IsNullOrEmpty(r.BlockNamePattern))
                    {
                        if (blockName == null || !CadDraftingKit.WildcardMatch(blockName, r.BlockNamePattern))
                            continue;
                    }
                    if (!string.IsNullOrEmpty(r.TextPattern))
                    {
                        if (textVal == null || !CadDraftingKit.WildcardMatch(textVal, r.TextPattern))
                            continue;
                    }
                    return r.TargetLayer;
                }
            }

            // 2. Direct wildcard layer_map
            foreach (var kv in layerMap)
            {
                if (CadDraftingKit.WildcardMatch(ent.Layer, kv.Key))
                    return kv.Value;
            }

            return null;
        }

        private static string GetNormalizedEntityType(Entity ent)
        {
            if (ent is Dimension) return "DIMENSION";
            if (ent is BlockReference) return "INSERT";
            if (ent is MText) return "MTEXT";
            if (ent is DBText) return "TEXT";
            if (ent is Hatch) return "HATCH";
            if (ent is Line) return "LINE";
            if (ent is Polyline) return "LWPOLYLINE";
            if (ent is Polyline2d || ent is Polyline3d) return "POLYLINE";
            if (ent is Circle) return "CIRCLE";
            if (ent is Arc) return "ARC";
            if (ent is Ellipse) return "ELLIPSE";
            if (ent is Spline) return "SPLINE";
            if (ent is DBPoint) return "POINT";
            if (ent is Table) return "ACAD_TABLE";
            if (ent is MLeader) return "MLEADER";
            return (ent.GetRXClass()?.DxfName ?? ent.GetType().Name).ToUpperInvariant();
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

        private static bool HasNonByLayerOverride(Entity ent)
        {
            bool colorOver = ent.ColorIndex != 256; // 256 = ByLayer
            bool ltOver = !string.Equals(ent.Linetype, "ByLayer", StringComparison.OrdinalIgnoreCase);
            bool lwOver = ent.LineWeight != LineWeight.ByLayer;
            return colorOver || ltOver || lwOver;
        }

        private static bool NeedsPropertyNormalization(Entity ent, string mode)
        {
            if (mode == "byblock")
            {
                bool colorOver = ent.ColorIndex != 0; // 0 = ByBlock
                bool ltOver = !string.Equals(ent.Linetype, "ByBlock", StringComparison.OrdinalIgnoreCase);
                bool lwOver = ent.LineWeight != LineWeight.ByBlock;
                return colorOver || ltOver || lwOver;
            }
            return HasNonByLayerOverride(ent);
        }

        private static void NormalizeEntityProperties(Entity ent, string mode)
        {
            if (mode == "byblock")
            {
                ent.Color = Color.FromColorIndex(ColorMethod.ByBlock, 0);
                try { ent.Linetype = "ByBlock"; } catch { }
                ent.LineWeight = LineWeight.ByBlock;
            }
            else
            {
                ent.Color = Color.FromColorIndex(ColorMethod.ByLayer, 256);
                try { ent.Linetype = "ByLayer"; } catch { }
                ent.LineWeight = LineWeight.ByLayer;
            }
        }

        private static int PurgeEmptyLayers(Database db, Transaction tr)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            var ids = new ObjectIdCollection();
            foreach (ObjectId lId in lt)
            {
                if (lId == db.Clayer) continue;
                var ltr = (LayerTableRecord)tr.GetObject(lId, OpenMode.ForRead);
                if (string.Equals(ltr.Name, "0", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ltr.Name, "Defpoints", StringComparison.OrdinalIgnoreCase)) continue;
                ids.Add(lId);
            }
            if (ids.Count == 0) return 0;

            db.Purge(ids);
            int purged = 0;
            foreach (ObjectId id in ids)
            {
                DBObject obj = tr.GetObject(id, OpenMode.ForWrite);
                obj.Erase(true);
                purged++;
            }
            return purged;
        }

        private static int CountUsedLayers(Database db)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                foreach (ObjectId btrId in bt)
                {
                    var btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                    if (btr.IsFromExternalReference) continue;
                    foreach (ObjectId entId in btr)
                    {
                        if (tr.GetObject(entId, OpenMode.ForRead) is Entity ent && !ent.IsErased)
                            used.Add(ent.Layer);
                    }
                }
                tr.Commit();
            }
            return used.Count;
        }

        private static void Increment(Dictionary<string, int> dict, string key)
        {
            if (string.IsNullOrEmpty(key)) key = "0";
            dict.TryGetValue(key, out int c);
            dict[key] = c + 1;
        }

        private static JObject ToSortedJObject(Dictionary<string, int> dict, int limit)
        {
            var obj = new JObject();
            int count = 0;
            foreach (var kv in dict.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (count >= limit) break;
                obj[kv.Key] = kv.Value;
                count++;
            }
            return obj;
        }
    }
}
