using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Plugins;
using Newtonsoft.Json.Linq;

namespace Scio.Navisworks
{
    /// <summary>
    /// Clean-room Navisworks Manage -> SYNCHRO 4D Pro (.spx) export orchestration:
    /// inspect_plugin, plan_chunks (by appended models or Selection/Search Sets),
    /// isolate_chunk (hide everything else so SYNCHRO exports only the active chunk),
    /// reset_visibility, and trigger_export (dispatches the installed SYNCHRO AddInPlugin
    /// asynchronously on the UI dispatcher so the Named Pipe never blocks on modal dialogs).
    /// </summary>
    internal static class NavisSynchroCommands
    {
        private const string DefaultSynchroExportPluginId = "syn_plugin.CSynchroPlugin.SYN4";

        public static JObject Execute(JObject args)
        {
            string op = (args.Value<string>("operation") ?? "inspect_plugin").Trim().ToLowerInvariant();
            switch (op)
            {
                case "inspect_plugin":
                    return InspectPlugin();
                case "plan_chunks":
                    return PlanChunks(args);
                case "isolate_chunk":
                    return IsolateChunk(args);
                case "reset_visibility":
                    return ResetVisibility();
                case "trigger_export":
                    return TriggerExport(args);
                default:
                    throw new ArgumentException("Unsupported navis_synchro_export operation: " + op);
            }
        }

