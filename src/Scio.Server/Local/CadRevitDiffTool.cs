using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    /// <summary>
    /// End-to-end CAD-vs-Revit audit and governed background update engine (scio_cad_revit_diff).
    /// Phase 1 (audit): extracts updated DWGs headlessly via accoreconsole.exe, opens Revit models
    /// in background (activate:false, detach:true), computes geometric & semantic diffs across grids,
    /// walls, blocks/families, texts/annotations, and CAD links, then writes JSON + Markdown reports.
    /// Phase 2 (plan_update -> apply_update): dry-run confirmation token followed by background Revit
    /// updates (relink/link CAD, sync grids/walls) and safe SaveAs deliverable output.
    /// </summary>
    public static class CadRevitDiffTool
    {
        private sealed class PendingUpdatePlan
        {
            public string Token { get; set; } = string.Empty;
            public string AuditId { get; set; } = string.Empty;
            public string AuditJsonPath { get; set; } = string.Empty;
            public List<string> Actions { get; set; } = new List<string>();
            public string SaveAsSuffix { get; set; } = "_updated";
            public bool OverwriteInPlace { get; set; }
            public DateTime ExpiresUtc { get; set; }
        }

        private static readonly ConcurrentDictionary<string, PendingUpdatePlan> PendingPlans =
            new ConcurrentDictionary<string, PendingUpdatePlan>(StringComparer.Ordinal);

        private static readonly HashSet<string> SupportedUpdateActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "relink_cad",
            "link_missing_cad",
            "sync_grids",
            "create_missing_walls"
        };

        public static async Task<JObject> HandleAsync(
            ServerToolRegistry registry,
            JObject? args,
            CancellationToken ct,
            string? outputDirOverride = null)
        {
            ct.ThrowIfCancellationRequested();
            args = args ?? new JObject();
            string op = (args.Value<string>("operation") ?? "audit").Trim().ToLowerInvariant();
            string outDir = string.IsNullOrWhiteSpace(outputDirOverride)
                ? Path.Combine(ScioPaths.SalidasDir(), "cad_revit_diff")
                : outputDirOverride!;

            switch (op)
            {
                case "status":
                    return HandleStatus(outDir);
                case "audit":
                    return await HandleAuditAsync(registry, args, outDir, ct).ConfigureAwait(false);
                case "plan_update":
                    return HandlePlanUpdate(args, outDir);
                case "apply_update":
                    return await HandleApplyUpdateAsync(registry, args, outDir, ct).ConfigureAwait(false);
                default:
                    throw new ToolRefusalException($"Unsupported operation '{op}'. Expected: status, audit, plan_update, apply_update.");
            }
        }

        private static JObject HandleStatus(string outDir)
        {
            var audits = new JArray();
            var updates = new JArray();
            if (Directory.Exists(outDir))
            {
                foreach (string f in Directory.GetFiles(outDir, "audit_*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(15))
                {
                    try
                    {
                        var j = JObject.Parse(File.ReadAllText(f, Encoding.UTF8));
                        audits.Add(new JObject
                        {
                            ["audit_id"] = j["audit_id"],
                            ["generated_utc"] = j["generated_utc"],
                            ["pairs_total"] = j["pairs_total"],
                            ["total_findings"] = j["total_findings"],
                            ["report_json"] = f
                        });
                    }
                    catch { }
                }
                foreach (string f in Directory.GetFiles(outDir, "update_*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(15))
                {
                    try
                    {
                        var j = JObject.Parse(File.ReadAllText(f, Encoding.UTF8));
                        updates.Add(new JObject
                        {
                            ["update_id"] = j["update_id"],
                            ["audit_id"] = j["audit_id"],
                            ["generated_utc"] = j["generated_utc"],
                            ["models_updated"] = j["models_updated"],
                            ["report_json"] = f
                        });
                    }
                    catch { }
                }
            }

            return new JObject
            {
                ["operation"] = "status",
                ["output_dir"] = outDir,
                ["recent_audits"] = audits,
                ["recent_updates"] = updates
            };
        }

        private static async Task<JObject> HandleAuditAsync(
            ServerToolRegistry registry,
            JObject args,
            string outDir,
            CancellationToken ct)
        {
            var pairs = ExpandPairs(args);
            if (pairs.Count == 0)
                throw new ToolRefusalException("Provide 'pairs' (array of {dwg_path, rvt_path/target_document}) or 'dwg_folder' + 'rvt_path'/'target_document'.");

            bool launchRevitIfNeeded = args.Value<bool?>("launch_revit_if_needed") ?? false;
            int? revitYear = args.Value<int?>("revit_year");
            string? accorePath = args.Value<string>("accore_path") ?? HeadlessCadTool.DiscoverAcCoreConsoles().FirstOrDefault();

            bool needsLiveRevit = pairs.Any(p => p["revit_snapshot"] is not JObject);
            if (needsLiveRevit && launchRevitIfNeeded)
            {
                await BatchQueueOrchestrator.EnsureRevitBackgroundSessionAsync(registry, revitYear, 90, ct).ConfigureAwait(false);
            }

            string auditId = "audit-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            Directory.CreateDirectory(outDir);
            string snapDir = Path.Combine(outDir, "snapshots");
            Directory.CreateDirectory(snapDir);

            var sw = Stopwatch.StartNew();
            var pairReports = new JArray();
            int totalFindings = 0;
            int pairsOk = 0, pairsFailed = 0;

            foreach (JObject pair in pairs)
            {
                ct.ThrowIfCancellationRequested();
                string dwgPath = pair.Value<string>("dwg_path") ?? string.Empty;
                string rvtPath = pair.Value<string>("rvt_path") ?? string.Empty;
                string targetDoc = pair.Value<string>("target_document") ?? rvtPath;
                string levelName = pair.Value<string>("level_name") ?? string.Empty;
                string viewName = pair.Value<string>("view_name") ?? string.Empty;
                string? unitOverride = pair.Value<string>("unit_override");
                double toleranceMm = Math.Max(1.0, pair.Value<double?>("tolerance_mm") ?? 25.0);
                double blockTolMm = Math.Max(5.0, pair.Value<double?>("block_tolerance_mm") ?? Math.Max(150.0, toleranceMm * 3.0));
                double offsetX = 0.0, offsetY = 0.0;
                if (pair["offset_mm"] is JArray off && off.Count >= 2)
                {
                    offsetX = off[0]?.Value<double>() ?? 0.0;
                    offsetY = off[1]?.Value<double>() ?? 0.0;
                }
                var layerMap = pair["layer_map"] as JObject;

                string? openedTitle = null;
                bool openedByAudit = false;

                try
                {
                    // 1. Acquire CAD snapshot (inline or headless accoreconsole.exe)
                    JObject cadSnapshot;
                    if (pair["cad_snapshot"] is JObject inlineCad)
                    {
                        cadSnapshot = inlineCad;
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(dwgPath) || !File.Exists(dwgPath))
                            throw new FileNotFoundException($"DWG file not found: '{dwgPath}'.");
                        if (string.IsNullOrWhiteSpace(accorePath) || !File.Exists(accorePath))
                            throw new InvalidOperationException("AutoCAD Core Console (accoreconsole.exe) not found for headless DWG extraction.");

                        var ext = await HeadlessCadTool.ExtractSingleDwgAsync(
                            accorePath!, dwgPath, snapDir, unitOverride,
                            maxSegments: 8000, maxBlocks: 4000, maxTexts: 4000,
                            timeoutSec: 90, includeInlineData: true, ct: ct).ConfigureAwait(false);

                        if (!ext.Value<bool>("ok") || ext["snapshot"] is not JObject snapObj)
                            throw new InvalidOperationException($"Headless DWG extraction failed for '{dwgPath}': {ext.Value<string>("error")}");
                        cadSnapshot = snapObj;
                    }

                    // 2. Acquire Revit snapshot (inline or background Revit session)
                    JObject revitSnapshot;
                    if (pair["revit_snapshot"] is JObject inlineRevit)
                    {
                        revitSnapshot = inlineRevit;
                    }
                    else
                    {
                        string effectiveTarget = targetDoc;
                        if (!string.IsNullOrWhiteSpace(rvtPath) && BatchQueueOrchestrator.LooksLikeRevitFilePath(rvtPath))
                        {
                            var openResp = await registry.DispatchAsync(new ToolRequest
                            {
                                Tool = "scio_open_document",
                                Arguments = new JObject
                                {
                                    ["path"] = rvtPath,
                                    ["activate"] = false,
                                    ["detach"] = true,
                                    ["audit"] = false
                                }
                            }, ct).ConfigureAwait(false);

                            if (!openResp.Ok)
                                throw new InvalidOperationException($"Failed to open '{rvtPath}' in Revit background: {openResp.Error?.Message}");

                            openedByAudit = true;
                            openedTitle = (openResp.Data as JObject)?.Value<string>("title");
                            if (!string.IsNullOrWhiteSpace(openedTitle))
                                effectiveTarget = openedTitle!;
                        }

                        var snapArgs = new JObject { ["target_document"] = effectiveTarget };
                        if (!string.IsNullOrWhiteSpace(levelName)) snapArgs["level_name"] = levelName;
                        if (!string.IsNullOrWhiteSpace(viewName)) snapArgs["view_name"] = viewName;

                        var revResp = await registry.DispatchAsync(new ToolRequest
                        {
                            Tool = "scio_cad_revit_snapshot",
                            TargetDocument = effectiveTarget,
                            Arguments = snapArgs
                        }, ct).ConfigureAwait(false);

                        if (!revResp.Ok || revResp.Data is not JObject revData)
                            throw new InvalidOperationException($"Failed to snapshot Revit document '{effectiveTarget}': {revResp.Error?.Message}");

                        revitSnapshot = revData;
                    }

                    // 3. Compute deterministic CAD vs Revit diff
                    JObject diff = ComputePairDiff(
                        cadSnapshot, revitSnapshot, dwgPath, rvtPath,
                        levelName, viewName, toleranceMm, blockTolMm, offsetX, offsetY, layerMap);

                    int pairFindings = diff["summary"]?.Value<int>("total_findings") ?? 0;
                    totalFindings += pairFindings;
                    pairsOk++;

                    pairReports.Add(new JObject
                    {
                        ["ok"] = true,
                        ["dwg_path"] = dwgPath,
                        ["rvt_path"] = rvtPath,
                        ["target_document"] = targetDoc,
                        ["level_name"] = levelName,
                        ["view_name"] = viewName,
                        ["unit_override"] = unitOverride,
                        ["layer_map"] = layerMap,
                        ["diff"] = diff
                    });
                }
                catch (Exception ex)
                {
                    pairsFailed++;
                    pairReports.Add(new JObject
                    {
                        ["ok"] = false,
                        ["dwg_path"] = dwgPath,
                        ["rvt_path"] = rvtPath,
                        ["target_document"] = targetDoc,
                        ["error"] = ex.Message
                    });
                }
                finally
                {
                    if (openedByAudit && !string.IsNullOrWhiteSpace(openedTitle))
                    {
                        try
                        {
                            await registry.DispatchAsync(new ToolRequest
                            {
                                Tool = "scio_document_session",
                                Arguments = new JObject
                                {
                                    ["action"] = "close",
                                    ["title"] = openedTitle!,
                                    ["save_modified"] = false
                                }
                            }, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch { }
                    }
                }
            }

            sw.Stop();
            string jsonPath = Path.Combine(outDir, $"{auditId}.json");
            string mdPath = Path.Combine(outDir, $"{auditId}.md");

            var fullReport = new JObject
            {
                ["schema"] = "sutra.cad_revit_audit.v1",
                ["audit_id"] = auditId,
                ["generated_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["pairs_total"] = pairs.Count,
                ["pairs_ok"] = pairsOk,
                ["pairs_failed"] = pairsFailed,
                ["total_findings"] = totalFindings,
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["pairs"] = pairReports
            };

            File.WriteAllText(jsonPath, fullReport.ToString(Formatting.Indented), Encoding.UTF8);
            File.WriteAllText(mdPath, RenderAuditMarkdown(fullReport), Encoding.UTF8);

            // Compact return payload to keep chat context lean
            var compactPairs = new JArray();
            foreach (var p in pairReports.OfType<JObject>())
            {
                compactPairs.Add(new JObject
                {
                    ["ok"] = p["ok"],
                    ["dwg"] = Path.GetFileName(p.Value<string>("dwg_path") ?? string.Empty),
                    ["rvt"] = Path.GetFileName(p.Value<string>("rvt_path") ?? p.Value<string>("target_document") ?? string.Empty),
                    ["summary"] = p["diff"]?["summary"],
                    ["cad_link_status"] = p["diff"]?["cad_link"]?["status"],
                    ["error"] = p["error"]
                });
            }

            return new JObject
            {
                ["operation"] = "audit",
                ["audit_id"] = auditId,
                ["pairs_total"] = pairs.Count,
                ["pairs_ok"] = pairsOk,
                ["pairs_failed"] = pairsFailed,
                ["total_findings"] = totalFindings,
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["report_json"] = jsonPath,
                ["report_md"] = mdPath,
                ["pairs_summary"] = compactPairs
            };
        }

        private static JObject HandlePlanUpdate(JObject args, string outDir)
        {
            string auditId = (args.Value<string>("audit_id") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(auditId))
                throw new ToolRefusalException("Provide 'audit_id' from a prior scio_cad_revit_diff(operation:'audit') run.");

            string auditJsonPath = Path.Combine(outDir, $"{auditId}.json");
            if (!File.Exists(auditJsonPath))
                throw new ToolRefusalException($"Audit report '{auditId}' not found at '{auditJsonPath}'.");

            var actions = (args["actions"] as JArray ?? new JArray())
                .Select(t => t?.ToString()?.Trim().ToLowerInvariant())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (actions.Count == 0)
                actions.AddRange(new[] { "relink_cad", "link_missing_cad" });

            foreach (string a in actions)
            {
                if (!SupportedUpdateActions.Contains(a))
                    throw new ToolRefusalException($"Unsupported update action '{a}'. Allowed: {string.Join(", ", SupportedUpdateActions)}.");
            }

            bool overwriteInPlace = args.Value<bool?>("overwrite_in_place") ?? false;
            string saveAsSuffix = args.Value<string>("save_as_suffix") ?? "_updated";

            var auditDoc = JObject.Parse(File.ReadAllText(auditJsonPath, Encoding.UTF8));
            var plannedSteps = new JArray();
            foreach (var p in (auditDoc["pairs"] as JArray ?? new JArray()).OfType<JObject>())
            {
                if (p.Value<bool?>("ok") != true) continue;
                string dwgPath = p.Value<string>("dwg_path") ?? string.Empty;
                string rvtPath = p.Value<string>("rvt_path") ?? string.Empty;
                var diff = p["diff"] as JObject;
                var cadLink = diff?["cad_link"] as JObject;
                string linkState = cadLink?.Value<string>("status") ?? "missing";

                var stepActions = new JArray();
                if (actions.Contains("relink_cad") && (linkState == "outdated_path" || linkState == "unloaded" || linkState == "matched"))
                    stepActions.Add($"relink_cad -> {Path.GetFileName(dwgPath)}");
                if (actions.Contains("link_missing_cad") && linkState == "missing")
                    stepActions.Add($"link_missing_cad -> {Path.GetFileName(dwgPath)}");
                if (actions.Contains("sync_grids") && (diff?["summary"]?.Value<int>("grids_cad_only") ?? 0) > 0)
                    stepActions.Add($"sync_grids (+{diff?["summary"]?.Value<int>("grids_cad_only")} candidate(s))");
                if (actions.Contains("create_missing_walls") && (diff?["summary"]?.Value<int>("walls_cad_only") ?? 0) > 0)
                    stepActions.Add($"create_missing_walls (+{diff?["summary"]?.Value<int>("walls_cad_only")} candidate(s))");

                string outputRvt = overwriteInPlace || string.IsNullOrWhiteSpace(rvtPath)
                    ? rvtPath
                    : BuildSaveAsPath(rvtPath, saveAsSuffix);

                plannedSteps.Add(new JObject
                {
                    ["rvt_path"] = rvtPath,
                    ["output_rvt_path"] = outputRvt,
                    ["dwg_path"] = dwgPath,
                    ["planned_actions"] = stepActions
                });
            }

            string token = GenerateConfirmationToken(auditId, actions, saveAsSuffix, overwriteInPlace);
            PendingPlans[token] = new PendingUpdatePlan
            {
                Token = token,
                AuditId = auditId,
                AuditJsonPath = auditJsonPath,
                Actions = actions,
                SaveAsSuffix = saveAsSuffix,
                OverwriteInPlace = overwriteInPlace,
                ExpiresUtc = DateTime.UtcNow.AddMinutes(15)
            };

            return new JObject
            {
                ["operation"] = "plan_update",
                ["dry_run"] = true,
                ["audit_id"] = auditId,
                ["actions"] = new JArray(actions),
                ["overwrite_in_place"] = overwriteInPlace,
                ["save_as_suffix"] = saveAsSuffix,
                ["confirmation_token"] = token,
                ["expires_in_minutes"] = 15,
                ["planned_models"] = plannedSteps
            };
        }

        private static async Task<JObject> HandleApplyUpdateAsync(
            ServerToolRegistry registry,
            JObject args,
            string outDir,
            CancellationToken ct)
        {
            string token = (args.Value<string>("confirmation_token") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(token) || !PendingPlans.TryRemove(token, out var plan))
                throw new ToolRefusalException("Invalid or missing 'confirmation_token'. Run operation:'plan_update' first.");

            if (DateTime.UtcNow > plan.ExpiresUtc)
                throw new ToolRefusalException("Confirmation token has expired. Run operation:'plan_update' again.");

            string? reqAuditId = args.Value<string>("audit_id")?.Trim();
            if (!string.IsNullOrWhiteSpace(reqAuditId) && !string.Equals(reqAuditId, plan.AuditId, StringComparison.Ordinal))
                throw new ToolRefusalException($"audit_id '{reqAuditId}' does not match confirmation token (expected '{plan.AuditId}').");

            var auditDoc = JObject.Parse(File.ReadAllText(plan.AuditJsonPath, Encoding.UTF8));
            string updateId = "update-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var sw = Stopwatch.StartNew();

            var pairsByModel = (auditDoc["pairs"] as JArray ?? new JArray())
                .OfType<JObject>()
                .Where(p => p.Value<bool?>("ok") == true)
                .GroupBy(p => p.Value<string>("rvt_path") ?? p.Value<string>("target_document") ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var modelResults = new JArray();
            int modelsUpdated = 0, modelsFailed = 0;

            foreach (var group in pairsByModel)
            {
                ct.ThrowIfCancellationRequested();
                string rvtKey = group.Key;
                string? openedTitle = null;
                bool openedByUpdate = false;
                var stepLog = new JArray();
                bool modelError = false;
                string? savedPath = null;

                try
                {
                    string effectiveTarget = rvtKey;
                    if (BatchQueueOrchestrator.LooksLikeRevitFilePath(rvtKey))
                    {
                        var openResp = await registry.DispatchAsync(new ToolRequest
                        {
                            Tool = "scio_open_document",
                            Arguments = new JObject
                            {
                                ["path"] = rvtKey,
                                ["activate"] = false,
                                ["detach"] = false,
                                ["audit"] = false
                            }
                        }, ct).ConfigureAwait(false);

                        stepLog.Add(StepEntry("scio_open_document", openResp));
                        if (!openResp.Ok)
                            throw new InvalidOperationException($"Could not open '{rvtKey}' in background: {openResp.Error?.Message}");

                        openedByUpdate = true;
                        openedTitle = (openResp.Data as JObject)?.Value<string>("title");
                        if (!string.IsNullOrWhiteSpace(openedTitle))
                            effectiveTarget = openedTitle!;
                    }

                    foreach (var pair in group)
                    {
                        string dwgPath = pair.Value<string>("dwg_path") ?? string.Empty;
                        string viewName = pair.Value<string>("view_name") ?? string.Empty;
                        string unit = pair.Value<string>("unit_override") ?? "m";
                        var diff = pair["diff"] as JObject;
                        var cadLink = diff?["cad_link"] as JObject;
                        string linkState = cadLink?.Value<string>("status") ?? "missing";
                        long? linkTypeId = cadLink?.Value<long?>("link_type_id");
                        long? linkedImportId = null;

                        if (plan.Actions.Contains("relink_cad") && linkTypeId.HasValue && linkState != "missing")
                        {
                            var relinkResp = await registry.DispatchAsync(new ToolRequest
                            {
                                Tool = "scio_cad_relink",
                                TargetDocument = effectiveTarget,
                                DryRun = false,
                                Arguments = new JObject
                                {
                                    ["target_document"] = effectiveTarget,
                                    ["link_type_id"] = linkTypeId.Value,
                                    ["new_dwg_path"] = dwgPath,
                                    ["dry_run"] = false
                                }
                            }, ct).ConfigureAwait(false);
                            stepLog.Add(StepEntry("scio_cad_relink", relinkResp));
                            if (!relinkResp.Ok) modelError = true;
                        }
                        else if (plan.Actions.Contains("link_missing_cad") && linkState == "missing" && !string.IsNullOrWhiteSpace(dwgPath))
                        {
                            var linkArgs = new JObject
                            {
                                ["target_document"] = effectiveTarget,
                                ["dwg_path"] = dwgPath,
                                ["unit"] = unit,
                                ["this_view_only"] = true,
                                ["dry_run"] = false
                            };
                            if (!string.IsNullOrWhiteSpace(viewName))
                                linkArgs["view_name"] = viewName;

                            var linkResp = await registry.DispatchAsync(new ToolRequest
                            {
                                Tool = "scio_cad_link",
                                TargetDocument = effectiveTarget,
                                DryRun = false,
                                Arguments = linkArgs
                            }, ct).ConfigureAwait(false);
                            stepLog.Add(StepEntry("scio_cad_link", linkResp));
                            if (linkResp.Ok)
                                linkedImportId = (linkResp.Data as JObject)?.Value<long?>("id");
                            else
                                modelError = true;
                        }

                        var layerMap = pair["layer_map"] as JObject;
                        if (linkedImportId.HasValue && plan.Actions.Contains("sync_grids"))
                        {
                            string? gridLayer = FirstLayer(layerMap?["grids"]);
                            if (!string.IsNullOrWhiteSpace(gridLayer))
                            {
                                var gResp = await registry.DispatchAsync(new ToolRequest
                                {
                                    Tool = "scio_cad_to_grids",
                                    TargetDocument = effectiveTarget,
                                    DryRun = false,
                                    Arguments = new JObject
                                    {
                                        ["target_document"] = effectiveTarget,
                                        ["import_id"] = linkedImportId.Value,
                                        ["layer_name"] = gridLayer!,
                                        ["dry_run"] = false
                                    }
                                }, ct).ConfigureAwait(false);
                                stepLog.Add(StepEntry("scio_cad_to_grids", gResp));
                                if (!gResp.Ok) modelError = true;
                            }
                        }

                        if (linkedImportId.HasValue && plan.Actions.Contains("create_missing_walls"))
                        {
                            string? wallLayer = FirstLayer(layerMap?["walls"]);
                            if (!string.IsNullOrWhiteSpace(wallLayer))
                            {
                                var wResp = await registry.DispatchAsync(new ToolRequest
                                {
                                    Tool = "scio_cad_to_walls",
                                    TargetDocument = effectiveTarget,
                                    DryRun = false,
                                    Arguments = new JObject
                                    {
                                        ["target_document"] = effectiveTarget,
                                        ["import_id"] = linkedImportId.Value,
                                        ["layer_name"] = wallLayer!,
                                        ["dry_run"] = false
                                    }
                                }, ct).ConfigureAwait(false);
                                stepLog.Add(StepEntry("scio_cad_to_walls", wResp));
                                if (!wResp.Ok) modelError = true;
                            }
                        }
                    }

                    // Save deliverable
                    var saveArgs = new JObject { ["target_document"] = effectiveTarget };
                    if (!plan.OverwriteInPlace && BatchQueueOrchestrator.LooksLikeRevitFilePath(rvtKey))
                    {
                        savedPath = BuildSaveAsPath(rvtKey, plan.SaveAsSuffix);
                        saveArgs["save_as_path"] = savedPath;
                        saveArgs["overwrite"] = true;
                    }
                    else
                    {
                        savedPath = rvtKey;
                    }

                    var saveResp = await registry.DispatchAsync(new ToolRequest
                    {
                        Tool = "scio_save_document",
                        TargetDocument = effectiveTarget,
                        Arguments = saveArgs
                    }, ct).ConfigureAwait(false);
                    stepLog.Add(StepEntry("scio_save_document", saveResp));
                    if (!saveResp.Ok) modelError = true;

                    if (!modelError) modelsUpdated++;
                    else modelsFailed++;
                }
                catch (Exception ex)
                {
                    modelError = true;
                    modelsFailed++;
                    stepLog.Add(new JObject { ["tool"] = "exception", ["ok"] = false, ["summary"] = ex.Message });
                }
                finally
                {
                    if (openedByUpdate && !string.IsNullOrWhiteSpace(openedTitle))
                    {
                        try
                        {
                            var closeResp = await registry.DispatchAsync(new ToolRequest
                            {
                                Tool = "scio_document_session",
                                Arguments = new JObject
                                {
                                    ["action"] = "close",
                                    ["title"] = openedTitle!,
                                    ["save_modified"] = false
                                }
                            }, CancellationToken.None).ConfigureAwait(false);
                            stepLog.Add(StepEntry("scio_document_session:close", closeResp));
                        }
                        catch { }
                    }
                }

                modelResults.Add(new JObject
                {
                    ["source_rvt"] = rvtKey,
                    ["output_rvt"] = savedPath,
                    ["ok"] = !modelError,
                    ["steps"] = stepLog
                });
            }

            sw.Stop();
            Directory.CreateDirectory(outDir);
            string jsonPath = Path.Combine(outDir, $"{updateId}.json");
            var report = new JObject
            {
                ["schema"] = "sutra.cad_revit_update.v1",
                ["update_id"] = updateId,
                ["audit_id"] = plan.AuditId,
                ["generated_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["actions"] = new JArray(plan.Actions),
                ["models_updated"] = modelsUpdated,
                ["models_failed"] = modelsFailed,
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["models"] = modelResults
            };
            File.WriteAllText(jsonPath, report.ToString(Formatting.Indented), Encoding.UTF8);

            return new JObject
            {
                ["operation"] = "apply_update",
                ["update_id"] = updateId,
                ["audit_id"] = plan.AuditId,
                ["models_updated"] = modelsUpdated,
                ["models_failed"] = modelsFailed,
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["report_json"] = jsonPath,
                ["models"] = modelResults
            };
        }

        /// <summary>
        /// Pure, deterministic CAD-vs-Revit geometric and semantic comparator.
        /// </summary>
        public static JObject ComputePairDiff(
            JObject cadSnapshot,
            JObject revitSnapshot,
            string dwgPath,
            string rvtPath,
            string levelName,
            string viewName,
            double toleranceMm,
            double blockTolMm,
            double offsetX,
            double offsetY,
            JObject? layerMap)
        {
            var gridLayers = ReadLayerFilter(layerMap?["grids"]);
            var wallLayers = ReadLayerFilter(layerMap?["walls"]);
            var blockLayers = ReadLayerFilter(layerMap?["blocks"]);
            var textLayers = ReadLayerFilter(layerMap?["texts"]);

            var cadLines = (cadSnapshot["lines"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var cadBlocks = (cadSnapshot["blocks"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var cadTexts = (cadSnapshot["texts"] as JArray ?? new JArray()).OfType<JObject>().ToList();

            var revGrids = (revitSnapshot["grids"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var revWalls = (revitSnapshot["walls"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var revFamilies = (revitSnapshot["families"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var revTexts = (revitSnapshot["texts"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var revLinks = (revitSnapshot["cad_links"] as JArray ?? new JArray()).OfType<JObject>().ToList();

            // 1. Grids comparison
            var cadGridSegs = cadLines
                .Where(l => MatchesLayer(l.Value<string>("layer"), gridLayers, defaultAutoKeywords: new[] { "grid", "eje", "axis" }))
                .Select(l => ShiftSeg(l, offsetX, offsetY))
                .ToList();
            var gridsDiff = CompareSegments(cadGridSegs, revGrids, toleranceMm, isGrid: true);

            // 2. Walls comparison
            var cadWallSegs = cadLines
                .Where(l => wallLayers.Count > 0
                    ? MatchesLayer(l.Value<string>("layer"), wallLayers, defaultAutoKeywords: null)
                    : !MatchesLayer(l.Value<string>("layer"), gridLayers, defaultAutoKeywords: new[] { "grid", "eje", "axis" }))
                .Select(l => ShiftSeg(l, offsetX, offsetY))
                .ToList();
            var wallsDiff = CompareSegments(cadWallSegs, revWalls, toleranceMm, isGrid: false);

            // 3. Blocks vs FamilyInstances comparison
            var cadBlockPts = cadBlocks
                .Where(b => blockLayers.Count == 0 || MatchesLayer(b.Value<string>("layer"), blockLayers, null))
                .Select(b => new PointItem
                {
                    Label = b.Value<string>("name") ?? string.Empty,
                    Layer = b.Value<string>("layer") ?? string.Empty,
                    X = (b.Value<double?>("x_mm") ?? 0.0) + offsetX,
                    Y = (b.Value<double?>("y_mm") ?? 0.0) + offsetY,
                    RotDeg = b.Value<double?>("rot_deg") ?? 0.0
                })
                .ToList();
            var revFamPts = revFamilies
                .Select(f => new PointItem
                {
                    Id = f.Value<long?>("id") ?? 0,
                    Label = $"{f.Value<string>("family_name")}:{f.Value<string>("type_name")}",
                    Layer = f.Value<string>("category") ?? string.Empty,
                    X = f.Value<double?>("x_mm") ?? 0.0,
                    Y = f.Value<double?>("y_mm") ?? 0.0,
                    RotDeg = f.Value<double?>("rot_deg") ?? 0.0
                })
                .ToList();
            var blocksDiff = ComparePoints(cadBlockPts, revFamPts, blockTolMm);

            // 4. Texts / Annotations comparison
            var cadTextItems = cadTexts
                .Where(t => textLayers.Count == 0 || MatchesLayer(t.Value<string>("layer"), textLayers, null))
                .Select(t => new TextItem
                {
                    Text = NormalizeText(t.Value<string>("text")),
                    Layer = t.Value<string>("layer") ?? string.Empty,
                    X = (t.Value<double?>("x_mm") ?? 0.0) + offsetX,
                    Y = (t.Value<double?>("y_mm") ?? 0.0) + offsetY
                })
                .Where(t => !string.IsNullOrEmpty(t.Text))
                .ToList();
            var revTextItems = revTexts
                .Select(t => new TextItem
                {
                    Id = t.Value<long?>("id") ?? 0,
                    Text = NormalizeText(t.Value<string>("text")),
                    Layer = t.Value<string>("view") ?? string.Empty,
                    X = t.Value<double?>("x_mm") ?? 0.0,
                    Y = t.Value<double?>("y_mm") ?? 0.0
                })
                .Where(t => !string.IsNullOrEmpty(t.Text))
                .ToList();
            var textsDiff = CompareTexts(cadTextItems, revTextItems, Math.Max(250.0, blockTolMm));

            // 5. CAD Link status in Revit
            JObject cadLinkAudit = EvaluateCadLinkStatus(dwgPath, revLinks);

            int findings =
                gridsDiff.Value<int>("moved_count") + gridsDiff.Value<int>("cad_only_count") + gridsDiff.Value<int>("revit_only_count") +
                wallsDiff.Value<int>("moved_count") + wallsDiff.Value<int>("cad_only_count") + wallsDiff.Value<int>("revit_only_count") +
                blocksDiff.Value<int>("moved_count") + blocksDiff.Value<int>("cad_only_count") + blocksDiff.Value<int>("revit_only_count") +
                textsDiff.Value<int>("cad_only_count") + textsDiff.Value<int>("revit_only_count") +
                (cadLinkAudit.Value<string>("status") == "matched" ? 0 : 1);

            return new JObject
            {
                ["tolerance_mm"] = toleranceMm,
                ["block_tolerance_mm"] = blockTolMm,
                ["summary"] = new JObject
                {
                    ["total_findings"] = findings,
                    ["grids_matched"] = gridsDiff["matched_count"],
                    ["grids_moved"] = gridsDiff["moved_count"],
                    ["grids_cad_only"] = gridsDiff["cad_only_count"],
                    ["grids_revit_only"] = gridsDiff["revit_only_count"],
                    ["walls_matched"] = wallsDiff["matched_count"],
                    ["walls_moved"] = wallsDiff["moved_count"],
                    ["walls_cad_only"] = wallsDiff["cad_only_count"],
                    ["walls_revit_only"] = wallsDiff["revit_only_count"],
                    ["blocks_matched"] = blocksDiff["matched_count"],
                    ["blocks_moved"] = blocksDiff["moved_count"],
                    ["blocks_cad_only"] = blocksDiff["cad_only_count"],
                    ["blocks_revit_only"] = blocksDiff["revit_only_count"],
                    ["texts_matched"] = textsDiff["matched_count"],
                    ["texts_cad_only"] = textsDiff["cad_only_count"],
                    ["texts_revit_only"] = textsDiff["revit_only_count"],
                    ["cad_link_status"] = cadLinkAudit["status"]
                },
                ["cad_link"] = cadLinkAudit,
                ["grids"] = gridsDiff,
                ["walls"] = wallsDiff,
                ["blocks_vs_families"] = blocksDiff,
                ["texts"] = textsDiff
            };
        }

        private sealed class SegItem
        {
            public long Id;
            public string Label = string.Empty;
            public string Layer = string.Empty;
            public double X1, Y1, X2, Y2;
            public double MidX => (X1 + X2) * 0.5;
            public double MidY => (Y1 + Y2) * 0.5;
            public double Length => Math.Sqrt((X2 - X1) * (X2 - X1) + (Y2 - Y1) * (Y2 - Y1));
            public double AngleModPi
            {
                get
                {
                    double a = Math.Atan2(Y2 - Y1, X2 - X1);
                    if (a < 0) a += Math.PI;
                    if (a >= Math.PI) a -= Math.PI;
                    return a;
                }
            }
        }

        private sealed class PointItem
        {
            public long Id;
            public string Label = string.Empty;
            public string Layer = string.Empty;
            public double X, Y, RotDeg;
        }

        private sealed class TextItem
        {
            public long Id;
            public string Text = string.Empty;
            public string Layer = string.Empty;
            public double X, Y;
        }

        private static SegItem ShiftSeg(JObject o, double dx, double dy) => new SegItem
        {
            Layer = o.Value<string>("layer") ?? string.Empty,
            X1 = (o.Value<double?>("x1_mm") ?? 0.0) + dx,
            Y1 = (o.Value<double?>("y1_mm") ?? 0.0) + dy,
            X2 = (o.Value<double?>("x2_mm") ?? 0.0) + dx,
            Y2 = (o.Value<double?>("y2_mm") ?? 0.0) + dy
        };

        private static JObject CompareSegments(List<SegItem> cadSegs, List<JObject> revObjs, double tolMm, bool isGrid)
        {
            var revSegs = revObjs.Select(r => new SegItem
            {
                Id = r.Value<long?>("id") ?? 0,
                Label = isGrid ? (r.Value<string>("name") ?? string.Empty) : (r.Value<string>("type_name") ?? string.Empty),
                X1 = r.Value<double?>("x1_mm") ?? 0.0,
                Y1 = r.Value<double?>("y1_mm") ?? 0.0,
                X2 = r.Value<double?>("x2_mm") ?? 0.0,
                Y2 = r.Value<double?>("y2_mm") ?? 0.0
            }).ToList();

            var usedRev = new HashSet<int>();
            int matched = 0;
            var moved = new JArray();
            var cadOnly = new JArray();
            double searchBand = Math.Max(500.0, tolMm * 10.0);

            foreach (var cs in cadSegs)
            {
                int bestIdx = -1;
                double bestDist = double.MaxValue;
                for (int j = 0; j < revSegs.Count; j++)
                {
                    if (usedRev.Contains(j)) continue;
                    var rs = revSegs[j];
                    double angDiff = Math.Abs(cs.AngleModPi - rs.AngleModPi);
                    if (angDiff > Math.PI * 0.5) angDiff = Math.PI - angDiff;
                    if (angDiff > 0.12) continue; // > ~7 deg orientation mismatch

                    double d = SegmentDistanceMm(cs, rs);
                    if (d < bestDist && d <= searchBand)
                    {
                        bestDist = d;
                        bestIdx = j;
                    }
                }

                if (bestIdx >= 0)
                {
                    usedRev.Add(bestIdx);
                    if (bestDist <= tolMm)
                    {
                        matched++;
                    }
                    else
                    {
                        var rs = revSegs[bestIdx];
                        if (moved.Count < 100)
                        {
                            moved.Add(new JObject
                            {
                                ["revit_id"] = rs.Id,
                                ["revit_label"] = rs.Label,
                                ["cad_layer"] = cs.Layer,
                                ["delta_mm"] = Math.Round(bestDist, 1),
                                ["cad_mid_mm"] = new JArray(Math.Round(cs.MidX, 1), Math.Round(cs.MidY, 1)),
                                ["revit_mid_mm"] = new JArray(Math.Round(rs.MidX, 1), Math.Round(rs.MidY, 1))
                            });
                        }
                    }
                }
                else if (cadOnly.Count < 100)
                {
                    cadOnly.Add(new JObject
                    {
                        ["cad_layer"] = cs.Layer,
                        ["x1_mm"] = Math.Round(cs.X1, 1),
                        ["y1_mm"] = Math.Round(cs.Y1, 1),
                        ["x2_mm"] = Math.Round(cs.X2, 1),
                        ["y2_mm"] = Math.Round(cs.Y2, 1),
                        ["length_mm"] = Math.Round(cs.Length, 1)
                    });
                }
            }

            var revOnly = new JArray();
            int revOnlyTotal = 0;
            for (int j = 0; j < revSegs.Count; j++)
            {
                if (usedRev.Contains(j)) continue;
                revOnlyTotal++;
                if (revOnly.Count < 100)
                {
                    var rs = revSegs[j];
                    revOnly.Add(new JObject
                    {
                        ["revit_id"] = rs.Id,
                        ["label"] = rs.Label,
                        ["mid_mm"] = new JArray(Math.Round(rs.MidX, 1), Math.Round(rs.MidY, 1)),
                        ["length_mm"] = Math.Round(rs.Length, 1)
                    });
                }
            }

            return new JObject
            {
                ["cad_total"] = cadSegs.Count,
                ["revit_total"] = revSegs.Count,
                ["matched_count"] = matched,
                ["moved_count"] = moved.Count,
                ["cad_only_count"] = cadSegs.Count - matched - moved.Count,
                ["revit_only_count"] = revOnlyTotal,
                ["moved"] = moved,
                ["cad_only"] = cadOnly,
                ["revit_only"] = revOnly
            };
        }

        private static JObject ComparePoints(List<PointItem> cadPts, List<PointItem> revPts, double tolMm)
        {
            var usedRev = new HashSet<int>();
            int matched = 0;
            var moved = new JArray();
            var cadOnly = new JArray();
            double searchBand = Math.Max(600.0, tolMm * 4.0);

            foreach (var cp in cadPts)
            {
                int bestIdx = -1;
                double bestDist = double.MaxValue;
                for (int j = 0; j < revPts.Count; j++)
                {
                    if (usedRev.Contains(j)) continue;
                    double d = Math.Sqrt((cp.X - revPts[j].X) * (cp.X - revPts[j].X) + (cp.Y - revPts[j].Y) * (cp.Y - revPts[j].Y));
                    if (d < bestDist && d <= searchBand)
                    {
                        bestDist = d;
                        bestIdx = j;
                    }
                }

                if (bestIdx >= 0)
                {
                    usedRev.Add(bestIdx);
                    var rp = revPts[bestIdx];
                    double rotDiff = Math.Abs(((cp.RotDeg - rp.RotDeg + 540.0) % 360.0) - 180.0);
                    if (bestDist <= tolMm && rotDiff <= 10.0)
                    {
                        matched++;
                    }
                    else if (moved.Count < 100)
                    {
                        moved.Add(new JObject
                        {
                            ["cad_block"] = cp.Label,
                            ["revit_id"] = rp.Id,
                            ["revit_family"] = rp.Label,
                            ["delta_mm"] = Math.Round(bestDist, 1),
                            ["delta_rot_deg"] = Math.Round(rotDiff, 1),
                            ["cad_xy_mm"] = new JArray(Math.Round(cp.X, 1), Math.Round(cp.Y, 1)),
                            ["revit_xy_mm"] = new JArray(Math.Round(rp.X, 1), Math.Round(rp.Y, 1))
                        });
                    }
                }
                else if (cadOnly.Count < 100)
                {
                    cadOnly.Add(new JObject
                    {
                        ["block"] = cp.Label,
                        ["layer"] = cp.Layer,
                        ["xy_mm"] = new JArray(Math.Round(cp.X, 1), Math.Round(cp.Y, 1)),
                        ["rot_deg"] = Math.Round(cp.RotDeg, 1)
                    });
                }
            }

            var revOnly = new JArray();
            int revOnlyTotal = 0;
            for (int j = 0; j < revPts.Count; j++)
            {
                if (usedRev.Contains(j)) continue;
                revOnlyTotal++;
                if (revOnly.Count < 100)
                {
                    var rp = revPts[j];
                    revOnly.Add(new JObject
                    {
                        ["revit_id"] = rp.Id,
                        ["family"] = rp.Label,
                        ["category"] = rp.Layer,
                        ["xy_mm"] = new JArray(Math.Round(rp.X, 1), Math.Round(rp.Y, 1))
                    });
                }
            }

            return new JObject
            {
                ["cad_total"] = cadPts.Count,
                ["revit_total"] = revPts.Count,
                ["matched_count"] = matched,
                ["moved_count"] = moved.Count,
                ["cad_only_count"] = cadPts.Count - matched - moved.Count,
                ["revit_only_count"] = revOnlyTotal,
                ["moved"] = moved,
                ["cad_only"] = cadOnly,
                ["revit_only"] = revOnly
            };
        }

        private static JObject CompareTexts(List<TextItem> cadTexts, List<TextItem> revTexts, double tolMm)
        {
            var usedRev = new HashSet<int>();
            int matched = 0;
            var cadOnly = new JArray();

            foreach (var ctItem in cadTexts)
            {
                int bestIdx = -1;
                double bestDist = double.MaxValue;
                for (int j = 0; j < revTexts.Count; j++)
                {
                    if (usedRev.Contains(j)) continue;
                    if (!string.Equals(ctItem.Text, revTexts[j].Text, StringComparison.OrdinalIgnoreCase)) continue;
                    double d = Math.Sqrt((ctItem.X - revTexts[j].X) * (ctItem.X - revTexts[j].X) + (ctItem.Y - revTexts[j].Y) * (ctItem.Y - revTexts[j].Y));
                    if (d < bestDist && d <= tolMm * 4.0)
                    {
                        bestDist = d;
                        bestIdx = j;
                    }
                }

                if (bestIdx >= 0)
                {
                    usedRev.Add(bestIdx);
                    matched++;
                }
                else if (cadOnly.Count < 100)
                {
                    cadOnly.Add(new JObject
                    {
                        ["text"] = ctItem.Text,
                        ["layer"] = ctItem.Layer,
                        ["xy_mm"] = new JArray(Math.Round(ctItem.X, 1), Math.Round(ctItem.Y, 1))
                    });
                }
            }

            var revOnly = new JArray();
            int revOnlyTotal = 0;
            for (int j = 0; j < revTexts.Count; j++)
            {
                if (usedRev.Contains(j)) continue;
                revOnlyTotal++;
                if (revOnly.Count < 100)
                {
                    revOnly.Add(new JObject
                    {
                        ["revit_id"] = revTexts[j].Id,
                        ["text"] = revTexts[j].Text,
                        ["view"] = revTexts[j].Layer,
                        ["xy_mm"] = new JArray(Math.Round(revTexts[j].X, 1), Math.Round(revTexts[j].Y, 1))
                    });
                }
            }

            return new JObject
            {
                ["cad_total"] = cadTexts.Count,
                ["revit_total"] = revTexts.Count,
                ["matched_count"] = matched,
                ["cad_only_count"] = cadTexts.Count - matched,
                ["revit_only_count"] = revOnlyTotal,
                ["cad_only"] = cadOnly,
                ["revit_only"] = revOnly
            };
        }

        private static JObject EvaluateCadLinkStatus(string dwgPath, List<JObject> revLinks)
        {
            string fileName = Path.GetFileName(dwgPath ?? string.Empty);
            string stem = Path.GetFileNameWithoutExtension(dwgPath ?? string.Empty);
            if (string.IsNullOrWhiteSpace(fileName))
                return new JObject { ["status"] = "unknown" };

            JObject? match = revLinks.FirstOrDefault(l =>
                string.Equals(l.Value<string>("name"), fileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(l.Value<string>("path") ?? string.Empty), fileName, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(stem) && (l.Value<string>("name") ?? string.Empty).IndexOf(stem, StringComparison.OrdinalIgnoreCase) >= 0));

            if (match == null)
            {
                return new JObject
                {
                    ["status"] = "missing",
                    ["expected_path"] = dwgPath
                };
            }

            string currentPath = match.Value<string>("path") ?? string.Empty;
            string revitStatus = match.Value<string>("status") ?? "Unknown";
            bool samePath = !string.IsNullOrWhiteSpace(currentPath) &&
                            !string.IsNullOrWhiteSpace(dwgPath) &&
                            string.Equals(Path.GetFullPath(currentPath), Path.GetFullPath(dwgPath), StringComparison.OrdinalIgnoreCase);

            string state = !string.Equals(revitStatus, "Loaded", StringComparison.OrdinalIgnoreCase)
                ? "unloaded"
                : (samePath ? "matched" : "outdated_path");

            return new JObject
            {
                ["status"] = state,
                ["link_type_id"] = match["link_type_id"],
                ["link_name"] = match["name"],
                ["current_path"] = currentPath,
                ["expected_path"] = dwgPath,
                ["revit_link_status"] = revitStatus
            };
        }

        private static double SegmentDistanceMm(SegItem a, SegItem b)
        {
            double dMid = Math.Sqrt((a.MidX - b.MidX) * (a.MidX - b.MidX) + (a.MidY - b.MidY) * (a.MidY - b.MidY));
            double dEnd1 = Math.Min(
                Math.Sqrt((a.X1 - b.X1) * (a.X1 - b.X1) + (a.Y1 - b.Y1) * (a.Y1 - b.Y1)),
                Math.Sqrt((a.X1 - b.X2) * (a.X1 - b.X2) + (a.Y1 - b.Y2) * (a.Y1 - b.Y2)));
            double dEnd2 = Math.Min(
                Math.Sqrt((a.X2 - b.X1) * (a.X2 - b.X1) + (a.Y2 - b.Y1) * (a.Y2 - b.Y1)),
                Math.Sqrt((a.X2 - b.X2) * (a.X2 - b.X2) + (a.Y2 - b.Y2) * (a.Y2 - b.Y2)));
            return Math.Min(dMid, (dEnd1 + dEnd2) * 0.5);
        }

        private static List<JObject> ExpandPairs(JObject args)
        {
            var list = new List<JObject>();
            if (args["pairs"] is JArray arr)
            {
                foreach (var p in arr.OfType<JObject>())
                    list.Add(p);
            }

            string? dwgFolder = args.Value<string>("dwg_folder");
            if (!string.IsNullOrWhiteSpace(dwgFolder) && Directory.Exists(dwgFolder))
            {
                string pattern = args.Value<string>("pattern") ?? "*.dwg";
                string rvtPath = args.Value<string>("rvt_path") ?? string.Empty;
                string targetDoc = args.Value<string>("target_document") ?? rvtPath;
                foreach (string dwg in Directory.GetFiles(dwgFolder, pattern, SearchOption.TopDirectoryOnly).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var p = new JObject
                    {
                        ["dwg_path"] = dwg,
                        ["rvt_path"] = rvtPath,
                        ["target_document"] = targetDoc
                    };
                    if (args["level_name"] != null) p["level_name"] = args["level_name"];
                    if (args["view_name"] != null) p["view_name"] = args["view_name"];
                    if (args["unit_override"] != null) p["unit_override"] = args["unit_override"];
                    if (args["tolerance_mm"] != null) p["tolerance_mm"] = args["tolerance_mm"];
                    if (args["layer_map"] != null) p["layer_map"] = args["layer_map"];
                    list.Add(p);
                }
            }

            return list;
        }

        private static List<string> ReadLayerFilter(JToken? token)
        {
            var res = new List<string>();
            if (token is JArray arr)
            {
                foreach (var t in arr)
                    if (!string.IsNullOrWhiteSpace(t?.ToString())) res.Add(t!.ToString().Trim());
            }
            else if (token != null && token.Type == JTokenType.String && !string.IsNullOrWhiteSpace(token.ToString()))
            {
                res.Add(token.ToString().Trim());
            }
            return res;
        }

        private static bool MatchesLayer(string? layer, List<string> explicitLayers, string[]? defaultAutoKeywords)
        {
            string lyr = (layer ?? string.Empty).Trim();
            if (explicitLayers.Count > 0)
                return explicitLayers.Any(f => lyr.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);
            if (defaultAutoKeywords != null && defaultAutoKeywords.Length > 0)
                return defaultAutoKeywords.Any(k => lyr.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
            return true;
        }

        private static string? FirstLayer(JToken? token) => ReadLayerFilter(token).FirstOrDefault();

        private static string NormalizeText(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            var parts = s!.Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" ", parts);
        }

        private static string BuildSaveAsPath(string rvtPath, string suffix)
        {
            string dir = Path.GetDirectoryName(rvtPath) ?? string.Empty;
            string stem = Path.GetFileNameWithoutExtension(rvtPath);
            string ext = Path.GetExtension(rvtPath);
            if (string.IsNullOrEmpty(ext)) ext = ".rvt";
            return Path.Combine(dir, stem + suffix + ext);
        }

        private static string GenerateConfirmationToken(string auditId, List<string> actions, string suffix, bool overwrite)
        {
            string payload = $"{auditId}|{string.Join(",", actions)}|{suffix}|{overwrite}|{Guid.NewGuid():N}";
            using var sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(payload));
            return "sutra-upd-" + BitConverter.ToString(bytes, 0, 8).Replace("-", "").ToLowerInvariant();
        }

        private static JObject StepEntry(string tool, ToolResponse resp) => new JObject
        {
            ["tool"] = tool,
            ["ok"] = resp.Ok,
            ["summary"] = resp.Summary ?? resp.Error?.Message ?? string.Empty,
            ["error_code"] = resp.Error?.Code
        };

        private static string RenderAuditMarkdown(JObject report)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# Sutra CAD vs. Revit Audit Report — `{report["audit_id"]}`");
            sb.AppendLine();
            sb.AppendLine($"- **Generated (UTC):** {report["generated_utc"]}");
            sb.AppendLine($"- **Pairs:** {report["pairs_total"]} (OK: {report["pairs_ok"]}, Failed: {report["pairs_failed"]})");
            sb.AppendLine($"- **Total Findings:** {report["total_findings"]} · **Elapsed:** {report["elapsed_ms"]} ms");
            sb.AppendLine();
            sb.AppendLine("| DWG | Revit Model | CAD Link | Grids (M/Mv/C/R) | Walls (M/Mv/C/R) | Blocks (M/Mv/C/R) | Texts (M/C/R) | Findings |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | ---: |");

            foreach (var p in (report["pairs"] as JArray ?? new JArray()).OfType<JObject>())
            {
                string dwg = Path.GetFileName(p.Value<string>("dwg_path") ?? string.Empty);
                string rvt = Path.GetFileName(p.Value<string>("rvt_path") ?? p.Value<string>("target_document") ?? string.Empty);
                if (p.Value<bool?>("ok") != true)
                {
                    sb.AppendLine($"| {dwg} | {rvt} | ERROR | - | - | - | - | {p["error"]} |");
                    continue;
                }
                var s = p["diff"]?["summary"] as JObject;
                string grids = $"{s?["grids_matched"]}/{s?["grids_moved"]}/{s?["grids_cad_only"]}/{s?["grids_revit_only"]}";
                string walls = $"{s?["walls_matched"]}/{s?["walls_moved"]}/{s?["walls_cad_only"]}/{s?["walls_revit_only"]}";
                string blks = $"{s?["blocks_matched"]}/{s?["blocks_moved"]}/{s?["blocks_cad_only"]}/{s?["blocks_revit_only"]}";
                string txts = $"{s?["texts_matched"]}/{s?["texts_cad_only"]}/{s?["texts_revit_only"]}";
                sb.AppendLine($"| {dwg} | {rvt} | {s?["cad_link_status"]} | {grids} | {walls} | {blks} | {txts} | {s?["total_findings"]} |");
            }

            return sb.ToString();
        }
    }
}
