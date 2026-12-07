using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Reflection;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// Late-bound Civil 3D / AutoCAD Architecture Property Sets command (AecPropDataMgd.dll).
    /// Supports listing Property Set definitions, reading attached Property Sets from entities,
    /// and transactional creation/attachment/writing/detachment following Sutra's
    /// dry_run=true -> confirmation_token -> commit -> post-commit re-read contract.
    /// </summary>
    internal static class Civil3DPropertySetsCommand
    {
        private static Assembly _aecPropAssembly;
        private static bool _probed;

        public static JObject Execute(JObject args)
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null)
                throw new InvalidOperationException("No active drawing is open.");

            Assembly aecProp = GetAecPropAssembly();
            if (aecProp == null)
            {
                return new JObject
                {
                    ["property_data_loaded"] = false,
                    ["note"] = "Civil 3D / AEC Property Data (AecPropDataMgd.dll) is not loaded in this session. Open Civil 3D (or AutoCAD Architecture/MEP) to use scio_c3d_property_sets."
                };
            }

            string op = ((string)args["operation"] ?? "list_definitions").Trim().ToLowerInvariant();

            switch (op)
            {
                case "list_definitions":
                    return ListDefinitions(doc, aecProp, args);
                case "read":
                    return ReadPropertySets(doc, aecProp, args);
                case "create_definition":
                case "attach":
                case "write":
                case "detach":
                    return ExecuteWrite(doc, aecProp, op, args);
                default:
                    throw new ArgumentException("Unsupported property sets operation '" + op + "'. Expected: list_definitions, read, create_definition, attach, write, detach.");
            }
        }

        private static JObject ListDefinitions(Document doc, Assembly aecProp, JObject args)
        {
            string nameFilter = ((string)args["name_filter"] ?? "").Trim();
            int limit = Math.Max(1, Math.Min(500, (int?)args["limit"] ?? 100));

            Type dictType = RequireType(aecProp, "Autodesk.Aec.PropertyData.DatabaseServices.DictionaryPropertySetDefinitions");
            var items = new JArray();

            using (doc.LockDocument())
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                object dict = Activator.CreateInstance(dictType, new object[] { doc.Database });
                ObjectIdCollection ids = GetProp(dict, "Records") as ObjectIdCollection;
                if (ids != null)
                {
                    foreach (ObjectId id in ids)
                    {
                        if (items.Count >= limit) break;
                        if (id.IsNull || id.IsErased) continue;
                        DBObject defObj = tr.GetObject(id, OpenMode.ForRead);
                        string defName = GetProp(defObj, "Name") as string ?? "";
                        if (!MatchesFilter(defName, nameFilter)) continue;

                        items.Add(SerializeDefinition(defObj));
                    }
                }
                tr.Commit();
            }

            return new JObject
            {
                ["property_data_loaded"] = true,
                ["operation"] = "list_definitions",
                ["count"] = items.Count,
                ["definitions"] = items
            };
        }

        private static JObject ReadPropertySets(Document doc, Assembly aecProp, JObject args)
        {
            Type pdsType = RequireType(aecProp, "Autodesk.Aec.PropertyData.DatabaseServices.PropertyDataServices");
            MethodInfo getPsetsMethod = FindGetPropertySetsMethod(pdsType);
            if (getPsetsMethod == null)
                throw new InvalidOperationException("PropertyDataServices.GetPropertySets(DBObject) was not found in AecPropDataMgd.");

            var handleTokens = args["handles"] as JArray;
            string layerFilter = ((string)args["layer_filter"] ?? "").Trim();
            string psetFilter = ((string)args["property_set_name"] ?? "").Trim();
            int limit = Math.Max(1, Math.Min(1000, (int?)args["limit"] ?? 200));

            var results = new JArray();
            var unresolved = new JArray();

            using (doc.LockDocument())
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                if (handleTokens != null && handleTokens.Count > 0)
                {
                    foreach (JToken tok in handleTokens)
                    {
                        if (results.Count >= limit) break;
                        string h = (tok?.ToString() ?? "").Trim();
                        if (!TryResolveHandle(doc.Database, h, out ObjectId oid) || oid.IsErased)
                        {
                            unresolved.Add(h);
                            continue;
                        }
                        DBObject obj = tr.GetObject(oid, OpenMode.ForRead);
                        JObject psetsObj = ExtractEntityPropertySets(tr, obj, getPsetsMethod, psetFilter);
                        results.Add(BuildEntityReadItem(obj, psetsObj));
                    }
                }
                else
                {
                    BlockTable bt = (BlockTable)tr.GetObject(doc.Database.BlockTableId, OpenMode.ForRead);
                    BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                    foreach (ObjectId oid in ms)
                    {
                        if (results.Count >= limit) break;
                        if (oid.IsNull || oid.IsErased) continue;
                        Entity ent = tr.GetObject(oid, OpenMode.ForRead) as Entity;
                        if (ent == null) continue;
                        if (!string.IsNullOrEmpty(layerFilter) &&
                            ent.Layer.IndexOf(layerFilter, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        JObject psetsObj = ExtractEntityPropertySets(tr, ent, getPsetsMethod, psetFilter);
                        if (psetsObj.Count == 0) continue;

                        results.Add(BuildEntityReadItem(ent, psetsObj));
                    }
                }
                tr.Commit();
            }

            var response = new JObject
            {
                ["property_data_loaded"] = true,
                ["operation"] = "read",
                ["count"] = results.Count,
                ["items"] = results
            };
            if (unresolved.Count > 0)
                response["unresolved_handles"] = unresolved;
            return response;
        }

        private static JObject ExecuteWrite(Document doc, Assembly aecProp, string op, JObject args)
        {
            string activeTitle = Path.GetFileName(doc.Name);
            string targetDoc = ((string)args["target_document"] ?? "").Trim();
            bool dryRun = (bool?)args["dry_run"] ?? true;

            if (!dryRun && !string.IsNullOrEmpty(targetDoc) &&
                !string.Equals(targetDoc, activeTitle, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(targetDoc, doc.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Active drawing is '" + activeTitle + "', not requested target_document '" + targetDoc + "'. Nothing was written.");
            }

            string fingerprint = CadConfirmationStore.ComputeFingerprint("c3d_property_sets", doc.Name, args);

            if (dryRun)
            {
                string token = CadConfirmationStore.Issue(fingerprint);
                JObject preview = PreviewWrite(doc, aecProp, op, args);
                preview["property_data_loaded"] = true;
                preview["dry_run"] = true;
                preview["verification_state"] = "rehearsed";
                preview["active_document"] = activeTitle;
                preview["confirmation_token"] = token;
                return preview;
            }

            string tokenError = CadConfirmationStore.Consume((string)args["confirmation_token"], fingerprint);
            if (tokenError != null)
                throw new InvalidOperationException(tokenError);

            JObject committed = CommitAndVerify(doc, aecProp, op, args);
            committed["property_data_loaded"] = true;
            committed["dry_run"] = false;
            committed["active_document"] = activeTitle;
            return committed;
        }

        private static JObject PreviewWrite(Document doc, Assembly aecProp, string op, JObject args)
        {
            Type dictType = RequireType(aecProp, "Autodesk.Aec.PropertyData.DatabaseServices.DictionaryPropertySetDefinitions");

            using (doc.LockDocument())
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                object dict = Activator.CreateInstance(dictType, new object[] { doc.Database });

                if (op == "create_definition")
                {
                    string psName = ((string)args["property_set_name"] ?? "").Trim();
                    if (string.IsNullOrEmpty(psName))
                        throw new ArgumentException("create_definition requires 'property_set_name'.");
                    var props = args["properties"] as JArray ?? new JArray();
                    if (props.Count == 0)
                        throw new ArgumentException("create_definition requires a non-empty 'properties' array.");

                    bool exists = DictHas(dict, psName, tr);
                    tr.Commit();
                    return new JObject
                    {
                        ["operation"] = op,
                        ["property_set_name"] = psName,
                        ["definition_exists"] = exists,
                        ["action_plan"] = exists ? "add_missing_properties" : "create_new_definition",
                        ["properties_count"] = props.Count
                    };
                }

                if (op == "attach" || op == "detach")
                {
                    string psName = ((string)args["property_set_name"] ?? "").Trim();
                    if (string.IsNullOrEmpty(psName))
                        throw new ArgumentException(op + " requires 'property_set_name'.");
                    var handles = args["handles"] as JArray ?? new JArray();
                    if (handles.Count == 0)
                        throw new ArgumentException(op + " requires a non-empty 'handles' array.");

                    bool defExists = DictHas(dict, psName, tr);
                    int resolvable = CountResolvableHandles(doc.Database, handles);
                    tr.Commit();

                    if (!defExists)
                        throw new InvalidOperationException("Property Set Definition '" + psName + "' does not exist in the active drawing.");

                    return new JObject
                    {
                        ["operation"] = op,
                        ["property_set_name"] = psName,
                        ["requested_handles"] = handles.Count,
                        ["resolvable_handles"] = resolvable
                    };
                }

                if (op == "write")
                {
                    var items = NormalizeWriteItems(args);
                    if (items.Count == 0)
                        throw new ArgumentException("write requires either ('handles' + 'property_set_name' + 'values') or a non-empty 'batch' array.");

                    int resolvable = 0;
                    int missingDefs = 0;
                    var missingDefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var item in items)
                    {
                        if (TryResolveHandle(doc.Database, item.Handle, out ObjectId oid) && !oid.IsErased)
                            resolvable++;
                        if (!DictHas(dict, item.PropertySetName, tr))
                        {
                            missingDefs++;
                            missingDefNames.Add(item.PropertySetName);
                        }
                    }
                    tr.Commit();

                    if (missingDefs > 0)
                        throw new InvalidOperationException("Property Set Definition(s) not found: " + string.Join(", ", missingDefNames));

                    return new JObject
                    {
                        ["operation"] = op,
                        ["write_operations"] = items.Count,
                        ["resolvable_handles"] = resolvable,
                        ["auto_attach"] = (bool?)args["auto_attach"] ?? true
                    };
                }

                tr.Commit();
                throw new ArgumentException("Unsupported write operation '" + op + "'.");
            }
        }

        private static JObject CommitAndVerify(Document doc, Assembly aecProp, string op, JObject args)
        {
            switch (op)
            {
                case "create_definition":
                    return CommitCreateDefinition(doc, aecProp, args);
                case "attach":
                    return CommitAttachOrDetach(doc, aecProp, args, detach: false);
                case "detach":
                    return CommitAttachOrDetach(doc, aecProp, args, detach: true);
                case "write":
                    return CommitWrite(doc, aecProp, args);
                default:
                    throw new ArgumentException("Unsupported write operation '" + op + "'.");
            }
        }

        private static JObject CommitCreateDefinition(Document doc, Assembly aecProp, JObject args)
        {
            string psName = ((string)args["property_set_name"] ?? "").Trim();
            string description = ((string)args["description"] ?? "").Trim();
            bool appliesToAll = (bool?)args["applies_to_all"] ?? true;
            var appliesToArr = args["applies_to"] as JArray;
            var propsArr = args["properties"] as JArray ?? new JArray();

            Type dictType = RequireType(aecProp, "Autodesk.Aec.PropertyData.DatabaseServices.DictionaryPropertySetDefinitions");
            Type defType = RequireType(aecProp, "Autodesk.Aec.PropertyData.DatabaseServices.PropertySetDefinition");
            Type propDefType = RequireType(aecProp, "Autodesk.Aec.PropertyData.DatabaseServices.PropertyDefinition");
            Type dataTypeEnum = RequireType(aecProp, "Autodesk.Aec.PropertyData.DataType");

            int addedProps = 0;
            bool createdNew = false;

            using (doc.LockDocument())
            {
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    object dict = Activator.CreateInstance(dictType, new object[] { doc.Database });
                    DBObject defObj;

                    if (DictHas(dict, psName, tr))
                    {
                        ObjectId existingId = DictGetAt(dict, psName);
                        defObj = tr.GetObject(existingId, OpenMode.ForWrite);
                    }
                    else
                    {
                        createdNew = true;
                        defObj = (DBObject)Activator.CreateInstance(defType);
                        InvokeMethod(defObj, "SetToStandard", new object[] { doc.Database });
                        InvokeMethod(defObj, "SubSetDatabaseDefaults", new object[] { doc.Database });
                        if (!string.IsNullOrEmpty(description))
                            SetProp(defObj, "Description", description);

                        if (appliesToArr != null && appliesToArr.Count > 0)
                        {
                            var sc = new StringCollection();
                            foreach (JToken t in appliesToArr)
                            {
                                string cls = (t?.ToString() ?? "").Trim();
                                if (!string.IsNullOrEmpty(cls)) sc.Add(cls);
                            }
                            if (sc.Count > 0)
                                InvokeMethod(defObj, "SetAppliesToFilter", new object[] { sc, false });
                            else
                                SetProp(defObj, "AppliesToAll", appliesToAll);
                        }
                        else
                        {
                            SetProp(defObj, "AppliesToAll", appliesToAll);
                        }

                        InvokeMethod(dict, "AddNewRecord", new object[] { psName, defObj });
                        tr.AddNewlyCreatedDBObject(defObj, true);
                    }

                    object defsCollection = GetProp(defObj, "Definitions");
                    var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (defsCollection is IEnumerable en)
                    {
                        foreach (object d in en)
                        {
                            string n = GetProp(d, "Name") as string;
                            if (!string.IsNullOrEmpty(n)) existingNames.Add(n);
                        }
                    }

                    foreach (JToken tok in propsArr)
                    {
                        if (!(tok is JObject pSpec)) continue;
                        string propName = ((string)pSpec["name"] ?? "").Trim();
                        if (string.IsNullOrEmpty(propName) || existingNames.Contains(propName)) continue;

                        string dtStr = ((string)pSpec["data_type"] ?? "text").Trim().ToLowerInvariant();
                        object dtVal = ParseAecDataType(dataTypeEnum, dtStr);

                        object propDef = Activator.CreateInstance(propDefType);
                        InvokeMethod(propDef, "SetToStandard", new object[] { doc.Database });
                        InvokeMethod(propDef, "SubSetDatabaseDefaults", new object[] { doc.Database });
                        SetProp(propDef, "Name", propName);
                        string pDesc = ((string)pSpec["description"] ?? "").Trim();
                        if (!string.IsNullOrEmpty(pDesc))
                            SetProp(propDef, "Description", pDesc);
                        SetProp(propDef, "DataType", dtVal);

                        JToken defValTok = pSpec["default_value"];
                        if (defValTok != null && defValTok.Type != JTokenType.Null)
                            SetProp(propDef, "DefaultData", CoerceValue(defValTok, dtStr));

                        InvokeMethod(defsCollection, "Add", new object[] { propDef });
                        existingNames.Add(propName);
                        addedProps++;
                    }

                    tr.Commit();
                }

                // Post-commit re-read verification
                JObject verifiedDef = null;
                using (Transaction verifyTr = doc.Database.TransactionManager.StartTransaction())
                {
                    object dict = Activator.CreateInstance(dictType, new object[] { doc.Database });
                    if (DictHas(dict, psName, verifyTr))
                    {
                        ObjectId id = DictGetAt(dict, psName);
                        DBObject defObj = verifyTr.GetObject(id, OpenMode.ForRead);
                        verifiedDef = SerializeDefinition(defObj);
                    }
                    verifyTr.Commit();
                }

                return new JObject
                {
                    ["operation"] = "create_definition",
                    ["property_set_name"] = psName,
                    ["created_new"] = createdNew,
                    ["properties_added"] = addedProps,
                    ["definition"] = verifiedDef,
                    ["verification_state"] = verifiedDef != null ? "verified" : "failed"
                };
            }
        }

        private static JObject CommitAttachOrDetach(Document doc, Assembly aecProp, JObject args, bool detach)
        {
            string psName = ((string)args["property_set_name"] ?? "").Trim();
            var handles = args["handles"] as JArray ?? new JArray();

            Type dictType = RequireType(aecProp, "Autodesk.Aec.PropertyData.DatabaseServices.DictionaryPropertySetDefinitions");
            Type pdsType = RequireType(aecProp, "Autodesk.Aec.PropertyData.DatabaseServices.PropertyDataServices");
            MethodInfo getPsetsMethod = FindGetPropertySetsMethod(pdsType);
            MethodInfo addPsetMethod = FindAddOrRemovePropertySetMethod(pdsType, "AddPropertySet");
            MethodInfo removePsetMethod = FindAddOrRemovePropertySetMethod(pdsType, "RemovePropertySet");

            var affected = new JArray();
            var skipped = new JArray();
            var errors = new JArray();

            using (doc.LockDocument())
            {
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    object dict = Activator.CreateInstance(dictType, new object[] { doc.Database });
                    if (!DictHas(dict, psName, tr))
                        throw new InvalidOperationException("Property Set Definition '" + psName + "' does not exist.");

                    ObjectId defId = DictGetAt(dict, psName);

                    foreach (JToken tok in handles)
                    {
                        string h = (tok?.ToString() ?? "").Trim();
                        if (!TryResolveHandle(doc.Database, h, out ObjectId oid) || oid.IsErased)
                        {
                            errors.Add("Handle not found: " + h);
                            continue;
                        }

                        try
                        {
                            DBObject obj = tr.GetObject(oid, OpenMode.ForWrite);
                            ObjectId existingPsetId = FindAttachedPropertySet(tr, obj, getPsetsMethod, psName);

                            if (!detach)
                            {
                                if (!existingPsetId.IsNull)
                                {
                                    skipped.Add(h);
                                    continue;
                                }
                                addPsetMethod.Invoke(null, new object[] { obj, defId });
                                affected.Add(h);
                            }
                            else
                            {
                                if (existingPsetId.IsNull)
                                {
                                    skipped.Add(h);
                                    continue;
                                }
                                if (removePsetMethod != null)
                                {
                                    removePsetMethod.Invoke(null, new object[] { obj, defId });
                                }
                                else
                                {
                                    DBObject psObj = tr.GetObject(existingPsetId, OpenMode.ForWrite);
                                    psObj.Erase();
                                }
                                affected.Add(h);
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add(h + ": " + (ex.InnerException?.Message ?? ex.Message));
                        }
                    }

                    tr.Commit();
                }

                // Post-commit re-read verification
                int verified = 0;
                using (Transaction verifyTr = doc.Database.TransactionManager.StartTransaction())
                {
                    foreach (JToken tok in affected)
                    {
                        string h = tok.ToString();
                        if (!TryResolveHandle(doc.Database, h, out ObjectId oid) || oid.IsErased) continue;
                        DBObject obj = verifyTr.GetObject(oid, OpenMode.ForRead);
                        ObjectId psetId = FindAttachedPropertySet(verifyTr, obj, getPsetsMethod, psName);
                        if ((!detach && !psetId.IsNull) || (detach && psetId.IsNull))
                            verified++;
                    }
                    verifyTr.Commit();
                }

                return new JObject
                {
                    ["operation"] = detach ? "detach" : "attach",
                    ["property_set_name"] = psName,
                    ["affected_count"] = affected.Count,
                    ["verified_count"] = verified,
                    ["skipped_count"] = skipped.Count,
                    ["affected_handles"] = affected,
                    ["errors"] = errors,
                    ["verification_state"] = verified == affected.Count && errors.Count == 0 ? "verified" : "partial"
                };
            }
        }

        private static JObject CommitWrite(Document doc, Assembly aecProp, JObject args)
        {
            bool autoAttach = (bool?)args["auto_attach"] ?? true;
            var items = NormalizeWriteItems(args);

            Type dictType = RequireType(aecProp, "Autodesk.Aec.PropertyData.DatabaseServices.DictionaryPropertySetDefinitions");
            Type pdsType = RequireType(aecProp, "Autodesk.Aec.PropertyData.DatabaseServices.PropertyDataServices");
            MethodInfo getPsetsMethod = FindGetPropertySetsMethod(pdsType);
            MethodInfo addPsetMethod = FindAddOrRemovePropertySetMethod(pdsType, "AddPropertySet");

            var updatedTargets = new List<WriteTarget>();
            var errors = new JArray();
            int propsWritten = 0;

            using (doc.LockDocument())
            {
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    object dict = Activator.CreateInstance(dictType, new object[] { doc.Database });
                    var defCache = new Dictionary<string, (ObjectId DefId, Dictionary<string, (int PropId, string DataType)> Props)>(StringComparer.OrdinalIgnoreCase);

                    foreach (WriteTarget target in items)
                    {
                        if (!TryResolveHandle(doc.Database, target.Handle, out ObjectId oid) || oid.IsErased)
                        {
                            errors.Add("Handle not found: " + target.Handle);
                            continue;
                        }

                        if (!defCache.TryGetValue(target.PropertySetName, out var defInfo))
                        {
                            if (!DictHas(dict, target.PropertySetName, tr))
                            {
                                errors.Add("Property Set Definition not found: " + target.PropertySetName);
                                continue;
                            }
                            ObjectId defId = DictGetAt(dict, target.PropertySetName);
                            DBObject defObj = tr.GetObject(defId, OpenMode.ForRead);
                            defInfo = (defId, BuildPropertyMetaMap(defObj));
                            defCache[target.PropertySetName] = defInfo;
                        }

                        try
                        {
                            DBObject entObj = tr.GetObject(oid, OpenMode.ForWrite);
                            ObjectId psetId = FindAttachedPropertySet(tr, entObj, getPsetsMethod, target.PropertySetName);
                            if (psetId.IsNull)
                            {
                                if (!autoAttach)
                                {
                                    errors.Add(target.Handle + ": Property Set '" + target.PropertySetName + "' is not attached (set auto_attach=true to attach).");
                                    continue;
                                }
                                addPsetMethod.Invoke(null, new object[] { entObj, defInfo.DefId });
                                psetId = FindAttachedPropertySet(tr, entObj, getPsetsMethod, target.PropertySetName);
                                if (psetId.IsNull)
                                {
                                    errors.Add(target.Handle + ": Failed to attach Property Set '" + target.PropertySetName + "'.");
                                    continue;
                                }
                            }

                            DBObject psetObj = tr.GetObject(psetId, OpenMode.ForWrite);
                            MethodInfo setAtMethod = FindSetAtMethod(psetObj.GetType());
                            if (setAtMethod == null)
                                throw new InvalidOperationException("PropertySet.SetAt(int, object) method not found.");

                            foreach (JProperty kv in target.Values.Properties())
                            {
                                int propId;
                                string dtName = "text";
                                if (defInfo.Props.TryGetValue(kv.Name, out var meta))
                                {
                                    propId = meta.PropId;
                                    dtName = meta.DataType;
                                }
                                else
                                {
                                    object idRes = InvokeMethod(psetObj, "PropertyNameToId", new object[] { kv.Name });
                                    if (idRes == null)
                                    {
                                        errors.Add(target.Handle + ": Property '" + kv.Name + "' not found in '" + target.PropertySetName + "'.");
                                        continue;
                                    }
                                    propId = Convert.ToInt32(idRes);
                                }

                                object coerced = CoerceValue(kv.Value, dtName);
                                setAtMethod.Invoke(psetObj, new object[] { propId, coerced });
                                propsWritten++;
                            }

                            updatedTargets.Add(target);
                        }
                        catch (Exception ex)
                        {
                            errors.Add(target.Handle + ": " + (ex.InnerException?.Message ?? ex.Message));
                        }
                    }

                    tr.Commit();
                }

                // Post-commit re-read proof
                var verifiedItems = new JArray();
                using (Transaction verifyTr = doc.Database.TransactionManager.StartTransaction())
                {
                    foreach (WriteTarget target in updatedTargets)
                    {
                        if (!TryResolveHandle(doc.Database, target.Handle, out ObjectId oid) || oid.IsErased) continue;
                        DBObject entObj = verifyTr.GetObject(oid, OpenMode.ForRead);
                        JObject psets = ExtractEntityPropertySets(verifyTr, entObj, getPsetsMethod, target.PropertySetName);
                        verifiedItems.Add(new JObject
                        {
                            ["handle"] = target.Handle,
                            ["property_set_name"] = target.PropertySetName,
                            ["values"] = psets[target.PropertySetName] ?? new JObject()
                        });
                    }
                    verifyTr.Commit();
                }

                return new JObject
                {
                    ["operation"] = "write",
                    ["entities_updated"] = updatedTargets.Count,
                    ["properties_written"] = propsWritten,
                    ["verified_items"] = verifiedItems,
                    ["errors"] = errors,
                    ["verification_state"] = errors.Count == 0 && verifiedItems.Count == updatedTargets.Count ? "verified" : "partial"
                };
            }
        }

        // ---- Extraction & serialization helpers ----

        private static JObject SerializeDefinition(DBObject defObj)
        {
            var props = new JArray();
            object defs = GetProp(defObj, "Definitions");
            if (defs is IEnumerable en)
            {
                foreach (object pd in en)
                {
                    props.Add(new JObject
                    {
                        ["id"] = ToLong(GetProp(pd, "Id")),
                        ["name"] = GetProp(pd, "Name") as string ?? "",
                        ["description"] = GetProp(pd, "Description") as string ?? "",
                        ["data_type"] = GetProp(pd, "DataType")?.ToString() ?? "",
                        ["automatic"] = GetProp(pd, "Automatic") as bool? ?? false,
                        ["default_value"] = ToJsonToken(GetProp(pd, "DefaultData"))
                    });
                }
            }

            var appliesTo = new JArray();
            object filter = GetProp(defObj, "AppliesToFilter");
            if (filter is IEnumerable filterEn)
            {
                foreach (object f in filterEn)
                {
                    if (f != null) appliesTo.Add(f.ToString());
                }
            }

            return new JObject
            {
                ["handle"] = defObj.Handle.ToString(),
                ["name"] = GetProp(defObj, "Name") as string ?? "",
                ["description"] = GetProp(defObj, "Description") as string ?? "",
                ["applies_to_all"] = GetProp(defObj, "AppliesToAll") as bool? ?? false,
                ["is_style_definition"] = GetProp(defObj, "IsStyleDefinition") as bool? ?? false,
                ["applies_to_filter"] = appliesTo,
                ["properties"] = props
            };
        }

        private static JObject BuildEntityReadItem(DBObject obj, JObject propertySets)
        {
            var item = new JObject
            {
                ["handle"] = obj.Handle.ToString(),
                ["type"] = obj.GetType().Name,
                ["property_sets"] = propertySets
            };
            if (obj is Entity ent)
                item["layer"] = ent.Layer;
            return item;
        }

        private static JObject ExtractEntityPropertySets(Transaction tr, DBObject obj, MethodInfo getPsetsMethod, string psetFilter)
        {
            var result = new JObject();
            ObjectIdCollection psetIds;
            try
            {
                psetIds = getPsetsMethod.Invoke(null, new object[] { obj }) as ObjectIdCollection;
            }
            catch
            {
                return result;
            }
            if (psetIds == null || psetIds.Count == 0) return result;

            foreach (ObjectId psId in psetIds)
            {
                if (psId.IsNull || psId.IsErased) continue;
                DBObject psObj = tr.GetObject(psId, OpenMode.ForRead);
                string psName = GetProp(psObj, "PropertySetDefinitionName") as string ?? "";
                if (!string.IsNullOrEmpty(psetFilter) &&
                    !string.Equals(psName, psetFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                var idToName = new Dictionary<int, string>();
                object defIdObj = GetProp(psObj, "PropertySetDefinition");
                if (defIdObj is ObjectId defId && !defId.IsNull && !defId.IsErased)
                {
                    DBObject defObj = tr.GetObject(defId, OpenMode.ForRead);
                    if (GetProp(defObj, "Definitions") is IEnumerable defEn)
                    {
                        foreach (object pd in defEn)
                        {
                            object pid = GetProp(pd, "Id");
                            string pn = GetProp(pd, "Name") as string;
                            if (pid != null && !string.IsNullOrEmpty(pn))
                                idToName[Convert.ToInt32(pid)] = pn;
                        }
                    }
                }

                var propsObj = new JObject();
                object psDataCol = GetProp(psObj, "PropertySetData");
                if (psDataCol is IEnumerable dataEn)
                {
                    foreach (object item in dataEn)
                    {
                        object idVal = GetProp(item, "Id");
                        int propId = idVal != null ? Convert.ToInt32(idVal) : -1;
                        string propName = null;
                        if (propId >= 0 && idToName.TryGetValue(propId, out string mapped))
                            propName = mapped;
                        if (string.IsNullOrEmpty(propName) && propId >= 0)
                            propName = InvokeMethod(psObj, "PropertyIdToName", new object[] { propId }) as string;
                        if (string.IsNullOrEmpty(propName))
                            propName = "Property_" + propId;

                        object val = InvokeMethod(item, "GetData", Array.Empty<object>()) ?? GetProp(item, "Data");
                        propsObj[propName] = ToJsonToken(val);
                    }
                }

                result[psName] = propsObj;
            }

            return result;
        }

        private static ObjectId FindAttachedPropertySet(Transaction tr, DBObject obj, MethodInfo getPsetsMethod, string psName)
        {
            try
            {
                ObjectIdCollection ids = getPsetsMethod.Invoke(null, new object[] { obj }) as ObjectIdCollection;
                if (ids == null) return ObjectId.Null;
                foreach (ObjectId psId in ids)
                {
                    if (psId.IsNull || psId.IsErased) continue;
                    DBObject psObj = tr.GetObject(psId, OpenMode.ForRead);
                    string n = GetProp(psObj, "PropertySetDefinitionName") as string ?? "";
                    if (string.Equals(n, psName, StringComparison.OrdinalIgnoreCase))
                        return psId;
                }
            }
            catch { }
            return ObjectId.Null;
        }

        private static Dictionary<string, (int PropId, string DataType)> BuildPropertyMetaMap(DBObject defObj)
        {
            var map = new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase);
            if (GetProp(defObj, "Definitions") is IEnumerable en)
            {
                foreach (object pd in en)
                {
                    string n = GetProp(pd, "Name") as string;
                    object id = GetProp(pd, "Id");
                    string dt = GetProp(pd, "DataType")?.ToString() ?? "Text";
                    if (!string.IsNullOrEmpty(n) && id != null)
                        map[n] = (Convert.ToInt32(id), dt);
                }
            }
            return map;
        }

        private sealed class WriteTarget
        {
            public string Handle;
            public string PropertySetName;
            public JObject Values;
        }

        private static List<WriteTarget> NormalizeWriteItems(JObject args)
        {
            var list = new List<WriteTarget>();
            string defaultPset = ((string)args["property_set_name"] ?? "").Trim();

            if (args["batch"] is JArray batch && batch.Count > 0)
            {
                foreach (JToken tok in batch)
                {
                    if (!(tok is JObject row)) continue;
                    string h = ((string)row["handle"] ?? "").Trim();
                    string ps = ((string)row["property_set_name"] ?? defaultPset).Trim();
                    var vals = row["values"] as JObject;
                    if (string.IsNullOrEmpty(h) || string.IsNullOrEmpty(ps) || vals == null || vals.Count == 0)
                        continue;
                    list.Add(new WriteTarget { Handle = h, PropertySetName = ps, Values = vals });
                }
                return list;
            }

            var handles = args["handles"] as JArray;
            var values = args["values"] as JObject;
            if (handles != null && !string.IsNullOrEmpty(defaultPset) && values != null && values.Count > 0)
            {
                foreach (JToken tok in handles)
                {
                    string h = (tok?.ToString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(h))
                        list.Add(new WriteTarget { Handle = h, PropertySetName = defaultPset, Values = values });
                }
            }
            return list;
        }

        // ---- Reflection & coercion helpers ----

        private static Assembly GetAecPropAssembly()
        {
            if (!_probed)
            {
                _probed = true;
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (string.Equals(asm.GetName().Name, "AecPropDataMgd", StringComparison.OrdinalIgnoreCase))
                    {
                        _aecPropAssembly = asm;
                        break;
                    }
                }
                if (_aecPropAssembly == null)
                {
                    try { _aecPropAssembly = Assembly.Load("AecPropDataMgd"); } catch { }
                }
            }
            return _aecPropAssembly;
        }

        private static Type RequireType(Assembly asm, string fullName)
        {
            Type t = asm.GetType(fullName, false);
            if (t == null)
                throw new InvalidOperationException("Required AEC Property Data type '" + fullName + "' was not found in AecPropDataMgd.");
            return t;
        }

        private static bool DictHas(object dict, string name, Transaction tr)
        {
            MethodInfo m = dict.GetType().GetMethod("Has", BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(string), typeof(Transaction) }, null);
            if (m != null)
                return (bool)m.Invoke(dict, new object[] { name, tr });

            MethodInfo m1 = dict.GetType().GetMethod("Has", BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(string) }, null);
            if (m1 != null)
                return (bool)m1.Invoke(dict, new object[] { name });

            return false;
        }

        private static ObjectId DictGetAt(object dict, string name)
        {
            MethodInfo m = dict.GetType().GetMethod("GetAt", BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(string) }, null);
            return m != null ? (ObjectId)m.Invoke(dict, new object[] { name }) : ObjectId.Null;
        }

        private static MethodInfo FindGetPropertySetsMethod(Type pdsType)
        {
            return pdsType.GetMethod("GetPropertySets", BindingFlags.Public | BindingFlags.Static, null,
                new[] { typeof(DBObject) }, null);
        }

        private static MethodInfo FindAddOrRemovePropertySetMethod(Type pdsType, string name)
        {
            return pdsType.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null,
                new[] { typeof(DBObject), typeof(ObjectId) }, null);
        }

        private static MethodInfo FindSetAtMethod(Type psetType)
        {
            return psetType.GetMethod("SetAt", BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(int), typeof(object) }, null);
        }

        private static object ParseAecDataType(Type dataTypeEnum, string dtStr)
        {
            string enumName;
            switch ((dtStr ?? "text").Trim().ToLowerInvariant())
            {
                case "int":
                case "integer":
                    enumName = "Integer";
                    break;
                case "real":
                case "double":
                case "number":
                case "float":
                    enumName = "Real";
                    break;
                case "bool":
                case "boolean":
                case "truefalse":
                    enumName = "TrueFalse";
                    break;
                default:
                    enumName = "Text";
                    break;
            }
            return Enum.Parse(dataTypeEnum, enumName, ignoreCase: true);
        }

        private static object CoerceValue(JToken token, string dataType)
        {
            if (token == null || token.Type == JTokenType.Null) return "";
            string dt = (dataType ?? "text").Trim().ToLowerInvariant();
            if (dt == "integer" || dt == "int")
            {
                if (token.Type == JTokenType.Integer) return token.Value<int>();
                if (int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv)) return iv;
                if (double.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) return (int)Math.Round(dv);
                return 0;
            }
            if (dt == "real" || dt == "double" || dt == "number" || dt == "float")
            {
                if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer) return token.Value<double>();
                if (double.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) return dv;
                return 0.0;
            }
            if (dt == "truefalse" || dt == "bool" || dt == "boolean")
            {
                if (token.Type == JTokenType.Boolean) return token.Value<bool>();
                string s = token.ToString().Trim().ToLowerInvariant();
                return s == "true" || s == "1" || s == "yes" || s == "si" || s == "sí";
            }
            return token.ToString();
        }

        private static JToken ToJsonToken(object val)
        {
            if (val == null) return JValue.CreateNull();
            if (val is bool b) return new JValue(b);
            if (val is int i) return new JValue(i);
            if (val is long l) return new JValue(l);
            if (val is double d) return double.IsNaN(d) || double.IsInfinity(d) ? JValue.CreateNull() : new JValue(Math.Round(d, 6));
            if (val is float f) return float.IsNaN(f) || float.IsInfinity(f) ? JValue.CreateNull() : new JValue(Math.Round((double)f, 6));
            return new JValue(val.ToString());
        }

        private static JToken ToLong(object val)
        {
            if (val == null) return JValue.CreateNull();
            try { return Convert.ToInt64(val); } catch { return JValue.CreateNull(); }
        }

        private static bool TryResolveHandle(Database db, string hexHandle, out ObjectId oid)
        {
            oid = ObjectId.Null;
            if (string.IsNullOrWhiteSpace(hexHandle)) return false;
            try
            {
                long raw = Convert.ToInt64(hexHandle.Trim(), 16);
                return db.TryGetObjectId(new Handle(raw), out oid);
            }
            catch { return false; }
        }

        private static int CountResolvableHandles(Database db, JArray handles)
        {
            int count = 0;
            foreach (JToken t in handles)
                if (TryResolveHandle(db, t?.ToString(), out ObjectId oid) && !oid.IsErased) count++;
            return count;
        }

        private static bool MatchesFilter(string value, string filter)
            => string.IsNullOrEmpty(filter) || (value != null && value.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);

        private static object GetProp(object obj, string name)
        {
            if (obj == null) return null;
            try { return obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj); }
            catch { return null; }
        }

        private static void SetProp(object obj, string name, object value)
        {
            if (obj == null) return;
            PropertyInfo p = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.CanWrite)
                p.SetValue(obj, value);
        }

        private static object InvokeMethod(object obj, string name, object[] args)
        {
            if (obj == null) return null;
            Type[] types = new Type[args.Length];
            for (int i = 0; i < args.Length; i++)
                types[i] = args[i]?.GetType() ?? typeof(object);

            MethodInfo m = obj.GetType().GetMethod(name, BindingFlags.Public | BindingFlags.Instance, null, types, null);
            if (m == null)
            {
                foreach (MethodInfo cand in obj.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (cand.Name != name) continue;
                    ParameterInfo[] ps = cand.GetParameters();
                    if (ps.Length != args.Length) continue;
                    bool compat = true;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        if (args[i] != null && !ps[i].ParameterType.IsAssignableFrom(args[i].GetType()))
                        {
                            compat = false;
                            break;
                        }
                    }
                    if (compat) { m = cand; break; }
                }
            }
            return m?.Invoke(obj, args);
        }
    }
}
