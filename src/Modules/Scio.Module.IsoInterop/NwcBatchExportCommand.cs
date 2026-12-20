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
     *    "Solo exporta a NWC lo que cambio desde la ultima entrega; cero tiempo muerto." — Marco
     */
    [ScioTool("scio_nwc_batch_export", "interop", "Batch-export changed Revit (.rvt) models to Navisworks (.nwc) using a standard 3D view (e.g. 'SCIO_NWC'), skipping models whose existing .nwc is already newer than the .rvt unless force=true (T68).", ReadOnly = true, OpenWorld = true)]
    public sealed class NwcBatchExportCommand : IRevitCommand
    {
        [ScioParam("files", "Optional explicit array of .rvt file paths to export.")]
        public JArray? Files { get; set; }

        [ScioParam("input_folder", "Optional folder containing .rvt files to scan.")]
        public string InputFolder { get; set; } = string.Empty;

        [ScioParam("recursive", "When scanning input_folder, also search subfolders (default false).")]
        public bool Recursive { get; set; } = false;

        [ScioParam("output_folder", "Destination folder for exported .nwc files (defaults to each .rvt's folder or ~/.scio/salidas/nwc).")]
        public string OutputFolder { get; set; } = string.Empty;

        [ScioParam("view_name", "Preferred 3D view name per model (default 'SCIO_NWC'; falls back to 'Navisworks', '{3D}', or first 3D view).")]
        public string ViewName { get; set; } = "SCIO_NWC";

        [ScioParam("shared_coordinates", "Use Shared coordinates for NWC export (default true).")]
        public bool SharedCoordinates { get; set; } = true;

        [ScioParam("export_links", "Include Revit links in each exported NWC (default false for clean discipline NWCs).")]
        public bool ExportLinks { get; set; } = false;

        [ScioParam("force", "If true, re-export even when an up-to-date .nwc already exists (default false).")]
        public bool Force { get; set; } = false;

        [ScioParam("dry_run", "If true (default), reports which models need export vs would be skipped without opening/exporting.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(NwcBatchExportCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = Stopwatch.StartNew();
            var app = context.UiApplication?.Application
                ?? throw new InvalidOperationException("Revit Application is not available.");

            var rvtFiles = new List<string>();
            if (request.Arguments["files"] is JArray fArr)
            {
                foreach (var t in fArr)
                {
                    string p = (t?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(p) && File.Exists(p) && p.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase))
                        rvtFiles.Add(Path.GetFullPath(p));
                }
            }
            string inFolder = (request.Arguments.Value<string>("input_folder") ?? string.Empty).Trim();
            bool recursive = request.Arguments.Value<bool?>("recursive") ?? false;
            if (!string.IsNullOrEmpty(inFolder) && Directory.Exists(inFolder))
            {
                var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (string f in Directory.EnumerateFiles(inFolder, "*.rvt", opt).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    // Skip Revit backup files (*.0001.rvt)
                    string stem = Path.GetFileNameWithoutExtension(f);
                    if (stem.Length > 5 && stem[stem.Length - 5] == '.' && int.TryParse(stem.Substring(stem.Length - 4), out _))
                        continue;
                    string full = Path.GetFullPath(f);
                    if (!rvtFiles.Contains(full, StringComparer.OrdinalIgnoreCase))
                        rvtFiles.Add(full);
                }
            }

            if (rvtFiles.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_rvt_files", "No .rvt files found. Provide 'files' or 'input_folder'.");

            string outFolder = (request.Arguments.Value<string>("output_folder") ?? string.Empty).Trim();
            string viewName = (request.Arguments.Value<string>("view_name") ?? "SCIO_NWC").Trim();
            bool sharedCoords = request.Arguments.Value<bool?>("shared_coordinates") ?? true;
            bool exportLinks = request.Arguments.Value<bool?>("export_links") ?? false;
            bool force = request.Arguments.Value<bool?>("force") ?? false;
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            if (!string.IsNullOrEmpty(outFolder)) Directory.CreateDirectory(outFolder);

            var openDocsByPath = new Dictionary<string, Document>(StringComparer.OrdinalIgnoreCase);
            foreach (Document od in app.Documents)
            {
                if (od != null && od.IsValidObject && !od.IsLinked && !string.IsNullOrEmpty(od.PathName))
                    openDocsByPath[Path.GetFullPath(od.PathName)] = od;
            }

            var results = new JArray();
            int exported = 0, skipped = 0, failed = 0;

            int nwcIdx = 0;
            foreach (string rvtPath in rvtFiles)
            {
                nwcIdx++;
                string targetDir = string.IsNullOrEmpty(outFolder) ? (Path.GetDirectoryName(rvtPath) ?? ScioPaths.SalidasDir()) : Path.GetFullPath(outFolder);
                string baseName = Path.GetFileNameWithoutExtension(rvtPath);
                string nwcPath = Path.Combine(targetDir, baseName + ".nwc");

                DateTime rvtUtc = File.GetLastWriteTimeUtc(rvtPath);
                bool nwcExists = File.Exists(nwcPath);
                DateTime nwcUtc = nwcExists ? File.GetLastWriteTimeUtc(nwcPath) : DateTime.MinValue;
                bool upToDate = nwcExists && nwcUtc >= rvtUtc;

                if (!force && upToDate)
                {
                    skipped++;
                    results.Add(new JObject
                    {
                        ["rvt"] = Path.GetFileName(rvtPath),
                        ["nwc_path"] = nwcPath,
                        ["status"] = "skipped_up_to_date"
                    });
                    continue;
                }

                if (dryRun)
                {
                    exported++;
                    results.Add(new JObject
                    {
                        ["rvt"] = Path.GetFileName(rvtPath),
                        ["nwc_path"] = nwcPath,
                        ["status"] = nwcExists ? "would_update_stale" : "would_export_new"
                    });
                    continue;
                }

                var itemSw = Stopwatch.StartNew();
                Document? docToExport = null;
                bool openedHere = false;
                try
                {
                    if (openDocsByPath.TryGetValue(rvtPath, out var existingDoc))
                    {
                        docToExport = existingDoc;
                    }
                    else
                    {
                        var mp = ModelPathUtils.ConvertUserVisiblePathToModelPath(rvtPath);
                        var openOpts = new OpenOptions { DetachFromCentralOption = DetachFromCentralOption.DoNotDetach };
                        try { openOpts.SetOpenWorksetsConfiguration(new WorksetConfiguration(WorksetConfigurationOption.CloseAllWorksets)); } catch { }
                        docToExport = app.OpenDocumentFile(mp, openOpts);
                        openedHere = true;
                    }

                    View3D? v3d = FindExportView3D(docToExport, viewName);
                    var nwcOpts = new NavisworksExportOptions
                    {
                        Coordinates = sharedCoords ? NavisworksCoordinates.Shared : NavisworksCoordinates.Internal,
                        ConvertElementProperties = true,
                        ExportLinks = exportLinks,
                        ExportRoomAsAttribute = true,
                        ExportRoomGeometry = false
                    };
                    if (v3d != null)
                    {
                        nwcOpts.ExportScope = NavisworksExportScope.View;
                        nwcOpts.ViewId = v3d.Id;
                    }
                    else
                    {
                        nwcOpts.ExportScope = NavisworksExportScope.Model;
                    }

                    context.ReportProgress?.Invoke(new HostProgressInfo
                    {
                        Phase = "exporting_nwc",
                        CurrentFile = Path.GetFileName(rvtPath),
                        OutputPath = nwcPath,
                        ItemsCompleted = nwcIdx - 1,
                        ItemsTotal = rvtFiles.Count
                    });
                    docToExport.Export(targetDir, baseName + ".nwc", nwcOpts);
                    itemSw.Stop();
                    exported++;
                    long sizeBytes = File.Exists(nwcPath) ? new FileInfo(nwcPath).Length : 0L;
                    results.Add(new JObject
                    {
                        ["rvt"] = Path.GetFileName(rvtPath),
                        ["nwc_path"] = nwcPath,
                        ["view_used"] = v3d?.Name ?? "(entire model)",
                        ["size_mb"] = Math.Round(sizeBytes / (1024.0 * 1024.0), 2),
                        ["elapsed_ms"] = itemSw.ElapsedMilliseconds,
                        ["status"] = "exported"
                    });
                }
                catch (Exception ex)
                {
                    failed++;
                    results.Add(new JObject
                    {
                        ["rvt"] = Path.GetFileName(rvtPath),
                        ["nwc_path"] = nwcPath,
                        ["status"] = "error",
                        ["error"] = ex.Message
                    });
                }
                finally
                {
                    if (openedHere && docToExport != null && docToExport.IsValidObject)
                    {
                        try { docToExport.Close(false); } catch { }
                    }
                }
            }

            sw.Stop();
            return ToolResponse.Success(request.RequestId, new JObject
            {
                ["dry_run"] = dryRun,
                ["total_models"] = rvtFiles.Count,
                ["exported_count"] = exported,
                ["skipped_count"] = skipped,
                ["failed_count"] = failed,
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["results"] = results
            }, dryRun
                ? $"Dry-run NWC batch: {exported} to export, {skipped} already up-to-date."
                : $"NWC batch export: {exported} exported, {skipped} skipped, {failed} failed.");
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
    }
}
