using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.AuditQa
{
    /*
     *    "Auditar los vinculos de 15 RVT sin abrir ni uno solo: TransmissionData manda." — Marco
     */
    [ScioTool("scio_links_audit", "audit", "Audit Revit/CAD external references across a folder or list of .rvt files WITHOUT opening them, using TransmissionData. Optionally repath links to relative paths or replace path prefixes (dry_run=true by default) (T89).", ReadOnly = false)]
    public sealed class LinksAuditCommand : IRevitCommand
    {
        [ScioParam("folder", "Optional folder containing .rvt files to scan.")]
        public string Folder { get; set; } = string.Empty;

        [ScioParam("files", "Optional explicit array of .rvt file paths.")]
        public JArray? Files { get; set; }

        [ScioParam("recursive", "Search subfolders when scanning 'folder' (default true).")]
        public bool Recursive { get; set; } = true;

        [ScioParam("repath_relative", "When true (with dry_run=false), rewrites existing link paths as PathType.Relative via TransmissionData.")]
        public bool RepathRelative { get; set; } = false;

        [ScioParam("from_prefix", "Optional path prefix to replace via TransmissionData.")]
        public string FromPrefix { get; set; } = string.Empty;

        [ScioParam("to_prefix", "Destination path prefix when from_prefix is specified.")]
        public string ToPrefix { get; set; } = string.Empty;

        [ScioParam("dry_run", "When true (default), previews TransmissionData changes without writing to .rvt files.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(LinksAuditCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var rvtFiles = CollectRvtFiles(
                request.Arguments["files"] as JArray,
                request.Arguments.Value<string>("folder"),
                request.Arguments.Value<bool?>("recursive") ?? true);

            if (rvtFiles.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_rvt_files", "Provide 'folder' or 'files' containing .rvt models.");

            bool repathRelative = request.Arguments.Value<bool?>("repath_relative") ?? false;
            string fromPrefix = (request.Arguments.Value<string>("from_prefix") ?? string.Empty).Trim();
            string toPrefix = (request.Arguments.Value<string>("to_prefix") ?? string.Empty).Trim();
            bool doRepath = repathRelative || !string.IsNullOrEmpty(fromPrefix);
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            var linksArr = new JArray();
            var errors = new JArray();
            int missingCount = 0, repathedCount = 0;

            foreach (string rvtPath in rvtFiles)
            {
                try
                {
                    ModelPath mp = ModelPathUtils.ConvertUserVisiblePathToModelPath(rvtPath);
                    TransmissionData td = TransmissionData.ReadTransmissionData(mp);
                    if (td == null) continue;

                    string modelDir = Path.GetDirectoryName(rvtPath) ?? string.Empty;
                    bool modified = false;

                    foreach (ElementId refId in td.GetAllExternalFileReferenceIds())
                    {
                        ExternalFileReference efr = td.GetLastSavedReferenceData(refId);
                        if (efr == null) continue;

                        string savedPath = string.Empty;
                        try { savedPath = ModelPathUtils.ConvertModelPathToUserVisiblePath(efr.GetPath()) ?? string.Empty; } catch { }
                        string absPath = string.Empty;
                        try { absPath = ModelPathUtils.ConvertModelPathToUserVisiblePath(efr.GetAbsolutePath()) ?? string.Empty; } catch { }

                        string checkPath = !string.IsNullOrEmpty(absPath) ? absPath : savedPath;
                        if (!string.IsNullOrEmpty(checkPath) && !Path.IsPathRooted(checkPath) && !string.IsNullOrEmpty(modelDir))
                            checkPath = Path.GetFullPath(Path.Combine(modelDir, checkPath));

                        bool exists = !string.IsNullOrEmpty(checkPath) && File.Exists(checkPath);
                        if (!exists) missingCount++;

                        var row = new JObject
                        {
                            ["model"] = Path.GetFileName(rvtPath),
                            ["model_path"] = rvtPath,
                            ["ref_type"] = efr.ExternalFileReferenceType.ToString(),
                            ["path_type"] = efr.PathType.ToString(),
                            ["saved_path"] = savedPath,
                            ["resolved_path"] = checkPath,
                            ["exists"] = exists
                        };

                        if (doRepath && efr.ExternalFileReferenceType == ExternalFileReferenceType.RevitLink)
                        {
                            string targetPath = checkPath;
                            if (!string.IsNullOrEmpty(fromPrefix) && targetPath.IndexOf(fromPrefix, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                int idx = targetPath.IndexOf(fromPrefix, StringComparison.OrdinalIgnoreCase);
                                targetPath = targetPath.Substring(0, idx) + toPrefix + targetPath.Substring(idx + fromPrefix.Length);
                            }

                            if (!string.IsNullOrEmpty(targetPath) && File.Exists(targetPath))
                            {
                                row["new_path"] = targetPath;
                                if (!dryRun)
                                {
                                    ModelPath newMp = ModelPathUtils.ConvertUserVisiblePathToModelPath(targetPath);
                                    td.SetDesiredReferenceData(refId, newMp, repathRelative ? PathType.Relative : PathType.Absolute, true);
                                    modified = true;
                                }
                                repathedCount++;
                            }
                        }

                        linksArr.Add(row);
                    }

                    if (modified && !dryRun)
                    {
                        td.IsTransmitted = true;
                        TransmissionData.WriteTransmissionData(mp, td);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(new JObject { ["model"] = Path.GetFileName(rvtPath), ["error"] = ex.Message });
                }
            }

            return ToolResponse.Success(request.RequestId, new JObject
            {
                ["dry_run"] = dryRun,
                ["models_scanned"] = rvtFiles.Count,
                ["total_links"] = linksArr.Count,
                ["missing_links"] = missingCount,
                ["repathed_links"] = repathedCount,
                ["error_count"] = errors.Count,
                ["links"] = linksArr,
                ["errors"] = errors
            }, $"Audited {rvtFiles.Count} .rvt file(s) without opening: {linksArr.Count} link(s), {missingCount} missing" + (doRepath ? $", {repathedCount} repathed." : "."));
        }

        internal static List<string> CollectRvtFiles(JArray? filesArr, string? folder, bool recursive)
        {
            var list = new List<string>();
            if (filesArr != null)
            {
                foreach (var t in filesArr)
                {
                    string p = (t?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(p) && File.Exists(p) && p.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase))
                        list.Add(Path.GetFullPath(p));
                }
            }
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (string f in Directory.EnumerateFiles(folder!, "*.rvt", opt).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    string stem = Path.GetFileNameWithoutExtension(f);
                    if (stem.Length > 5 && stem[stem.Length - 5] == '.' && int.TryParse(stem.Substring(stem.Length - 4), out _))
                        continue;
                    string full = Path.GetFullPath(f);
                    if (!list.Contains(full, StringComparer.OrdinalIgnoreCase))
                        list.Add(full);
                }
            }
            return list;
        }
    }
}
