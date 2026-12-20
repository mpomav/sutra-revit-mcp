using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;
using Newtonsoft.Json.Linq;

namespace Scio.Navisworks
{
    /// <summary>
    /// Diagnostic and fluency optimizer for Autodesk Navisworks Manage (scio_navis_optimize).
    /// - operation="audit" (default, read-only): inspects process memory, appended model formats/duplicates,
    ///   bounded scene/geometry complexity, CAD/rebar/fastener detail density, Clash Detective bloat,
    ///   Search/Selection Sets, and Saved Viewpoints, returning a 0-100 fluency_score and prioritized actions.
    /// - operation="optimize" (dry_run=true by default): safely compacts clashes, hides CAD models/layers,
    ///   optionally hides heavy detail patterns (rebar, bolts, connections), clears selection, and optionally
    ///   resets permanent appearance overrides.
    /// - operation="restore": unhides all hidden items (ResetAllHidden).
    /// </summary>
    internal static class NavisOptimizeCommands
    {
        private static readonly string[] CadExtensions = { ".dwg", ".dxf", ".dgn" };
        private static readonly string[] HeavyNativeExtensions = { ".rvt", ".ifc", ".step", ".stp", ".sat", ".ipt", ".iam" };
        private static readonly string[] DefaultHeavyDetailPatterns =
        {
            "rebar", "armadura", "acero de refuerzo", "estrib",
            "bolt", "perno", "nut", "tuerca", "washer", "arandela",
            "stud", "fastener", "weld", "soldadura", "structural connection", "conexión estructural"
        };

        public static JObject Execute(JObject args)
        {
            args = args ?? new JObject();
            string op = ((string)args["operation"] ?? "audit").Trim().ToLowerInvariant();
            switch (op)
            {
                case "audit":
                case "inspect":
                case "diagnose":
                    return Audit(args);
                case "optimize":
                case "apply":
                    return Optimize(args);
                case "restore":
                case "unhide_all":
                    return Restore();
                default:
                    throw new ArgumentException($"Unsupported scio_navis_optimize operation '{op}' (expected: audit, optimize, restore).");
            }
        }

