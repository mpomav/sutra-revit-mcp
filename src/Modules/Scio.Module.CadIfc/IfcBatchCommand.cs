using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.CadIfc
{
    /*
     *    "Abrir sin vinculos, exportar IFC con mapping y PSETs, auditar proxies, cerrar." — SCIO DC
     */
    [ScioTool("scio_ifc_batch", "cad_ifc", "Batch-export multiple Revit (.rvt) files to IFC in background (unloading links on open, export_links=false, optional class_mapping_file, user_psets_file, coordinate_base) and run IfcAudit on each output (T91).", ReadOnly = false, OpenWorld = true)]
    public sealed class IfcBatchCommand : IRevitCommand
    {
        [ScioParam("files", "Optional array of .rvt file paths to export.")]
        public JArray? Files { get; set; }

        [ScioParam("input_folder", "Optional folder containing .rvt files to export.")]
        public string InputFolder { get; set; } = string.Empty;

        [ScioParam("recursive", "Search subfolders when scanning input_folder (default false).")]
        public bool Recursive { get; set; } = false;

        [ScioParam("output_folder", "Destination folder for exported .ifc files.", Required = true)]
        public string OutputFolder { get; set; } = string.Empty;

        [ScioParam("ifc_version", "IFC schema: IFC2x3 or IFC4 (default).", EnumValues = new[] { "IFC2x3", "IFC4" })]
        public string IfcVersion { get; set; } = "IFC4";

        [ScioParam("export_links", "Export linked Revit files into IFC (default false).")]
        public bool ExportLinks { get; set; } = false;

        [ScioParam("unload_links_on_open", "Close worksets/links when opening background .rvt files to speed up export (default true).")]
        public bool UnloadLinksOnOpen { get; set; } = true;

        [ScioParam("class_mapping_file", "Optional Revit IFC class mapping file (exportlayers-ifc-*.txt) (T92).")]
        public string ClassMappingFile { get; set; } = string.Empty;

        [ScioParam("user_psets_file", "Optional user-defined property sets .txt file (T92).")]
        public string UserPsetsFile { get; set; } = string.Empty;

        [ScioParam("coordinate_base", "Coordinate base: 'shared' (default), 'project', or 'survey' (T92).", EnumValues = new[] { "shared", "project", "survey" })]
        public string CoordinateBase { get; set; } = "shared";

        [ScioParam("dry_run", "When true (default), lists .rvt files that would be exported without running export.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(IfcBatchCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = Stopwatch.StartNew();
            var app = context.UiApplication?.Application
                ?? throw new InvalidOperationException("Revit Application is not available.");

            string outFolder = (request.Arguments.Value<string>("output_folder") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(outFolder))
                return ToolResponse.Refusal(request.RequestId, "missing_output_folder", "Provide 'output_folder'.");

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
                    string stem = Path.GetFileNameWithoutExtension(f);
                    if (stem.Length > 5 && stem[stem.Length - 5] == '.' && int.TryParse(stem.Substring(stem.Length - 4), out _))
                        continue;
                    string full = Path.GetFullPath(f);
                    if (!rvtFiles.Any(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase)))
                        rvtFiles.Add(full);
                }
            }

            if (rvtFiles.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_rvt_files", "No .rvt files matched 'files' or 'input_folder'.");

            string ver = (request.Arguments.Value<string>("ifc_version") ?? "IFC4").Trim();
            bool exportLinks = request.Arguments.Value<bool?>("export_links") ?? false;
            bool unloadLinks = request.Arguments.Value<bool?>("unload_links_on_open") ?? true;
            string classMap = (request.Arguments.Value<string>("class_mapping_file") ?? string.Empty).Trim();
            string userPsets = (request.Arguments.Value<string>("user_psets_file") ?? string.Empty).Trim();
            string coordBase = (request.Arguments.Value<string>("coordinate_base") ?? "shared").Trim().ToLowerInvariant();
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            if (dryRun)
            {
                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["dry_run"] = true,
                    ["output_folder"] = Path.GetFullPath(outFolder),
                    ["ifc_version"] = ver,
                    ["model_count"] = rvtFiles.Count,
                    ["models"] = new JArray(rvtFiles.Select(Path.GetFileName))
                }, $"Dry-run IFC batch: {rvtFiles.Count} model(s) ready to export.");
            }

            Directory.CreateDirectory(outFolder);
            var results = new JArray();
            int okCount = 0, failCount = 0;

            var openByPath = new Dictionary<string, Document>(StringComparer.OrdinalIgnoreCase);
            foreach (Document od in app.Documents)
            {
                if (od != null && od.IsValidObject && !od.IsLinked && !string.IsNullOrEmpty(od.PathName))
                    openByPath[Path.GetFullPath(od.PathName)] = od;
            }

            int modelIndex = 0;
            foreach (string rvtPath in rvtFiles)
            {
                var itemSw = Stopwatch.StartNew();
                Document? doc = null;
                bool openedHere = false;
                string ifcName = Path.GetFileNameWithoutExtension(rvtPath) + ".ifc";
                string fullIfc = Path.Combine(outFolder, ifcName);

                context.ReportProgress?.Invoke(new HostProgressInfo
                {
                    Phase = "opening_model",
                    CurrentFile = Path.GetFileName(rvtPath),
                    OutputPath = fullIfc,
                    ItemsCompleted = modelIndex,
                    ItemsTotal = rvtFiles.Count
                });

                try
                {
                    if (openByPath.TryGetValue(rvtPath, out var existing))
                    {
                        doc = existing;
                    }
                    else
                    {
                        var mp = ModelPathUtils.ConvertUserVisiblePathToModelPath(rvtPath);
                        var openOpts = new OpenOptions { DetachFromCentralOption = DetachFromCentralOption.DoNotDetach };
                        if (unloadLinks)
                        {
                            try { openOpts.SetOpenWorksetsConfiguration(new WorksetConfiguration(WorksetConfigurationOption.CloseAllWorksets)); } catch { }
                        }
                        doc = app.OpenDocumentFile(mp, openOpts);
                        openedHere = true;
                    }

                    var modelStats = IfcEstimateCommand.ComputeModelStats(doc);
                    context.ReportProgress?.Invoke(new HostProgressInfo
                    {
                        Phase = "exporting_ifc",
                        CurrentFile = Path.GetFileName(rvtPath),
                        OutputPath = fullIfc,
                        ElementsProcessed = modelStats.TotalElements,
                        ItemsCompleted = modelIndex,
                        ItemsTotal = rvtFiles.Count
                    });

                    var opts = new IFCExportOptions
                    {
                        FileVersion = string.Equals(ver, "IFC2x3", StringComparison.OrdinalIgnoreCase) ? IFCVersion.IFC2x3CV2 : IFCVersion.IFC4RV,
                        ExportBaseQuantities = true,
                        SpaceBoundaryLevel = 1
                    };
                    if (!string.IsNullOrEmpty(classMap) && File.Exists(classMap))
                        opts.FamilyMappingFile = Path.GetFullPath(classMap);

                    opts.AddOption("ExportInternalRevitPropertySets", "true");
                    opts.AddOption("ExportIFCCommonPropertySets", "true");
                    opts.AddOption("ExportLinkedFiles", exportLinks ? "true" : "false");
                    opts.AddOption("SitePlacement", coordBase == "project" ? "1" : (coordBase == "survey" ? "2" : "0"));
                    if (!string.IsNullOrEmpty(userPsets) && File.Exists(userPsets))
                    {
                        opts.AddOption("ExportUserDefinedPsets", "true");
                        opts.AddOption("ExportUserDefinedPsetsFileName", Path.GetFullPath(userPsets));
                    }

                    using (var tx = new Transaction(doc, "SCIO: Batch IFC Export"))
                    {
                        TransactionPipeline.AttachWarningCapture(tx);
                        tx.Start();
                        doc.Export(outFolder, ifcName, opts);
                        tx.RollBack();
                    }

                    itemSw.Stop();
                    if (File.Exists(fullIfc))
                    {
                        okCount++;
                        double sizeMb = Math.Round(new FileInfo(fullIfc).Length / (1024.0 * 1024.0), 2);
                        IfcEstimateCommand.AppendExportHistory(Path.GetFileName(rvtPath), modelStats, itemSw.ElapsedMilliseconds, sizeMb, ver);
                        var auditSummary = IfcAuditCommand.ComputeQuickAudit(fullIfc);
                        results.Add(new JObject
                        {
                            ["rvt"] = Path.GetFileName(rvtPath),
                            ["ifc_path"] = fullIfc,
                            ["size_mb"] = sizeMb,
                            ["elapsed_ms"] = itemSw.ElapsedMilliseconds,
                            ["proxy_pct"] = auditSummary["proxy_pct"],
                            ["building_elements_total"] = auditSummary["building_elements_total"],
                            ["status"] = "exported"
                        });
                    }
                    else
                    {
                        failCount++;
                        results.Add(new JObject { ["rvt"] = Path.GetFileName(rvtPath), ["status"] = "failed", ["error"] = "IFC file was not produced." });
                    }
                }
                catch (Exception ex)
                {
                    failCount++;
                    results.Add(new JObject { ["rvt"] = Path.GetFileName(rvtPath), ["status"] = "error", ["error"] = ex.Message });
                }
                finally
                {
                    modelIndex++;
                    context.ReportProgress?.Invoke(new HostProgressInfo
                    {
                        Phase = "model_done",
                        CurrentFile = Path.GetFileName(rvtPath),
                        OutputPath = fullIfc,
                        ItemsCompleted = modelIndex,
                        ItemsTotal = rvtFiles.Count
                    });
                    if (openedHere && doc != null && doc.IsValidObject)
                    {
                        try { doc.Close(false); } catch { }
                    }
                }
            }

            sw.Stop();
            return ToolResponse.Success(request.RequestId, new JObject
            {
                ["dry_run"] = false,
                ["output_folder"] = Path.GetFullPath(outFolder),
                ["total_models"] = rvtFiles.Count,
                ["exported_count"] = okCount,
                ["failed_count"] = failCount,
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["results"] = results
            }, $"IFC batch export: {okCount}/{rvtFiles.Count} exported ({failCount} failed).");
        }
    }
}
