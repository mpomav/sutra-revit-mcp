using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.AuditQa
{
    /*
     *    "Nunca borres en entrega: mueve a _to_delete y protege todo lo vinculado." — Marco
     */
    [ScioTool("scio_delivery_cleanup", "audit", "Safely quarantine delivery clutter (Revit backups *.000N.rvt, *_Conflict.nwf, temp CSVs, root duplicates) into '_to_delete' without ever deleting files. Protects any file referenced as a Revit link via TransmissionData (T90).", ReadOnly = false)]
    public sealed class DeliveryCleanupCommand : IRevitCommand
    {
        [ScioParam("folder", "Root delivery folder to clean.", Required = true)]
        public string Folder { get; set; } = string.Empty;

        [ScioParam("patterns", "Optional array of glob patterns to quarantine (defaults to ['*.000*.rvt', '*_Conflict.nwf', '*.slog', '*.tmp']).")]
        public JArray? Patterns { get; set; }

        [ScioParam("include_root_duplicates", "When true (default), flags files in the delivery root that also exist inside subfolders.")]
        public bool IncludeRootDuplicates { get; set; } = true;

        [ScioParam("quarantine_dir", "Quarantine subfolder name inside 'folder' (default '_to_delete').")]
        public string QuarantineDir { get; set; } = "_to_delete";

        [ScioParam("dry_run", "When true (default), previews files that would be moved without touching disk.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(DeliveryCleanupCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            string folder = (request.Arguments.Value<string>("folder") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                return ToolResponse.Refusal(request.RequestId, "folder_not_found", $"Delivery folder not found: '{folder}'.");

            folder = Path.GetFullPath(folder);
            string qName = (request.Arguments.Value<string>("quarantine_dir") ?? "_to_delete").Trim();
            string qRoot = Path.Combine(folder, qName);
            bool includeRootDups = request.Arguments.Value<bool?>("include_root_duplicates") ?? true;
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            var patterns = new List<string>();
            if (request.Arguments["patterns"] is JArray pArr && pArr.Count > 0)
            {
                foreach (var t in pArr) { string s = (t?.ToString() ?? string.Empty).Trim(); if (!string.IsNullOrEmpty(s)) patterns.Add(s); }
            }
            else
            {
                patterns.AddRange(new[] { "*.000*.rvt", "*_Conflict.nwf", "*.slog", "*.tmp" });
            }

            // 1. Protect all files referenced by any RVT in the delivery via TransmissionData
            var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rvt in LinksAuditCommand.CollectRvtFiles(null, folder, recursive: true))
            {
                if (rvt.StartsWith(qRoot, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var td = TransmissionData.ReadTransmissionData(ModelPathUtils.ConvertUserVisiblePathToModelPath(rvt));
                    if (td == null) continue;
                    string mDir = Path.GetDirectoryName(rvt) ?? folder;
                    foreach (ElementId refId in td.GetAllExternalFileReferenceIds())
                    {
                        var efr = td.GetLastSavedReferenceData(refId);
                        if (efr == null) continue;
                        string p = string.Empty;
                        try { p = ModelPathUtils.ConvertModelPathToUserVisiblePath(efr.GetAbsolutePath()) ?? string.Empty; } catch { }
                        if (!string.IsNullOrEmpty(p))
                        {
                            if (!Path.IsPathRooted(p)) p = Path.GetFullPath(Path.Combine(mDir, p));
                            protectedPaths.Add(Path.GetFullPath(p));
                        }
                    }
                }
                catch { }
            }

            // 2. Collect candidate files
            var candidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rxList = patterns.Select(GlobToRegex).ToList();
            var backupRegex = new Regex(@"\.\d{4}\.rvt$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

            var allFiles = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Select(Path.GetFullPath)
                .Where(f => !f.StartsWith(qRoot, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (string f in allFiles)
            {
                string fn = Path.GetFileName(f);
                if (backupRegex.IsMatch(fn) || rxList.Any(rx => rx.IsMatch(fn)))
                    candidates[f] = "pattern_match";
            }

            if (includeRootDups)
            {
                var subNames = new HashSet<string>(
                    allFiles.Where(f => !string.Equals(Path.GetDirectoryName(f), folder, StringComparison.OrdinalIgnoreCase))
                            .Select(Path.GetFileName),
                    StringComparer.OrdinalIgnoreCase);
                foreach (string f in allFiles.Where(f => string.Equals(Path.GetDirectoryName(f), folder, StringComparison.OrdinalIgnoreCase)))
                {
                    if (subNames.Contains(Path.GetFileName(f)) && !candidates.ContainsKey(f))
                        candidates[f] = "root_duplicate";
                }
            }

            // 3. Move or preview
            var moved = new JArray();
            var skippedProtected = new JArray();
            var errors = new JArray();

            foreach (var kv in candidates.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                string src = kv.Key;
                if (protectedPaths.Contains(src))
                {
                    skippedProtected.Add(src);
                    continue;
                }

                string rel = src.Substring(folder.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string dst = Path.Combine(qRoot, rel);

                if (dryRun)
                {
                    moved.Add(new JObject { ["source"] = src, ["destination"] = dst, ["reason"] = kv.Value });
                    continue;
                }

                try
                {
                    string? dstDir = Path.GetDirectoryName(dst);
                    if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);
                    if (File.Exists(dst)) dst = Path.Combine(dstDir ?? qRoot, $"{Path.GetFileNameWithoutExtension(dst)}_{DateTime.Now:HHmmss}{Path.GetExtension(dst)}");
                    File.Move(src, dst);
                    moved.Add(new JObject { ["source"] = src, ["destination"] = dst, ["reason"] = kv.Value });
                }
                catch (Exception ex)
                {
                    errors.Add(new JObject { ["source"] = src, ["error"] = ex.Message });
                }
            }

            return ToolResponse.Success(request.RequestId, new JObject
            {
                ["dry_run"] = dryRun,
                ["folder"] = folder,
                ["quarantine_dir"] = qRoot,
                ["candidate_count"] = candidates.Count,
                ["moved_or_planned_count"] = moved.Count,
                ["protected_skipped_count"] = skippedProtected.Count,
                ["error_count"] = errors.Count,
                ["items"] = moved,
                ["protected_skipped"] = skippedProtected,
                ["errors"] = errors
            }, dryRun
                ? $"Dry-run cleanup: {moved.Count} file(s) would move to '{qName}', {skippedProtected.Count} protected by Revit links."
                : $"Moved {moved.Count} file(s) to '{qName}' ({skippedProtected.Count} protected, {errors.Count} errors).");
        }

        private static Regex GlobToRegex(string glob)
        {
            string rx = "^" + Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return new Regex(rx, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }
    }
}