        private static JObject Audit(JObject args)
        {
            var sw = Stopwatch.StartNew();
            Document doc = NavisCommands.RequireDoc();
            int maxScanItems = Math.Max(1000, Math.Min(250000, (int?)args["max_scan_items"] ?? 50000));

            // 1. Process memory
            long workingSetBytes = 0;
            long privateBytes = 0;
            try
            {
                using (var proc = Process.GetCurrentProcess())
                {
                    workingSetBytes = proc.WorkingSet64;
                    privateBytes = proc.PrivateMemorySize64;
                }
            }
            catch { }

            // 2. Appended models analysis
            var modelRows = new JArray();
            var seenNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int cadModelsCount = 0;
            int heavyNativeModelsCount = 0;
            int missingFilesCount = 0;
            long totalDiskBytes = 0;

            foreach (Model m in doc.Models)
            {
                NavisCancellation.ThrowIfCancelled();
                string srcPath = m.SourceFileName ?? m.FileName ?? string.Empty;
                string fileName = string.IsNullOrEmpty(srcPath) ? (m.RootItem?.DisplayName ?? "(unnamed)") : Path.GetFileName(srcPath);
                string ext = Path.GetExtension(fileName).ToLowerInvariant();
                bool isCad = CadExtensions.Contains(ext);
                bool isHeavyNative = HeavyNativeExtensions.Contains(ext);
                bool exists = !string.IsNullOrEmpty(srcPath) && File.Exists(srcPath);
                long sizeBytes = 0;
                if (exists)
                {
                    try { sizeBytes = new FileInfo(srcPath).Length; } catch { }
                    totalDiskBytes += sizeBytes;
                }
                else if (!string.IsNullOrEmpty(srcPath))
                {
                    missingFilesCount++;
                }

                if (isCad) cadModelsCount++;
                if (isHeavyNative) heavyNativeModelsCount++;

                seenNames[fileName] = seenNames.TryGetValue(fileName, out int c) ? c + 1 : 1;

                modelRows.Add(new JObject
                {
                    ["name"] = fileName,
                    ["extension"] = ext,
                    ["size_mb"] = Math.Round(sizeBytes / (1024.0 * 1024.0), 2),
                    ["exists"] = exists,
                    ["is_cad"] = isCad,
                    ["is_heavy_native"] = isHeavyNative,
                    ["is_hidden"] = m.RootItem != null && m.RootItem.IsHidden
                });
            }

            var duplicateModels = seenNames.Where(kv => kv.Value > 1).Select(kv => kv.Key).ToList();

            // 3. Bounded scene tree complexity scan
            int scanned = 0;
            int geometryItems = 0;
            int hiddenItems = 0;
            int cadItems = 0;
            int heavyDetailItems = 0;
            bool truncated = false;

            foreach (Model m in doc.Models)
            {
                if (m.RootItem == null) continue;
                var stack = new Stack<ModelItem>();
                stack.Push(m.RootItem);
                while (stack.Count > 0)
                {
                    if ((scanned & 255) == 0) NavisCancellation.ThrowIfCancelled();
                    if (scanned >= maxScanItems) { truncated = true; break; }

                    ModelItem cur = stack.Pop();
                    scanned++;
                    if (cur.HasGeometry) geometryItems++;
                    if (cur.IsHidden) hiddenItems++;

                    string dn = (cur.DisplayName ?? string.Empty).ToLowerInvariant();
                    if (!string.IsNullOrEmpty(dn))
                    {
                        if (dn.EndsWith(".dwg") || dn.EndsWith(".dxf") || dn.Contains("cad"))
                            cadItems++;
                        else if (MatchesAnyPattern(dn, DefaultHeavyDetailPatterns))
                            heavyDetailItems++;
                    }

                    if (cur.Children != null)
                    {
                        foreach (ModelItem child in cur.Children)
                            stack.Push(child);
                    }
                }
                if (truncated) break;
            }

            // 4. Clash Detective bloat
            int clashTests = 0;
            int clashTotalResults = 0;
            int clashResolvedOrApproved = 0;
            int clashActiveOrNew = 0;
            try
            {
                DocumentClash clashDoc = doc.GetClash();
                if (clashDoc != null)
                {
                    foreach (ClashTest ct in NavisClashCommands.EnumerateClashTests(clashDoc))
                    {
                        clashTests++;
                        CountClashItems(ct, ref clashTotalResults, ref clashResolvedOrApproved, ref clashActiveOrNew);
                    }
                }
            }
            catch { }

            // 5. Selection/Search Sets & Saved Viewpoints
            int selectionSets = 0;
            int searchSets = 0;
            try
            {
                if (doc.SelectionSets?.RootItem != null)
                    CountSelectionSets(doc.SelectionSets.RootItem, ref selectionSets, ref searchSets);
            }
            catch { }

            int savedViewpoints = 0;
            try
            {
                if (doc.SavedViewpoints?.RootItem != null)
                    CountViewpoints(doc.SavedViewpoints.RootItem, ref savedViewpoints);
            }
            catch { }

            int currentSelectionCount = 0;
            try { currentSelectionCount = doc.CurrentSelection?.SelectedItems?.Count ?? 0; } catch { }

            // 6. Score & findings
            int score = 100;
            var findings = new JArray();
            var recommendations = new JArray();

            double wsMb = Math.Round(workingSetBytes / (1024.0 * 1024.0), 1);
            if (wsMb >= 8192)
            {
                score -= 25;
                findings.Add(Finding("high", "high_memory", "High RAM usage by Roamer.exe", $"Working set is {wsMb} MB (>= 8 GB).", "Severe viewport lag and risk of out-of-memory crash."));
            }
            else if (wsMb >= 4096)
            {
                score -= 10;
                findings.Add(Finding("medium", "elevated_memory", "Elevated RAM usage", $"Working set is {wsMb} MB.", "Moderate navigation slowdown."));
            }

            if (heavyNativeModelsCount > 0)
            {
                score -= Math.Min(25, heavyNativeModelsCount * 8);
                findings.Add(Finding("high", "native_models_appended", "Heavy native files appended directly", $"{heavyNativeModelsCount} model(s) are native (.rvt/.ifc/.step) instead of cached .nwc/.nwd.", "Slows open, refresh, and tessellation."));
                recommendations.Add("Export native models to .nwc via scio_export_nwc_view / scio_nwc_batch_export and append the .nwc files instead.");
            }

            if (cadModelsCount > 0 || cadItems > 250)
            {
                score -= 12;
                findings.Add(Finding("medium", "cad_geometry_present", "Visible CAD/DWG models or layers", $"{cadModelsCount} CAD model(s) and {cadItems} CAD-named node(s) detected.", "2D/3D CAD linework fragments hurt viewport framerate."));
                recommendations.Add("Run scio_navis_optimize(operation='optimize', hide_cad=true, dry_run=false) to hide CAD models/layers during navigation.");
            }

            if (duplicateModels.Count > 0)
            {
                score -= 15;
                findings.Add(Finding("high", "duplicate_models", "Duplicate model filenames appended", $"Duplicates: {string.Join(", ", duplicateModels)}.", "Doubles geometry and creates false clashes."));
            }

            if (clashTotalResults >= 2000)
            {
                score -= 15;
                findings.Add(Finding("high", "clash_bloat", "Large Clash Detective result set", $"{clashTotalResults} clash results across {clashTests} test(s) ({clashResolvedOrApproved} resolved/approved).", "Bloats NWF size and slows UI selection/save."));
                recommendations.Add("Run scio_navis_optimize(operation='optimize', compact_clashes=true, dry_run=false) to compact all clash tests.");
            }
            else if (clashTotalResults >= 500)
            {
                score -= 5;
                findings.Add(Finding("low", "clash_results_moderate", "Moderate Clash Detective result count", $"{clashTotalResults} results across {clashTests} test(s).", "Compacting periodically keeps NWF saves fast."));
            }

            if (heavyDetailItems >= 500)
            {
                score -= 12;
                findings.Add(Finding("medium", "heavy_detail_geometry", "High-polygon detail elements visible", $"{heavyDetailItems} rebar/bolt/connection nodes detected in scanned tree.", "Rebar and steel fasteners dominate triangle count."));
                recommendations.Add("Run scio_navis_optimize(operation='optimize', hide_heavy_details=true, dry_run=false) while navigating.");
            }

            if (searchSets >= 100)
            {
                score -= 8;
                findings.Add(Finding("low", "many_search_sets", "Large number of Search Sets", $"{searchSets} Search Sets ({selectionSets} static Selection Sets).", "Complex Search Sets re-evaluate dynamically on refresh."));
            }

            if (currentSelectionCount >= 500)
            {
                score -= 5;
                findings.Add(Finding("low", "large_active_selection", "Large active selection", $"{currentSelectionCount} items currently selected.", "Keeping hundreds of items selected slows Properties pane refresh."));
                recommendations.Add("Clear selection via scio_navis_optimize(operation='optimize', clear_selection=true, dry_run=false).");
            }

            if (missingFilesCount > 0)
            {
                score -= 5;
                findings.Add(Finding("low", "missing_source_files", "Missing source files on disk", $"{missingFilesCount} appended model(s) point to paths not found on disk.", "Triggers search delays on refresh."));
            }

            score = Math.Max(0, Math.Min(100, score));
            string grade = score >= 85 ? "smooth" : (score >= 65 ? "moderate" : (score >= 40 ? "sluggish" : "critical"));

            sw.Stop();
            return new JObject
            {
                ["operation"] = "audit",
                ["fluency_score"] = score,
                ["grade"] = grade,
                ["document"] = new JObject
                {
                    ["title"] = doc.Title ?? string.Empty,
                    ["file_name"] = doc.FileName ?? string.Empty,
                    ["units"] = doc.Units.ToString(),
                    ["active_selection_count"] = currentSelectionCount
                },
                ["process"] = new JObject
                {
                    ["working_set_mb"] = wsMb,
                    ["private_memory_mb"] = Math.Round(privateBytes / (1024.0 * 1024.0), 1),
                    ["gc_managed_mb"] = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 1)
                },
                ["models"] = new JObject
                {
                    ["count"] = doc.Models.Count,
                    ["total_disk_mb"] = Math.Round(totalDiskBytes / (1024.0 * 1024.0), 2),
                    ["cad_models_count"] = cadModelsCount,
                    ["heavy_native_models_count"] = heavyNativeModelsCount,
                    ["duplicate_models"] = new JArray(duplicateModels),
                    ["missing_files_count"] = missingFilesCount,
                    ["items"] = modelRows
                },
                ["scene_complexity"] = new JObject
                {
                    ["scanned_items"] = scanned,
                    ["geometry_items"] = geometryItems,
                    ["hidden_items"] = hiddenItems,
                    ["cad_items"] = cadItems,
                    ["heavy_detail_items"] = heavyDetailItems,
                    ["scan_truncated"] = truncated
                },
                ["clash_detective"] = new JObject
                {
                    ["test_count"] = clashTests,
                    ["total_results"] = clashTotalResults,
                    ["active_or_new"] = clashActiveOrNew,
                    ["resolved_or_approved"] = clashResolvedOrApproved
                },
                ["sets_and_views"] = new JObject
                {
                    ["selection_sets"] = selectionSets,
                    ["search_sets"] = searchSets,
                    ["saved_viewpoints"] = savedViewpoints
                },
                ["findings"] = findings,
                ["recommendations"] = recommendations,
                ["elapsed_ms"] = sw.ElapsedMilliseconds
            };
        }

