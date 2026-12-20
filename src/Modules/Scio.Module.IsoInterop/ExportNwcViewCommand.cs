using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.IsoInterop
{
    /*
     *    "NWC limpio desde vista 3D con CAD ocultos por defecto, sin repetir scripts." — SCIO DC
     */
    [ScioTool("scio_export_nwc_view", "interop", "Export the active Revit model to Navisworks (.nwc) using view scope with imported/linked CAD hidden by default (non-destructive rollback after export), shared coordinates, and live scio_health progress (R3).", ReadOnly = false, OpenWorld = true)]
    public sealed class ExportNwcViewCommand : IRevitCommand
    {
        [ScioParam("target_document", "Optional document title or path substring when multiple documents are open.")]
        public string TargetDocument { get; set; } = string.Empty;

        [ScioParam("output_folder", "Destination folder for the exported .nwc file (defaults to model folder or ~/.scio/salidas/nwc).")]
        public string OutputFolder { get; set; } = string.Empty;

        [ScioParam("file_name", "Optional output .nwc file name (defaults to <DocumentTitle>.nwc).")]
        public string FileName { get; set; } = string.Empty;

        [ScioParam("view_name", "Preferred 3D view name (default 'SCIO_NWC'; falls back to Navisworks, {3D}, or first non-template 3D view).")]
        public string ViewName { get; set; } = "SCIO_NWC";

        [ScioParam("hide_cad", "Temporarily hide all imported/linked CAD instances in the export view before exporting NWC, then roll back non-destructively (default true).")]
        public bool HideCad { get; set; } = true;

        [ScioParam("shared_coordinates", "Use Shared coordinates for NWC export (default true).")]
        public bool SharedCoordinates { get; set; } = true;

        [ScioParam("export_links", "Include linked Revit files in the exported NWC (default false).")]
        public bool ExportLinks { get; set; } = false;

        [ScioParam("convert_element_properties", "Convert Revit element properties into Navisworks properties (default true).")]
        public bool ConvertElementProperties { get; set; } = true;

        [ScioParam("divide_file_into_levels", "Divide exported NWC hierarchy by Revit levels (default true).")]
        public bool DivideFileIntoLevels { get; set; } = true;

        [ScioParam("dry_run", "When true (default), previews the resolved 3D view, CAD count to hide, and target .nwc path without exporting.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(ExportNwcViewCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = Stopwatch.StartNew();
            string? targetDoc = request.TargetDocument ?? request.Arguments.Value<string>("target_document");
            Document doc = context.RequireActiveDocument(targetDoc);

            string viewName = (request.Arguments.Value<string>("view_name") ?? "SCIO_NWC").Trim();
            bool hideCad = request.Arguments.Value<bool?>("hide_cad") ?? true;
            bool sharedCoords = request.Arguments.Value<bool?>("shared_coordinates") ?? true;
            bool exportLinks = request.Arguments.Value<bool?>("export_links") ?? false;
            bool convertProps = request.Arguments.Value<bool?>("convert_element_properties") ?? true;
            bool divideLevels = request.Arguments.Value<bool?>("divide_file_into_levels") ?? true;
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            string rawOutFolder = (request.Arguments.Value<string>("output_folder") ?? string.Empty).Trim();
            string outFolder = !string.IsNullOrEmpty(rawOutFolder)
                ? Path.GetFullPath(rawOutFolder)
                : (!string.IsNullOrEmpty(doc.PathName)
                    ? (Path.GetDirectoryName(doc.PathName) ?? ScioPaths.SalidasDir())
                    : ScioPaths.SalidasDir());

            string rawFileName = (request.Arguments.Value<string>("file_name") ?? string.Empty).Trim();
            string baseName = !string.IsNullOrEmpty(rawFileName)
                ? Path.GetFileNameWithoutExtension(rawFileName)
                : (!string.IsNullOrEmpty(doc.PathName)
                    ? Path.GetFileNameWithoutExtension(doc.PathName)
                    : SanitizeFileName(doc.Title));
            string nwcFileName = baseName + ".nwc";
            string fullNwcPath = Path.Combine(outFolder, nwcFileName);

            View3D? v3d = FindExportView3D(doc, viewName);
            if (v3d == null)
                return ToolResponse.Refusal(request.RequestId, "no_3d_view", "No non-template orthographic 3D view found in the active document.");

            var visibleCadIds = new List<ElementId>();
            if (hideCad)
            {
                var imports = new FilteredElementCollector(doc, v3d.Id)
                    .OfClass(typeof(ImportInstance))
                    .WhereElementIsNotElementType()
                    .ToElementIds();
                foreach (ElementId id in imports)
                {
                    Element? el = doc.GetElement(id);
                    if (el != null && el.CanBeHidden(v3d))
                        visibleCadIds.Add(id);
                }
            }

            if (dryRun)
            {
                sw.Stop();
                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["dry_run"] = true,
                    ["document"] = doc.Title,
                    ["view_used"] = v3d.Name,
                    ["view_id"] = IdCompat.ToInt64(v3d.Id),
                    ["nwc_path"] = fullNwcPath,
                    ["hide_cad"] = hideCad,
                    ["cad_instances_to_hide"] = visibleCadIds.Count,
                    ["shared_coordinates"] = sharedCoords,
                    ["export_links"] = exportLinks,
                    ["cancellable"] = false,
                    ["elapsed_ms"] = sw.ElapsedMilliseconds
                }, $"Dry-run NWC view export: '{v3d.Name}' -> '{nwcFileName}' ({visibleCadIds.Count} CAD instance(s) will be hidden).");
            }

            Directory.CreateDirectory(outFolder);

            int visibleElementCount = 0;
            try
            {
                visibleElementCount = new FilteredElementCollector(doc, v3d.Id)
                    .WhereElementIsNotElementType()
                    .GetElementCount();
            }
            catch { }

            context.ReportProgress?.Invoke(new HostProgressInfo
            {
                Phase = "exporting_nwc",
                CurrentFile = doc.Title,
                OutputPath = fullNwcPath,
                ElementsProcessed = visibleElementCount,
                ItemsCompleted = 0,
                ItemsTotal = 1
            });

            var nwcOpts = new NavisworksExportOptions
            {
                ExportScope = NavisworksExportScope.View,
                ViewId = v3d.Id,
                Coordinates = sharedCoords ? NavisworksCoordinates.Shared : NavisworksCoordinates.Internal,
                ConvertElementProperties = convertProps,
                ExportLinks = exportLinks,
                ExportRoomAsAttribute = true,
                ExportRoomGeometry = false,
                DivideFileIntoLevels = divideLevels
            };

            int hiddenCadApplied = 0;
            if (hideCad && visibleCadIds.Count > 0)
            {
                using (var tg = new TransactionGroup(doc, "SCIO: Temporary Hide CAD for NWC Export"))
                {
                    tg.Start();
                    try
                    {
                        using (var tx = new Transaction(doc, "SCIO: Hide CAD Imports"))
                        {
                            tx.Start();
                            v3d.HideElements(visibleCadIds);
                            hiddenCadApplied = visibleCadIds.Count;
                            tx.Commit();
                        }
                        doc.Export(outFolder, nwcFileName, nwcOpts);
                    }
                    finally
                    {
                        // Non-destructive rollback restores exact original view visibility
                        try { tg.RollBack(); } catch { }
                    }
                }
            }
            else
            {
                doc.Export(outFolder, nwcFileName, nwcOpts);
            }

            sw.Stop();
            bool exists = File.Exists(fullNwcPath);
            long sizeBytes = exists ? new FileInfo(fullNwcPath).Length : 0L;

            context.ReportProgress?.Invoke(new HostProgressInfo
            {
                Phase = "nwc_done",
                CurrentFile = doc.Title,
                OutputPath = fullNwcPath,
                ElementsProcessed = visibleElementCount,
                ItemsCompleted = 1,
                ItemsTotal = 1,
                BytesWritten = sizeBytes
            });

            if (!exists)
                return ToolResponse.Failure(request.RequestId, "nwc_not_produced", $"Navisworks exporter completed without producing '{fullNwcPath}'. Verify the Navisworks NWC Exporter add-in is installed.");

            return ToolResponse.Success(request.RequestId, new JObject
            {
                ["dry_run"] = false,
                ["document"] = doc.Title,
                ["view_used"] = v3d.Name,
                ["view_id"] = IdCompat.ToInt64(v3d.Id),
                ["nwc_path"] = fullNwcPath,
                ["hide_cad"] = hideCad,
                ["cad_instances_hidden"] = hiddenCadApplied,
                ["visible_elements"] = visibleElementCount,
                ["size_bytes"] = sizeBytes,
                ["size_mb"] = Math.Round(sizeBytes / (1024.0 * 1024.0), 2),
                ["elapsed_ms"] = sw.ElapsedMilliseconds
            }, $"Exported NWC '{nwcFileName}' from view '{v3d.Name}' ({Math.Round(sizeBytes / (1024.0 * 1024.0), 2)} MB, {hiddenCadApplied} CAD hidden).");
        }

        private static View3D? FindExportView3D(Document doc, string preferredName)
        {
            var views = new FilteredElementCollector(doc)
                .OfClass(typeof(View3D))
                .Cast<View3D>()
                .Where(v => !v.IsTemplate && !v.IsPerspective)
                .ToList();
            if (views.Count == 0) return null;

            return views.FirstOrDefault(v => string.Equals(v.Name, preferredName, StringComparison.OrdinalIgnoreCase))
                ?? views.FirstOrDefault(v => v.Name.IndexOf("NWC", StringComparison.OrdinalIgnoreCase) >= 0)
                ?? views.FirstOrDefault(v => v.Name.IndexOf("Navisworks", StringComparison.OrdinalIgnoreCase) >= 0)
                ?? views.FirstOrDefault(v => string.Equals(v.Name, "{3D}", StringComparison.OrdinalIgnoreCase))
                ?? views[0];
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "model";
            var invalid = Path.GetInvalidFileNameChars();
            return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        }
    }
}
