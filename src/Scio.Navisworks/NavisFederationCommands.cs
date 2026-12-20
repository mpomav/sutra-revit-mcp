using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Navisworks.Api;
using Newtonsoft.Json.Linq;

namespace Scio.Navisworks
{
    /*
     *    "Federar 15 modelos a mano toma una hora; con Sutra es un comando." — Marco / SCIO DC
     */
    /// <summary>
    /// T69 (scio_navis_federate) and T70 (scio_navis_model_audit) handlers for Navisworks Manage.
    /// </summary>
    internal static class NavisFederationCommands
    {
        public static JObject Federate(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            string op = ((string)args["operation"] ?? (string)args["action"] ?? "status").Trim().ToLowerInvariant();
            var appended = new JArray();
            var merged = new JArray();
            var errors = new JArray();

            if (op == "append" || op == "all")
            {
                if (args["append_files"] is JArray files)
                {
                    foreach (var t in files)
                    {
                        string p = (t?.ToString() ?? string.Empty).Trim();
                        if (string.IsNullOrEmpty(p) || !File.Exists(p))
                        {
                            errors.Add($"File not found for append: '{p}'");
                            continue;
                        }
                        try
                        {
                            doc.AppendFile(Path.GetFullPath(p));
                            appended.Add(Path.GetFullPath(p));
                        }
                        catch (Exception ex) { errors.Add($"Append '{p}': {ex.Message}"); }
                    }
                }
            }

            if (op == "merge" || op == "all")
            {
                if (args["merge_files"] is JArray mfiles)
                {
                    foreach (var t in mfiles)
                    {
                        string p = (t?.ToString() ?? string.Empty).Trim();
                        if (string.IsNullOrEmpty(p) || !File.Exists(p))
                        {
                            errors.Add($"File not found for merge: '{p}'");
                            continue;
                        }
                        try
                        {
                            doc.MergeFile(Path.GetFullPath(p));
                            merged.Add(Path.GetFullPath(p));
                        }
                        catch (Exception ex) { errors.Add($"Merge '{p}': {ex.Message}"); }
                    }
                }
            }

            bool refreshed = false;
            string refreshNote = string.Empty;
            if (op == "refresh" || op == "all")
            {
                refreshed = TryRefreshDocument(doc, out refreshNote);
            }

            string savedNwf = string.Empty;
            int runningNavisYear = typeof(Document).Assembly.GetName().Version.Major + 2003;
            bool confirmVersionUpgrade = (bool?)args["confirm_version_upgrade"] ?? false;
            string versionWarning = string.Empty;
            if (op == "save_nwf" || op == "all")
            {
                string nwfPath = ((string)args["nwf_path"] ?? string.Empty).Trim();
                string targetSavePath = !string.IsNullOrEmpty(nwfPath)
                    ? Path.GetFullPath(nwfPath)
                    : (op == "save_nwf" && !string.IsNullOrEmpty(doc.FileName) ? doc.FileName : string.Empty);

                if (!string.IsNullOrEmpty(targetSavePath))
                {
                    int? existingYear = TryDetectNwfFileYear(targetSavePath);
                    if (existingYear.HasValue && existingYear.Value != runningNavisYear && !confirmVersionUpgrade)
                    {
                        throw new InvalidOperationException(
                            $"version_upgrade_confirmation_required: '{Path.GetFileName(targetSavePath)}' was created in Navisworks {existingYear.Value}, " +
                            $"but the active session is Navisworks {runningNavisYear}. Saving will upgrade the file format to {runningNavisYear} (irreversible for older versions). " +
                            $"Re-run with confirm_version_upgrade: true or save to a new nwf_path.");
                    }
                    if (existingYear.HasValue && existingYear.Value != runningNavisYear)
                    {
                        versionWarning = $"Upgraded NWF from Navisworks {existingYear.Value} to {runningNavisYear} (confirmed).";
                    }
                    else
                    {
                        versionWarning = $"Saved in Navisworks {runningNavisYear} format.";
                    }

                    string dir = Path.GetDirectoryName(targetSavePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    doc.SaveFile(targetSavePath);
                    savedNwf = targetSavePath;
                }
            }

            string publishedNwd = string.Empty;
            long publishedBytes = 0;
            if (op == "publish_nwd" || op == "all")
            {
                string nwdPath = ((string)args["nwd_path"] ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(nwdPath))
                {
                    string full = Path.GetFullPath(nwdPath);
                    string dir = Path.GetDirectoryName(full);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    var pub = new PublishProperties
                    {
                        Title = (string)args["title"] ?? doc.Title ?? Path.GetFileNameWithoutExtension(full),
                        Author = (string)args["author"] ?? "SCIO DC / Sutra",
                        Comments = (string)args["comments"] ?? "Published by Sutra Navisworks MCP",
                        AllowResave = (bool?)args["allow_resave"] ?? true,
                        EmbedDatabaseProperties = (bool?)args["embed_database_properties"] ?? false
                    };
                    bool embedTex = (bool?)args["embed_textures"] ?? true;
                    try { typeof(PublishProperties).GetProperty("EmbedTextures")?.SetValue(pub, embedTex, null); } catch { }

                    string pwd = ((string)args["password"] ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(pwd)) pub.SetPassword(pwd);
                    int? expDays = (int?)args["expiry_days"];
                    if (expDays.HasValue && expDays.Value > 0)
                        pub.ExpiryDate = DateTime.UtcNow.AddDays(expDays.Value);

                    InvokePublishFileCompat(doc, full, pub, embedTex);
                    publishedNwd = full;
                    if (File.Exists(full)) publishedBytes = new FileInfo(full).Length;
                }
            }

            var resp = new JObject
            {
                ["operation"] = op,
                ["active_file"] = doc.FileName ?? string.Empty,
                ["model_count"] = doc.Models.Count,
                ["appended"] = appended,
                ["merged"] = merged,
                ["refreshed"] = refreshed,
                ["refresh_note"] = refreshNote,
                ["saved_nwf"] = savedNwf,
                ["saved_nwf_version"] = string.IsNullOrEmpty(savedNwf) ? (JToken)JValue.CreateNull() : runningNavisYear,
                ["version_warning"] = versionWarning,
                ["published_nwd"] = publishedNwd,
                ["published_size_mb"] = Math.Round(publishedBytes / (1024.0 * 1024.0), 2),
                ["error_count"] = errors.Count,
                ["errors"] = errors
            };
            return resp;
        }

        private static int? TryDetectNwfFileYear(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                byte[] buf = new byte[4096];
                int read;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    read = fs.Read(buf, 0, buf.Length);
                if (read <= 0) return null;

                string ascii = System.Text.Encoding.ASCII.GetString(buf, 0, read);
                foreach (int year in new[] { 2027, 2026, 2025, 2024, 2023, 2022, 2021, 2020 })
                {
                    if (ascii.IndexOf("Navisworks " + year, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        ascii.IndexOf("NWF" + year, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        ascii.IndexOf("Nw" + (year - 2003), StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return year;
                    }
                }
            }
            catch { }
            return null;
        }

        public static JObject ModelAudit(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            string searchRoot = ((string)args["search_root"] ?? string.Empty).Trim();
            double toMeters = GetScaleToMeters(doc.Units);

            // T80: Collect source_roots (delivery folders) to match .rvt/.dwg by filename when source_file_name points to another PC
            var rootsToScan = new List<string>();
            if (!string.IsNullOrEmpty(searchRoot) && Directory.Exists(searchRoot)) rootsToScan.Add(searchRoot);
            if (args["source_roots"] is JArray srArr)
            {
                foreach (var t in srArr)
                {
                    string sr = (t?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(sr) && Directory.Exists(sr) && !rootsToScan.Contains(sr, StringComparer.OrdinalIgnoreCase))
                        rootsToScan.Add(sr);
                }
            }

            var diskByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var rvtByStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rootDir in rootsToScan)
            {
                try
                {
                    foreach (string ext in new[] { "*.nwc", "*.rvt", "*.dwg", "*.ifc" })
                    {
                        foreach (string f in Directory.EnumerateFiles(rootDir, ext, SearchOption.AllDirectories))
                        {
                            NavisCancellation.ThrowIfCancelled();
                            string full = Path.GetFullPath(f);
                            string fn = Path.GetFileName(full);
                            if (!diskByName.TryGetValue(fn, out var list))
                                diskByName[fn] = list = new List<string>();
                            if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
                            if (ext == "*.rvt")
                            {
                                string stem = Path.GetFileNameWithoutExtension(full);
                                if (!rvtByStem.ContainsKey(stem)) rvtByStem[stem] = full;
                            }
                        }
                    }
                }
                catch { }
            }

            var modelsArr = new JArray();
            int missingCount = 0, staleCacheCount = 0, duplicateFilesCount = 0;

            for (int i = 0; i < doc.Models.Count; i++)
            {
                Model m = doc.Models[i];
                string fileName = m.FileName ?? string.Empty;
                string sourceFile = m.SourceFileName ?? string.Empty;
                bool fileExists = !string.IsNullOrEmpty(fileName) && File.Exists(fileName);
                bool sourceExists = !string.IsNullOrEmpty(sourceFile) && File.Exists(sourceFile);
                if (!fileExists && !sourceExists) missingCount++;

                DateTime? fileUtc = fileExists ? File.GetLastWriteTimeUtc(fileName) : (DateTime?)null;
                DateTime? srcUtc = sourceExists ? File.GetLastWriteTimeUtc(sourceFile) : (DateTime?)null;

                // Check sibling .nwc cache freshness against .rvt/.dwg source
                string nwcCandidate = !string.IsNullOrEmpty(fileName) && fileName.EndsWith(".nwc", StringComparison.OrdinalIgnoreCase)
                    ? fileName
                    : (!string.IsNullOrEmpty(sourceFile) ? Path.ChangeExtension(sourceFile, ".nwc") : string.Empty);
                // T80: If original source_file_name is missing on this PC, try matching .rvt by stem in source_roots
                string resolvedSource = sourceExists ? sourceFile : string.Empty;
                if (!sourceExists && rvtByStem.Count > 0)
                {
                    string stem = Path.GetFileNameWithoutExtension(!string.IsNullOrEmpty(fileName) ? fileName : sourceFile);
                    if (!string.IsNullOrEmpty(stem) && rvtByStem.TryGetValue(stem, out var matchedRvt))
                    {
                        resolvedSource = matchedRvt;
                        sourceExists = true;
                        srcUtc = File.GetLastWriteTimeUtc(matchedRvt);
                    }
                }

                bool cacheExists = !string.IsNullOrEmpty(nwcCandidate) && File.Exists(nwcCandidate);
                DateTime? cacheUtc = cacheExists ? File.GetLastWriteTimeUtc(nwcCandidate) : (DateTime?)null;
                string cacheStatus = !srcUtc.HasValue ? "source_not_found" : (!cacheUtc.HasValue ? "cache_missing" : (srcUtc.Value > cacheUtc.Value.AddSeconds(2) ? "stale" : "up_to_date"));
                bool cacheStale = cacheStatus == "stale";
                if (cacheStale) staleCacheCount++;

                var dups = new JArray();
                string keyName = !string.IsNullOrEmpty(fileName) ? Path.GetFileName(fileName) : Path.GetFileName(sourceFile);
                if (!string.IsNullOrEmpty(keyName) && diskByName.TryGetValue(keyName, out var foundPaths) && foundPaths.Count > 1)
                {
                    duplicateFilesCount++;
                    foreach (string dp in foundPaths) dups.Add(dp);
                }

                var bb = m.RootItem != null ? m.RootItem.BoundingBox() : null;
                var mObj = new JObject
                {
                    ["index"] = i,
                    ["file_name"] = fileName,
                    ["source_file_name"] = sourceFile,
                    ["exists"] = fileExists || sourceExists,
                    ["source_modified_utc"] = srcUtc?.ToString("O") ?? string.Empty,
                    ["cache_path"] = nwcCandidate,
                    ["cache_modified_utc"] = cacheUtc?.ToString("O") ?? string.Empty,
                    ["resolved_source_path"] = resolvedSource,
                    ["cache_status"] = cacheStatus,
                    ["cache_stale"] = cacheStale,
                    ["units"] = m.Units.ToString(),
                    ["duplicate_paths"] = dups
                };
                if (bb != null && !bb.IsEmpty)
                {
                    mObj["bbox_min_m"] = new JArray(
                        Math.Round(bb.Min.X * toMeters, 3),
                        Math.Round(bb.Min.Y * toMeters, 3),
                        Math.Round(bb.Min.Z * toMeters, 3));
                    mObj["bbox_max_m"] = new JArray(
                        Math.Round(bb.Max.X * toMeters, 3),
                        Math.Round(bb.Max.Y * toMeters, 3),
                        Math.Round(bb.Max.Z * toMeters, 3));
                }
                modelsArr.Add(mObj);
            }

            return new JObject
            {
                ["active_document"] = doc.FileName ?? doc.Title ?? string.Empty,
                ["model_count"] = doc.Models.Count,
                ["missing_count"] = missingCount,
                ["stale_cache_count"] = staleCacheCount,
                ["duplicate_file_count"] = duplicateFilesCount,
                ["models"] = modelsArr
            };
        }

        private static void InvokePublishFileCompat(Document doc, string path, PublishProperties pub, bool embedTextures)
        {
            var m2 = doc.GetType().GetMethod("PublishFile", new[] { typeof(string), typeof(PublishProperties) });
            if (m2 != null)
            {
                m2.Invoke(doc, new object[] { path, pub });
                return;
            }
            var m3 = doc.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "PublishFile" && m.GetParameters().Length == 3);
            if (m3 != null)
            {
                var optType = m3.GetParameters()[1].ParameterType;
                object optObj = Activator.CreateInstance(optType);
                try { optType.GetProperty("EmbedTextures")?.SetValue(optObj, embedTextures, null); } catch { }
                m3.Invoke(doc, new object[] { path, optObj, pub });
                return;
            }
            throw new MissingMethodException("Document.PublishFile overload not found in this Navisworks version.");
        }

        private static bool TryRefreshDocument(Document doc, out string note)
        {
            // Try .NET method if present in newer Navisworks, otherwise try late-bound ComApiBridge.State
            try
            {
                var m = doc.GetType().GetMethod("TryRefresh", BindingFlags.Public | BindingFlags.Instance);
                if (m != null && m.GetParameters().Length == 0)
                {
                    m.Invoke(doc, null);
                    note = "Refreshed via Document.TryRefresh().";
                    return true;
                }
            }
            catch { }

            try
            {
                // Reload active NWF file from disk so Navisworks re-reads updated NWCs
                if (!string.IsNullOrEmpty(doc.FileName) && File.Exists(doc.FileName) &&
                    doc.FileName.EndsWith(".nwf", StringComparison.OrdinalIgnoreCase))
                {
                    string f = doc.FileName;
                    doc.OpenFile(f);
                    note = $"Re-opened '{Path.GetFileName(f)}' to refresh linked NWCs.";
                    return true;
                }
            }
            catch (Exception ex)
            {
                note = "Refresh fallback failed: " + ex.Message;
                return false;
            }

            note = "Active document is not a saved .nwf; save as .nwf first or use scio_navis_batch.";
            return false;
        }

        private static double GetScaleToMeters(Units u)
        {
            switch (u)
            {
                case Units.Meters: return 1.0;
                case Units.Millimeters: return 0.001;
                case Units.Centimeters: return 0.01;
                case Units.Feet: return 0.3048;
                case Units.Inches: return 0.0254;
                default: return 1.0;
            }
        }
    }
}