        private static JObject Optimize(JObject args)
        {
            var sw = Stopwatch.StartNew();
            Document doc = NavisCommands.RequireDoc();

            bool dryRun = (bool?)args["dry_run"] ?? true;
            bool compactClashes = (bool?)args["compact_clashes"] ?? true;
            bool hideCad = (bool?)args["hide_cad"] ?? true;
            bool hideHeavyDetails = (bool?)args["hide_heavy_details"] ?? false;
            bool clearSelection = (bool?)args["clear_selection"] ?? true;
            bool resetOverrides = (bool?)args["reset_overrides"] ?? false;
            int maxScanItems = Math.Max(1000, Math.Min(250000, (int?)args["max_scan_items"] ?? 80000));

            var customPatterns = new List<string>();
            if (args["hide_patterns"] is JArray patArr)
            {
                foreach (var t in patArr)
                {
                    string s = (t?.ToString() ?? string.Empty).Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(s)) customPatterns.Add(s);
                }
            }
            string[] detailPatterns = customPatterns.Count > 0 ? customPatterns.ToArray() : DefaultHeavyDetailPatterns;

            var cadRootItems = new ModelItemCollection();
            var cadModelNames = new List<string>();
            if (hideCad)
            {
                foreach (Model m in doc.Models)
                {
                    string src = m.SourceFileName ?? m.FileName ?? m.RootItem?.DisplayName ?? string.Empty;
                    string ext = Path.GetExtension(src).ToLowerInvariant();
                    if (CadExtensions.Contains(ext) && m.RootItem != null && !m.RootItem.IsHidden)
                    {
                        cadRootItems.Add(m.RootItem);
                        cadModelNames.Add(Path.GetFileName(src));
                    }
                }
            }

