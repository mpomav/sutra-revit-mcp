using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Commands
{
    internal static class CadContextCommand
    {
        public static JObject Execute(JObject args)
        {
            bool includeLayers = (bool?)args["include_layers"] ?? false;
            bool includeXrefs = (bool?)args["include_xrefs"] ?? true;
            int maxItems = Math.Max(1, Math.Min(500, (int?)args["max_items"] ?? 50));

            var layersArr = new JArray();
            var xrefsArr = new JArray();
            int layerCount = 0;
            int blockCount = 0;
            int xrefCount = 0;
            string currentLayer = "";
            string activeSpace = "Model";
            string activeLayout = "Model";
            string unitsStr = "";
            string docTitle = "";
            string docPath = "";
            bool isReadOnly = true;
            bool isSideDb = false;
            int selectionCount = 0;
            var selectionTypes = new Dictionary<string, int>(StringComparer.Ordinal);
            CadCoordKit.ScaleSanity sanity = new CadCoordKit.ScaleSanity();

            using (var scope = CadSideDbScope.Open(args))
            {
                Database db = scope.Database;
                Transaction tr = scope.Transaction;
                isSideDb = scope.IsSideDatabase;
                docTitle = scope.DrawingName;
                docPath = scope.DrawingPath;
                isReadOnly = scope.IsReadOnly;
                unitsStr = db.Insunits.ToString();
                activeSpace = db.TileMode ? "Model" : "Paper";
                if (!isSideDb)
                    activeLayout = LayoutManager.Current?.CurrentLayout ?? "";

                sanity = CadCoordKit.DetectScaleSanity(tr, db, null);
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                foreach (ObjectId lid in lt)
                {
                    var ltr = (LayerTableRecord)tr.GetObject(lid, OpenMode.ForRead);
                    layerCount++;
                    if (lid == db.Clayer) currentLayer = ltr.Name;
                    if (includeLayers && layersArr.Count < maxItems)
                    {
                        layersArr.Add(new JObject
                        {
                            ["name"] = ltr.Name,
                            ["color_aci"] = ltr.Color?.ColorIndex ?? 7,
                            ["is_off"] = ltr.IsOff,
                            ["is_frozen"] = ltr.IsFrozen,
                            ["is_locked"] = ltr.IsLocked
                        });
                    }
                }

                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                foreach (ObjectId bid in bt)
                {
                    var btr = (BlockTableRecord)tr.GetObject(bid, OpenMode.ForRead);
                    if (btr.IsLayout) continue;
                    blockCount++;
                    if (btr.IsFromExternalReference)
                    {
                        xrefCount++;
                        if (includeXrefs && xrefsArr.Count < maxItems)
                        {
                            xrefsArr.Add(new JObject
                            {
                                ["name"] = btr.Name,
                                ["path"] = btr.PathName,
                                ["status"] = btr.XrefStatus.ToString(),
                                ["is_overlay"] = btr.IsFromOverlayReference
                            });
                        }
                    }
                }

                if (!isSideDb && scope.ActiveDocument != null)
                {
                    try
                    {
                        PromptSelectionResult sel = scope.ActiveDocument.Editor.SelectImplied();
                        if (sel.Status == PromptStatus.OK && sel.Value != null)
                        {
                            selectionCount = sel.Value.Count;
                            int scanned = 0;
                            foreach (SelectedObject so in sel.Value)
                            {
                                if (so == null || scanned++ >= 200) break;
                                DBObject obj = tr.GetObject(so.ObjectId, OpenMode.ForRead);
                                string typeName = obj.GetRXClass().DxfName;
                                selectionTypes[typeName] = selectionTypes.TryGetValue(typeName, out int c) ? c + 1 : 1;
                            }
                        }
                    }
                    catch { }
                }

                scope.Complete();
            }

            var selBreakdown = new JObject();
            foreach (var kv in selectionTypes) selBreakdown[kv.Key] = kv.Value;

            bool c3dLoaded = Civil3DInspectCommand.IsCivil3DLoaded();
            string coordSystem = isSideDb ? "" : Civil3DInspectCommand.TryReadCoordinateSystem();

            var openDocs = CadDocResolver.ListOpenDocuments();
            var result = new JObject
            {
                ["host"] = c3dLoaded ? "civil3d" : "autocad",
                ["civil3d_loaded"] = c3dLoaded,
                ["is_side_database"] = isSideDb,
                ["document_title"] = docTitle,
                ["document_path"] = docPath,
                ["is_read_only"] = isReadOnly,
                ["open_documents_count"] = openDocs.Count,
                ["open_documents"] = openDocs,
                ["units"] = unitsStr,
                ["source_units"] = unitsStr,
                ["coordinate_system"] = coordSystem,
                ["active_space"] = activeSpace,
                ["active_layout"] = activeLayout,
                ["current_layer"] = currentLayer,
                ["layer_count"] = layerCount,
                ["block_count"] = blockCount,
                ["xref_count"] = xrefCount,
                ["selection_count"] = selectionCount,
                ["selection_types"] = selBreakdown
            };

            if (includeLayers) result["layers"] = layersArr;
            if (includeXrefs) result["xrefs"] = xrefsArr;
            if (c3dLoaded) result["civil3d_summary"] = Civil3DInspectCommand.BuildSummary();
            if (!string.IsNullOrEmpty(sanity.Warning))
            {
                result["units_warning"] = sanity.Warning;
                result["suspected_units"] = sanity.SuspectedUnits;
            }

            return result;
        }
    }
}