        private static JObject InspectPlugin()
        {
            var matched = new JArray();
            string recommendedExportId = string.Empty;
            string recommendedSettingsId = string.Empty;

            if (Application.Plugins != null && Application.Plugins.PluginRecords != null)
            {
                foreach (PluginRecord rec in Application.Plugins.PluginRecords)
                {
                    if (rec == null) continue;
                    string id = rec.Id ?? string.Empty;
                    string name = rec.Name ?? string.Empty;
                    string display = rec.DisplayName ?? string.Empty;
                    string dev = rec.DeveloperId ?? string.Empty;

                    bool isSynchro =
                        id.IndexOf("syn_plugin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        id.IndexOf("synchro", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("synchro", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        display.IndexOf("synchro", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        string.Equals(dev, "SYN4", StringComparison.OrdinalIgnoreCase);

                    if (!isSynchro) continue;

                    matched.Add(new JObject
                    {
                        ["id"] = id,
                        ["name"] = name,
                        ["display_name"] = display,
                        ["developer_id"] = dev,
                        ["is_loaded"] = rec.IsLoaded,
                        ["is_enabled"] = rec.IsEnabled
                    });

                    if (string.IsNullOrEmpty(recommendedExportId) &&
                        id.IndexOf("Settings", StringComparison.OrdinalIgnoreCase) < 0 &&
                        (string.Equals(id, DefaultSynchroExportPluginId, StringComparison.OrdinalIgnoreCase) ||
                         id.IndexOf("CSynchroPlugin", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        recommendedExportId = id;
                    }
                    else if (string.IsNullOrEmpty(recommendedSettingsId) &&
                             id.IndexOf("Settings", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        recommendedSettingsId = id;
                    }
                }
            }

            Document doc = Application.ActiveDocument;
            return new JObject
            {
                ["installed"] = matched.Count > 0,
                ["plugin_count"] = matched.Count,
                ["recommended_export_plugin_id"] = recommendedExportId,
                ["recommended_settings_plugin_id"] = recommendedSettingsId,
                ["plugins"] = matched,
                ["document_open"] = doc != null,
                ["document_file"] = doc?.FileName ?? string.Empty,
                ["models_count"] = doc?.Models?.Count ?? 0
            };
        }

        private static JObject PlanChunks(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            string chunkBy = (args.Value<string>("chunk_by") ?? "models").Trim().ToLowerInvariant();
            string setFolder = (args.Value<string>("set_folder") ?? string.Empty).Trim();
            string outputDir = (args.Value<string>("output_dir") ?? string.Empty).Trim();
            int limit = Math.Max(1, Math.Min(1000, args.Value<int?>("limit") ?? 200));

            var chunks = new JArray();

            if (chunkBy == "models")
            {
                int idx = 0;
                foreach (Model m in doc.Models)
                {
                    if (chunks.Count >= limit) break;
                    string rootName = m.RootItem?.DisplayName ?? ("Model_" + idx);
                    string baseName = SanitizeFileName(Path.GetFileNameWithoutExtension(rootName));
                    if (string.IsNullOrWhiteSpace(baseName)) baseName = "Model_" + idx;
                    string spxName = baseName + ".spx";

                    var entry = new JObject
                    {
                        ["index"] = idx,
                        ["chunk_by"] = "models",
                        ["name"] = rootName,
                        ["file_name"] = m.FileName ?? string.Empty,
                        ["source_file_name"] = m.SourceFileName ?? string.Empty,
                        ["suggested_spx_name"] = spxName
                    };
                    if (!string.IsNullOrWhiteSpace(outputDir))
                        entry["suggested_spx_path"] = Path.Combine(outputDir, spxName);

                    chunks.Add(entry);
                    idx++;
                }
            }
            else if (chunkBy == "selection_sets")
            {
                var foundSets = new List<(string FolderPath, SelectionSet Set)>();
                CollectSelectionSets(doc.SelectionSets.RootItem, string.Empty, setFolder, foundSets, limit);

                int idx = 0;
                foreach (var item in foundSets)
                {
                    string safeName = SanitizeFileName(item.Set.DisplayName);
                    if (string.IsNullOrWhiteSpace(safeName)) safeName = "Set_" + idx;
                    string spxName = safeName + ".spx";

                    var entry = new JObject
                    {
                        ["index"] = idx,
                        ["chunk_by"] = "selection_sets",
                        ["name"] = item.Set.DisplayName ?? string.Empty,
                        ["folder"] = item.FolderPath,
                        ["is_search_set"] = item.Set.HasSearch,
                        ["suggested_spx_name"] = spxName
                    };
                    if (!string.IsNullOrWhiteSpace(outputDir))
                        entry["suggested_spx_path"] = Path.Combine(outputDir, spxName);

                    chunks.Add(entry);
                    idx++;
                }
            }
            else
            {
                throw new ArgumentException("chunk_by must be 'models' or 'selection_sets'.");
            }

            return new JObject
            {
                ["chunk_by"] = chunkBy,
                ["set_folder"] = setFolder,
                ["document_file"] = doc.FileName ?? string.Empty,
                ["chunk_count"] = chunks.Count,
                ["chunks"] = chunks
            };
        }

        private static JObject IsolateChunk(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            string chunkBy = (args.Value<string>("chunk_by") ?? "models").Trim().ToLowerInvariant();
            string targetName = (args.Value<string>("target_name") ?? string.Empty).Trim();
            string setFolder = (args.Value<string>("set_folder") ?? string.Empty).Trim();
            bool dryRun = args.Value<bool?>("dry_run") ?? false;

            if (string.IsNullOrWhiteSpace(targetName))
                throw new ArgumentException("target_name is required for isolate_chunk.");

            var keepItems = new ModelItemCollection();
            var matchedNames = new JArray();

            if (chunkBy == "models")
            {
                foreach (Model m in doc.Models)
                {
                    if (m?.RootItem == null) continue;
                    string rootName = m.RootItem.DisplayName ?? string.Empty;
                    string fileName = m.FileName ?? string.Empty;
                    string baseName = Path.GetFileNameWithoutExtension(fileName);

                    if (string.Equals(rootName, targetName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(fileName, targetName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(baseName, targetName, StringComparison.OrdinalIgnoreCase) ||
                        rootName.IndexOf(targetName, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        keepItems.Add(m.RootItem);
                        matchedNames.Add(rootName);
                    }
                }
            }
            else if (chunkBy == "selection_sets")
            {
                var foundSets = new List<(string FolderPath, SelectionSet Set)>();
                CollectSelectionSets(doc.SelectionSets.RootItem, string.Empty, setFolder, foundSets, 2000);

                var targetSet = foundSets.FirstOrDefault(x =>
                    string.Equals(x.Set.DisplayName, targetName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(CombineFolderAndName(x.FolderPath, x.Set.DisplayName), targetName, StringComparison.OrdinalIgnoreCase));

                if (targetSet.Set != null)
                {
                    ModelItemCollection resolved = targetSet.Set.GetSelectedItems(doc);
                    if (resolved != null)
                    {
                        foreach (ModelItem mi in resolved)
                        {
                            NavisCancellation.ThrowIfCancelled();
                            keepItems.Add(mi);
                        }
                    }
                    matchedNames.Add(CombineFolderAndName(targetSet.FolderPath, targetSet.Set.DisplayName));
                }
            }
            else
            {
                throw new ArgumentException("chunk_by must be 'models' or 'selection_sets'.");
            }

            if (keepItems.Count == 0)
            {
                return new JObject
                {
                    ["isolated"] = false,
                    ["dry_run"] = dryRun,
                    ["chunk_by"] = chunkBy,
                    ["target_name"] = targetName,
                    ["visible_root_count"] = 0,
                    ["message"] = "No matching models or selection set items found for target_name."
                };
            }

            if (!dryRun)
            {
                doc.Models.ResetAllHidden();
                var allRoots = new ModelItemCollection();
                foreach (Model m in doc.Models)
                {
                    if (m?.RootItem != null)
                        allRoots.Add(m.RootItem);
                }

                // Hide everything first, then unhide the target chunk (and its descendants)
                doc.Models.SetHidden(allRoots, true);
                doc.Models.SetHidden(keepItems, false);
            }

            return new JObject
            {
                ["isolated"] = !dryRun,
                ["dry_run"] = dryRun,
                ["chunk_by"] = chunkBy,
                ["target_name"] = targetName,
                ["matched"] = matchedNames,
                ["visible_root_count"] = keepItems.Count,
                ["note"] = "Ensure 'Export Hidden 3D Objects' is unchecked in SYNCHRO Plugin Settings so only this isolated chunk is exported."
            };
        }

        private static JObject ResetVisibility()
        {
            Document doc = NavisCommands.RequireDoc();
            doc.Models.ResetAllHidden();
            return new JObject
            {
                ["reset"] = true,
                ["models_count"] = doc.Models.Count
            };
        }

        private static JObject TriggerExport(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            string requestedPluginId = (args.Value<string>("plugin_id") ?? string.Empty).Trim();
            bool dryRun = args.Value<bool?>("dry_run") ?? false;

            PluginRecord record = ResolveSynchroPluginRecord(requestedPluginId);
            if (record == null)
            {
                throw new InvalidOperationException(
                    "Bentley SYNCHRO Plugin for Navisworks was not found in Application.Plugins. " +
                    "Verify syn_plugin.dll is installed for this Navisworks year.");
            }

            if (dryRun)
            {
                return new JObject
                {
                    ["triggered"] = false,
                    ["dry_run"] = true,
                    ["plugin_id"] = record.Id ?? string.Empty,
                    ["plugin_name"] = record.DisplayName ?? record.Name ?? string.Empty,
                    ["is_loaded"] = record.IsLoaded,
                    ["document_file"] = doc.FileName ?? string.Empty
                };
            }

            // Dispatch asynchronously on the Navisworks UI thread so SYNCHRO's modal
            // 'Working...' and Save As dialogs never block or time out the Named Pipe response.
            Dispatcher ui = Dispatcher.CurrentDispatcher;
            ui.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    Plugin loaded = record.LoadedPlugin ?? record.LoadPlugin();
                    if (loaded is AddInPlugin addIn)
                    {
                        addIn.Execute();
                    }
                    else
                    {
                        NavisPluginLogger.Warn("SYNCHRO plugin '" + record.Id + "' is not an AddInPlugin (" + (loaded?.GetType().FullName ?? "null") + ").");
                    }
                }
                catch (Exception ex)
                {
                    NavisPluginLogger.Error("TriggerExport failed for plugin '" + record.Id + "'.", ex);
                }
            }));

            return new JObject
            {
                ["triggered"] = true,
                ["dry_run"] = false,
                ["plugin_id"] = record.Id ?? string.Empty,
                ["plugin_name"] = record.DisplayName ?? record.Name ?? string.Empty,
                ["document_file"] = doc.FileName ?? string.Empty,
                ["note"] = "SYNCHRO export dispatched asynchronously on the Navisworks UI thread. Complete the Save As .spx dialog or pair with scripts/export-navis-to-synchro.ps1 for unattended runs."
            };
        }

        private static PluginRecord ResolveSynchroPluginRecord(string requestedId)
        {
            if (Application.Plugins == null) return null;

            if (!string.IsNullOrWhiteSpace(requestedId))
            {
                PluginRecord exact = Application.Plugins.FindPlugin(requestedId);
                if (exact != null) return exact;
            }

            PluginRecord def = Application.Plugins.FindPlugin(DefaultSynchroExportPluginId);
            if (def != null) return def;

            if (Application.Plugins.PluginRecords != null)
            {
                foreach (PluginRecord rec in Application.Plugins.PluginRecords)
                {
                    if (rec == null) continue;
                    string id = rec.Id ?? string.Empty;
                    if (id.IndexOf("Settings", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (id.IndexOf("CSynchroPlugin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (id.IndexOf("syn_plugin", StringComparison.OrdinalIgnoreCase) >= 0 &&
                         string.Equals(rec.DeveloperId, "SYN4", StringComparison.OrdinalIgnoreCase)))
                    {
                        return rec;
                    }
                }
            }

            return null;
        }

        private static void CollectSelectionSets(
            FolderItem folder,
            string currentPath,
            string folderFilter,
            List<(string FolderPath, SelectionSet Set)> results,
            int limit)
        {
            if (folder == null || results.Count >= limit) return;
            foreach (SavedItem child in folder.Children)
            {
                if (results.Count >= limit) break;
                if (child is FolderItem subFolder)
                {
                    string nextPath = string.IsNullOrEmpty(currentPath)
                        ? (subFolder.DisplayName ?? string.Empty)
                        : currentPath + "/" + (subFolder.DisplayName ?? string.Empty);
                    CollectSelectionSets(subFolder, nextPath, folderFilter, results, limit);
                }
                else if (child is SelectionSet set)
                {
                    if (string.IsNullOrWhiteSpace(folderFilter) ||
                        currentPath.IndexOf(folderFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        results.Add((currentPath, set));
                    }
                }
            }
        }

        private static string CombineFolderAndName(string folder, string name)
            => string.IsNullOrEmpty(folder) ? (name ?? string.Empty) : folder + "/" + (name ?? string.Empty);

        private static string SanitizeFileName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            char[] invalid = Path.GetInvalidFileNameChars();
            var chars = raw.Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
            return new string(chars);
        }
    }
}