            var detailItems = new ModelItemCollection();
            if (hideHeavyDetails || customPatterns.Count > 0)
            {
                int scanned = 0;
                foreach (Model m in doc.Models)
                {
                    if (m.RootItem == null) continue;
                    var stack = new Stack<ModelItem>();
                    stack.Push(m.RootItem);
                    while (stack.Count > 0 && scanned < maxScanItems)
                    {
                        if ((scanned & 255) == 0) NavisCancellation.ThrowIfCancelled();
                        ModelItem cur = stack.Pop();
                        scanned++;
                        if (cur.IsHidden) continue;

                        string dn = (cur.DisplayName ?? string.Empty).ToLowerInvariant();
                        if (!string.IsNullOrEmpty(dn) && MatchesAnyPattern(dn, detailPatterns))
                        {
                            detailItems.Add(cur);
                            continue; // hiding parent hides descendants
                        }

                        if (cur.Children != null)
                        {
                            foreach (ModelItem child in cur.Children)
                                stack.Push(child);
                        }
                    }
                }
            }

            int selectionBefore = doc.CurrentSelection?.SelectedItems?.Count ?? 0;
            var actions = new JArray();

            if (dryRun)
            {
                if (compactClashes) actions.Add("Would compact all Clash Detective tests (TestsCompactAllTests).");
                if (hideCad) actions.Add($"Would hide {cadRootItems.Count} visible CAD model(s): {string.Join(", ", cadModelNames)}.");
                if (hideHeavyDetails || customPatterns.Count > 0) actions.Add($"Would hide {detailItems.Count} heavy detail/pattern node(s).");
                if (clearSelection && selectionBefore > 0) actions.Add($"Would clear active selection ({selectionBefore} item(s)).");
                if (resetOverrides) actions.Add("Would reset permanent appearance/material overrides (ResetAllPermanentMaterials).");

                sw.Stop();
                return new JObject
                {
                    ["operation"] = "optimize",
                    ["dry_run"] = true,
                    ["cad_models_to_hide"] = new JArray(cadModelNames),
                    ["heavy_detail_nodes_to_hide"] = detailItems.Count,
                    ["selection_count_before"] = selectionBefore,
                    ["planned_actions"] = actions,
                    ["elapsed_ms"] = sw.ElapsedMilliseconds
                };
            }

