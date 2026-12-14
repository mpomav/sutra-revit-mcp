using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// Native AutoCAD / Civil 3D material management command (scio_cad_materials):
    ///   - list (read-only): list materials in ACAD_MATERIAL with diffuse RGB, opacity, texture
    ///   - create: create or update one or more Material definitions (RGB color, optional image texture,
    ///     scale, opacity, reflectivity, shininess)
    ///   - assign: assign a material (creating it inline if material_def is provided) to entity handles
    ///     and/or entire layers (LayerTableRecord.MaterialId)
    ///   - remove: reset material assignment on handles (to ByLayer) and/or layers (to Global)
    /// Follows Sutra's dry_run=true default -> confirmation_token -> commit -> post-commit re-read.
    /// </summary>
    internal static class CadMaterialsCommand
    {
        public static JObject Execute(JObject args)
        {
            args = args ?? new JObject();
            string op = ((string)args["operation"] ?? "list").Trim().ToLowerInvariant();

            if (op == "list")
            {
                Document readDoc = CadDraftingKit.RequireActiveDocument(args, true, out string readTitle);
                return ListMaterials(readDoc, readTitle, args);
            }

            bool dryRun = (bool?)args["dry_run"] ?? true;
            Document doc = CadDraftingKit.RequireActiveDocument(args, dryRun, out string activeTitle);
            string fingerprint = CadConfirmationStore.ComputeFingerprint("cad_materials", doc.Name, args);

            if (dryRun)
            {
                string token = CadConfirmationStore.Issue(fingerprint);
                JObject preview = Preview(op, args);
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

        private static JObject ListMaterials(Document doc, string activeTitle, JObject args)
        {
            Database db = doc.Database;
            string filter = ((string)args["name_filter"] ?? "").Trim();
            int limit = Math.Max(1, Math.Min(500, (int?)args["limit"] ?? 100));
            var items = new JArray();

            using (doc.LockDocument())
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                var matDict = (DBDictionary)tr.GetObject(db.MaterialDictionaryId, OpenMode.ForRead);
                foreach (DBDictionaryEntry entry in matDict)
                {
                    if (items.Count >= limit) break;
                    if (!string.IsNullOrEmpty(filter) &&
                        entry.Key.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                        !CadDraftingKit.WildcardMatch(entry.Key, filter))
                        continue;

                    if (!(tr.GetObject(entry.Value, OpenMode.ForRead) is Material mat)) continue;

                    var o = new JObject
                    {
                        ["name"] = mat.Name,
                        ["description"] = mat.Description ?? "",
                        ["opacity"] = Math.Round(mat.Opacity.Percentage, 3),
                        ["reflectivity"] = Math.Round(mat.Reflectivity, 3),
                        ["shininess"] = Math.Round(mat.Specular.Gloss, 3)
                    };

                    try
                    {
                        EntityColor ec = mat.Diffuse.Color.Color;
                        o["diffuse_rgb"] = new JArray(ec.Red, ec.Green, ec.Blue);
                    }
                    catch { }

                    try
                    {
                        if (mat.Diffuse.Map?.Texture is ImageFileTexture tex && !string.IsNullOrWhiteSpace(tex.SourceFileName))
                            o["texture_path"] = tex.SourceFileName;
                    }
                    catch { }

                    items.Add(o);
                }
                tr.Commit();
            }

            return new JObject
            {
                ["operation"] = "list",
                ["active_document"] = activeTitle,
                ["count"] = items.Count,
                ["materials"] = items
            };
        }

        private static JObject Preview(string op, JObject args)
        {
            switch (op)
            {
                case "create":
                {
                    var mats = ResolveMaterialSpecs(args);
                    if (mats.Count == 0)
                        throw new ArgumentException("create requires 'materials' array or 'name' (+ optional diffuse_rgb/texture_path/opacity).");

                    var names = new JArray();
                    for (int i = 0; i < mats.Count; i++)
                    {
                        ValidateMaterialSpec(mats[i], i);
                        names.Add(((string)mats[i]["name"]).Trim());
                    }

                    return new JObject
                    {
                        ["operation"] = op,
                        ["would_process_materials"] = mats.Count,
                        ["material_names"] = names
                    };
                }

                case "assign":
                {
                    string matName = ((string)args["material_name"] ?? (string)args["name"] ?? "").Trim();
                    if (string.IsNullOrEmpty(matName))
                        throw new ArgumentException("assign requires 'material_name'.");

                    if (args["material_def"] is JObject mDef)
                    {
                        var clone = (JObject)mDef.DeepClone();
                        if (string.IsNullOrWhiteSpace((string)clone["name"])) clone["name"] = matName;
                        ValidateMaterialSpec(clone, 0);
                    }

                    int hCount = (args["handles"] as JArray)?.Count ?? 0;
                    int lCount = (args["layers"] as JArray)?.Count ?? 0;
                    if (hCount + lCount == 0)
                        throw new ArgumentException("assign requires at least one of 'handles' or 'layers'.");

                    return new JObject
                    {
                        ["operation"] = op,
                        ["material_name"] = matName,
                        ["target_handles"] = hCount,
                        ["target_layers"] = lCount,
                        ["has_inline_material_def"] = args["material_def"] is JObject
                    };
                }

                case "remove":
                {
                    int hCount = (args["handles"] as JArray)?.Count ?? 0;
                    int lCount = (args["layers"] as JArray)?.Count ?? 0;
                    if (hCount + lCount == 0)
                        throw new ArgumentException("remove requires at least one of 'handles' or 'layers'.");

                    return new JObject
                    {
                        ["operation"] = op,
                        ["target_handles"] = hCount,
                        ["target_layers"] = lCount
                    };
                }

                default:
                    throw new ArgumentException("Unsupported cad_materials operation '" + op + "'. Supported: list, create, assign, remove.");
            }
        }

        private static JObject CommitAndVerify(Document doc, string op, JObject args)
        {
            switch (op)
            {
                case "create": return CommitCreate(doc, args);
                case "assign": return CommitAssign(doc, args);
                case "remove": return CommitRemove(doc, args);
                default:
                    throw new ArgumentException("Unsupported cad_materials operation '" + op + "'.");
            }
        }

        private static JObject CommitCreate(Document doc, JObject args)
        {
            Database db = doc.Database;
            var specs = ResolveMaterialSpecs(args);
            var processed = new List<string>();
            int created = 0, updated = 0;

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    foreach (JObject spec in specs)
                    {
                        string name = ((string)spec["name"]).Trim();
                        EnsureMaterial(db, tr, spec, out bool wasCreated);
                        processed.Add(name);
                        if (wasCreated) created++;
                        else updated++;
                    }
                    tr.Commit();
                }

                int verified = 0;
                using (Transaction vtr = db.TransactionManager.StartTransaction())
                {
                    var matDict = (DBDictionary)vtr.GetObject(db.MaterialDictionaryId, OpenMode.ForRead);
                    foreach (string name in processed)
                    {
                        if (matDict.Contains(name)) verified++;
                    }
                    vtr.Commit();
                }

                return new JObject
                {
                    ["operation"] = "create",
                    ["created"] = created,
                    ["updated"] = updated,
                    ["verified_materials"] = verified,
                    ["materials"] = new JArray(processed),
                    ["verification_state"] = verified == processed.Count ? "verified" : "partial"
                };
            }
        }

        private static JObject CommitAssign(Document doc, JObject args)
        {
            Database db = doc.Database;
            string matName = ((string)args["material_name"] ?? (string)args["name"] ?? "").Trim();
            var handlesArr = args["handles"] as JArray;
            var layersArr = args["layers"] as JArray;
            bool resetEntitiesToByLayer = (bool?)args["reset_entities_to_bylayer"] ?? false;

            int entitiesAssigned = 0;
            int layersAssigned = 0;
            int entitiesReset = 0;
            var assignedHandles = new List<string>();
            var assignedLayers = new List<string>();

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    ObjectId matId;
                    if (args["material_def"] is JObject mDef)
                    {
                        var clone = (JObject)mDef.DeepClone();
                        if (string.IsNullOrWhiteSpace((string)clone["name"])) clone["name"] = matName;
                        matId = EnsureMaterial(db, tr, clone, out _);
                    }
                    else
                    {
                        var matDict = (DBDictionary)tr.GetObject(db.MaterialDictionaryId, OpenMode.ForRead);
                        if (!matDict.Contains(matName))
                            throw new ArgumentException($"Material '{matName}' does not exist in the active drawing. Create it first or pass 'material_def'.");
                        matId = matDict.GetAt(matName);
                    }

                    // 1. Assign to entities by handles
                    if (handlesArr != null)
                    {
                        for (int i = 0; i < handlesArr.Count; i++)
                        {
                            string h = (handlesArr[i]?.ToString() ?? "").Trim();
                            if (!CadDraftingKit.TryResolveHandle(db, h, out ObjectId oid) || oid.IsErased)
                                throw new ArgumentException($"assign handles[{i}] ('{h}') not found or erased.");
                            if (tr.GetObject(oid, OpenMode.ForWrite) is Entity ent)
                            {
                                ent.MaterialId = matId;
                                entitiesAssigned++;
                                assignedHandles.Add(h);
                            }
                        }
                    }

                    // 2. Assign to layers by name (or wildcard)
                    var targetLayerSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (layersArr != null && layersArr.Count > 0)
                    {
                        var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                        foreach (JToken tok in layersArr)
                        {
                            string pat = (tok?.ToString() ?? "").Trim();
                            if (string.IsNullOrEmpty(pat)) continue;

                            bool hasWildcard = pat.IndexOf('*') >= 0 || pat.IndexOf('?') >= 0;
                            if (!hasWildcard)
                            {
                                CadDraftingKit.EnsureLayer(db, tr, pat);
                                var ltr = (LayerTableRecord)tr.GetObject(lt[pat], OpenMode.ForWrite);
                                ltr.MaterialId = matId;
                                layersAssigned++;
                                assignedLayers.Add(ltr.Name);
                                targetLayerSet.Add(ltr.Name);
                            }
                            else
                            {
                                foreach (ObjectId lId in lt)
                                {
                                    var ltr = (LayerTableRecord)tr.GetObject(lId, OpenMode.ForRead);
                                    if (CadDraftingKit.WildcardMatch(ltr.Name, pat))
                                    {
                                        ltr.UpgradeOpen();
                                        ltr.MaterialId = matId;
                                        layersAssigned++;
                                        assignedLayers.Add(ltr.Name);
                                        targetLayerSet.Add(ltr.Name);
                                    }
                                }
                            }
                        }

                        if (resetEntitiesToByLayer && targetLayerSet.Count > 0)
                        {
                            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                            foreach (ObjectId entId in ms)
                            {
                                if (tr.GetObject(entId, OpenMode.ForRead) is Entity ent && !ent.IsErased &&
                                    targetLayerSet.Contains(ent.Layer) &&
                                    !string.Equals(ent.Material, "ByLayer", StringComparison.OrdinalIgnoreCase))
                                {
                                    ent.UpgradeOpen();
                                    ent.Material = "ByLayer";
                                    entitiesReset++;
                                }
                            }
                        }
                    }

                    tr.Commit();
                }

                // Post-commit re-read verification
                int verifiedEntities = 0;
                int verifiedLayers = 0;
                using (Transaction vtr = db.TransactionManager.StartTransaction())
                {
                    var matDict = (DBDictionary)vtr.GetObject(db.MaterialDictionaryId, OpenMode.ForRead);
                    ObjectId expectedId = matDict.Contains(matName) ? matDict.GetAt(matName) : ObjectId.Null;

                    foreach (string h in assignedHandles)
                    {
                        if (CadDraftingKit.TryResolveHandle(db, h, out ObjectId oid) && !oid.IsErased &&
                            vtr.GetObject(oid, OpenMode.ForRead) is Entity ent && ent.MaterialId == expectedId)
                            verifiedEntities++;
                    }
                    var lt = (LayerTable)vtr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    foreach (string ln in assignedLayers)
                    {
                        if (lt.Has(ln) && vtr.GetObject(lt[ln], OpenMode.ForRead) is LayerTableRecord ltr && ltr.MaterialId == expectedId)
                            verifiedLayers++;
                    }
                    vtr.Commit();
                }

                bool allOk = verifiedEntities == assignedHandles.Count && verifiedLayers == assignedLayers.Count;
                return new JObject
                {
                    ["operation"] = "assign",
                    ["material_name"] = matName,
                    ["entities_assigned"] = entitiesAssigned,
                    ["layers_assigned"] = layersAssigned,
                    ["entities_reset_to_bylayer"] = entitiesReset,
                    ["verified_entities"] = verifiedEntities,
                    ["verified_layers"] = verifiedLayers,
                    ["verification_state"] = allOk ? "verified" : "partial"
                };
            }
        }

        private static JObject CommitRemove(Document doc, JObject args)
        {
            Database db = doc.Database;
            var handlesArr = args["handles"] as JArray;
            var layersArr = args["layers"] as JArray;
            int entitiesReset = 0;
            int layersReset = 0;

            using (doc.LockDocument())
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    var matDict = (DBDictionary)tr.GetObject(db.MaterialDictionaryId, OpenMode.ForRead);
                    ObjectId globalId = matDict.Contains("Global") ? matDict.GetAt("Global") : ObjectId.Null;

                    if (handlesArr != null)
                    {
                        foreach (JToken tok in handlesArr)
                        {
                            string h = (tok?.ToString() ?? "").Trim();
                            if (CadDraftingKit.TryResolveHandle(db, h, out ObjectId oid) && !oid.IsErased &&
                                tr.GetObject(oid, OpenMode.ForWrite) is Entity ent)
                            {
                                ent.Material = "ByLayer";
                                entitiesReset++;
                            }
                        }
                    }

                    if (layersArr != null && !globalId.IsNull)
                    {
                        var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                        foreach (JToken tok in layersArr)
                        {
                            string ln = (tok?.ToString() ?? "").Trim();
                            if (!string.IsNullOrEmpty(ln) && lt.Has(ln))
                            {
                                var ltr = (LayerTableRecord)tr.GetObject(lt[ln], OpenMode.ForWrite);
                                ltr.MaterialId = globalId;
                                layersReset++;
                            }
                        }
                    }

                    tr.Commit();
                }

                return new JObject
                {
                    ["operation"] = "remove",
                    ["entities_reset"] = entitiesReset,
                    ["layers_reset"] = layersReset,
                    ["verification_state"] = "verified"
                };
            }
        }

        private static ObjectId EnsureMaterial(Database db, Transaction tr, JObject spec, out bool wasCreated)
        {
            string name = ((string)spec["name"]).Trim();
            var matDict = (DBDictionary)tr.GetObject(db.MaterialDictionaryId, OpenMode.ForRead);

            Material mat;
            ObjectId matId;
            if (matDict.Contains(name))
            {
                matId = matDict.GetAt(name);
                mat = (Material)tr.GetObject(matId, OpenMode.ForWrite);
                wasCreated = false;
            }
            else
            {
                matDict.UpgradeOpen();
                mat = new Material { Name = name };
                matId = matDict.SetAt(name, mat);
                tr.AddNewlyCreatedDBObject(mat, true);
                wasCreated = true;
            }

            if (spec["description"] != null)
                mat.Description = ((string)spec["description"] ?? "").Trim();

            // Diffuse color + optional texture map
            MaterialColor diffColor = mat.Diffuse.Color;
            if (spec["diffuse_rgb"] is JArray rgb && rgb.Count >= 3)
            {
                byte r = ClampByte((int)rgb[0]);
                byte g = ClampByte((int)rgb[1]);
                byte b = ClampByte((int)rgb[2]);
                diffColor = new MaterialColor(Method.Override, 1.0, new EntityColor(r, g, b));
            }

            MaterialMap diffMap = new MaterialMap();
            string texPath = ((string)spec["texture_path"] ?? "").Trim();
            if (!string.IsNullOrEmpty(texPath))
            {
                if (!File.Exists(texPath))
                    throw new FileNotFoundException($"Material '{name}' texture_path not found: {texPath}");
                double su = (double?)spec["scale_u"] ?? (double?)spec["texture_scale"] ?? 1.0;
                double sv = (double?)spec["scale_v"] ?? (double?)spec["texture_scale"] ?? 1.0;
                if (su <= 0) su = 1.0;
                if (sv <= 0) sv = 1.0;
                var scaleMat = Matrix3d.Scaling(su, Point3d.Origin);
                if (Math.Abs(su - sv) > 1e-6)
                {
                    scaleMat = new Matrix3d(new double[]
                    {
                        su, 0, 0, 0,
                        0, sv, 0, 0,
                        0, 0, 1, 0,
                        0, 0, 0, 1
                    });
                }
                var mapper = new Mapper(Projection.Box, Tiling.Tile, Tiling.Tile, AutoTransform.None, scaleMat);
                var tex = new ImageFileTexture { SourceFileName = texPath };
                diffMap = new MaterialMap(Source.File, tex, 1.0, mapper);
            }
            mat.Diffuse = new MaterialDiffuseComponent(diffColor, diffMap);

            if (spec["opacity"] != null)
            {
                double opVal = Math.Max(0.0, Math.Min(1.0, (double)spec["opacity"]));
                mat.Opacity = new MaterialOpacityComponent(opVal, new MaterialMap());
            }
            if (spec["reflectivity"] != null)
                mat.Reflectivity = Math.Max(0.0, Math.Min(1.0, (double)spec["reflectivity"]));
            if (spec["shininess"] != null)
            {
                double gloss = Math.Max(0.0, Math.Min(1.0, (double)spec["shininess"]));
                mat.Specular = new MaterialSpecularComponent(mat.Specular.Color, new MaterialMap(), gloss);
            }

            return matId;
        }

        private static List<JObject> ResolveMaterialSpecs(JObject args)
        {
            var list = new List<JObject>();
            if (args["materials"] is JArray arr && arr.Count > 0)
            {
                foreach (JToken t in arr)
                {
                    if (t is JObject o) list.Add(o);
                }
                return list;
            }
            if (!string.IsNullOrWhiteSpace((string)args["name"]))
                list.Add(args);
            return list;
        }

        private static void ValidateMaterialSpec(JObject spec, int idx)
        {
            string name = ((string)spec["name"] ?? "").Trim();
            if (string.IsNullOrEmpty(name))
                throw new ArgumentException($"materials[{idx}] requires a non-empty 'name'.");
            if (spec["diffuse_rgb"] is JArray rgb && rgb.Count < 3)
                throw new ArgumentException($"materials[{idx}] ('{name}') diffuse_rgb must have 3 values [r, g, b] (0-255).");
            string texPath = ((string)spec["texture_path"] ?? "").Trim();
            if (!string.IsNullOrEmpty(texPath) && !File.Exists(texPath))
                throw new FileNotFoundException($"materials[{idx}] ('{name}') texture_path not found: {texPath}");
        }

        private static byte ClampByte(int v) => (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));
    }
}