            bool clashesCompacted = false;
            if (compactClashes)
            {
                try
                {
                    DocumentClash clashDoc = doc.GetClash();
                    if (clashDoc?.TestsData != null)
                    {
                        clashDoc.TestsData.TestsCompactAllTests();
                        clashesCompacted = true;
                        actions.Add("Compacted all Clash Detective tests.");
                    }
                }
                catch (Exception ex)
                {
                    actions.Add($"Clash compact skipped: {ex.Message}");
                }
            }

            if (hideCad && cadRootItems.Count > 0)
            {
                doc.Models.SetHidden(cadRootItems, true);
                actions.Add($"Hid {cadRootItems.Count} CAD model(s).");
            }

            if ((hideHeavyDetails || customPatterns.Count > 0) && detailItems.Count > 0)
            {
                doc.Models.SetHidden(detailItems, true);
                actions.Add($"Hid {detailItems.Count} heavy detail/pattern node(s).");
            }

            if (resetOverrides)
            {
                try
                {
                    doc.Models.ResetAllPermanentMaterials();
                    actions.Add("Reset permanent appearance/material overrides.");
                }
                catch (Exception ex)
                {
                    actions.Add($"Reset overrides skipped: {ex.Message}");
                }
            }

            if (clearSelection && selectionBefore > 0)
            {
                try
                {
                    doc.CurrentSelection.Clear();
                    actions.Add($"Cleared active selection ({selectionBefore} item(s)).");
                }
                catch { }
            }

            sw.Stop();
            return new JObject
            {
                ["operation"] = "optimize",
                ["dry_run"] = false,
                ["clashes_compacted"] = clashesCompacted,
                ["cad_models_hidden"] = new JArray(cadModelNames),
                ["heavy_detail_nodes_hidden"] = detailItems.Count,
                ["selection_cleared"] = clearSelection && selectionBefore > 0,
                ["overrides_reset"] = resetOverrides,
                ["actions_applied"] = actions,
                ["elapsed_ms"] = sw.ElapsedMilliseconds
            };
        }

        private static JObject Restore()
        {
            Document doc = NavisCommands.RequireDoc();
            doc.Models.ResetAllHidden();
            return new JObject
            {
                ["operation"] = "restore",
                ["all_hidden_reset"] = true
            };
        }

        private static bool MatchesAnyPattern(string textLower, string[] patterns)
        {
            for (int i = 0; i < patterns.Length; i++)
            {
                if (textLower.IndexOf(patterns[i], StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }

        private static void CountClashItems(GroupItem group, ref int total, ref int resolvedOrApproved, ref int activeOrNew)
        {
            foreach (SavedItem child in group.Children)
            {
                if (child is ClashResult cr)
                {
                    total++;
                    if (cr.Status == ClashResultStatus.Resolved || cr.Status == ClashResultStatus.Approved)
                        resolvedOrApproved++;
                    else if (cr.Status == ClashResultStatus.Active || cr.Status == ClashResultStatus.New)
                        activeOrNew++;
                }
                else if (child is GroupItem sub)
                {
                    CountClashItems(sub, ref total, ref resolvedOrApproved, ref activeOrNew);
                }
            }
        }

        private static void CountSelectionSets(GroupItem group, ref int selectionSets, ref int searchSets)
        {
            foreach (SavedItem child in group.Children)
            {
                if (child is SelectionSet ss)
                {
                    if (ss.HasSearch) searchSets++;
                    else selectionSets++;
                }
                else if (child is GroupItem sub)
                {
                    CountSelectionSets(sub, ref selectionSets, ref searchSets);
                }
            }
        }

        private static void CountViewpoints(GroupItem group, ref int count)
        {
            foreach (SavedItem child in group.Children)
            {
                if (child is SavedViewpoint) count++;
                else if (child is GroupItem sub) CountViewpoints(sub, ref count);
            }
        }

        private static JObject Finding(string severity, string code, string title, string detail, string impact)
        {
            return new JObject
            {
                ["severity"] = severity,
                ["code"] = code,
                ["title"] = title,
                ["detail"] = detail,
                ["impact"] = impact
            };
        }
    }
}
