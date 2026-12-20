using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;
using Newtonsoft.Json.Linq;

namespace Scio.Navisworks
{
    /// <summary>
    /// Clean-room Navisworks Manage Clash Detective command handlers:
    /// inspect summary/results, export CSV, capture clash images, create/delete/run/clear
    /// clash tests (including 4D TimeLiner clash tests), triage results (status, assignee,
    /// approval, priority, description, comments), and focus clashes in the viewport.
    /// </summary>
    internal static class NavisClashCommands
    {
        private static DocumentClash RequireClash(Document doc)
        {
            DocumentClash clashDoc = doc.GetClash();
            if (clashDoc == null)
                throw new InvalidOperationException("Clash Detective is unavailable in this Navisworks session (requires Navisworks Manage).");
            return clashDoc;
        }

        public static JObject Clashes(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            DocumentClash clashDoc = RequireClash(doc);
            // T94: accept both 'operation' and 'action'
            string op = (args.Value<string>("operation") ?? args.Value<string>("action") ?? "summary").Trim().ToLowerInvariant();

            switch (op)
            {
                case "summary":
                    return Summary(clashDoc, args);
                case "results":
                    // T95: paginated results with offset, group_name, group_status, model1/2, item1/2_type
                    return NavisClashGroupsCommands.ResultsPaged(args);
                case "groups":
                    return NavisClashGroupsCommands.Groups(args);
                case "group_by_rule":
                    return NavisClashGroupsCommands.GroupByRule(args);
                case "edit_group":
                    return NavisClashGroupsCommands.EditGroup(args);
                case "ungroup":
                    return NavisClashGroupsCommands.Ungroup(args);
                case "update_results_batch":
                    return NavisClashGroupsCommands.UpdateResultsBatch(args);
                case "export_csv":
                    return ExportCsv(doc, clashDoc, args);
                case "create_test":
                    return CreateTest(doc, clashDoc, args);
                case "delete_test":
                    return DeleteTest(clashDoc, args);
                case "run_test":
                    return RunTest(clashDoc, args);
                case "clear_results":
                    return ClearResults(clashDoc, args);
                case "update_result":
                    return UpdateResult(clashDoc, args);
                case "focus_result":
                    return FocusResult(doc, clashDoc, args);
                case "capture_image":
                    return CaptureImage(doc, clashDoc, args);
                default:
                    throw new ArgumentException("Unsupported navis_clashes operation: " + op);
            }
        }

        public static List<ClashTest> EnumerateClashTests(DocumentClash clashDoc)
        {
            var result = new List<ClashTest>();
            if (clashDoc?.TestsData == null) return result;
            object testsData = clashDoc.TestsData;
            var testsProp = testsData.GetType().GetProperty("Tests")
                ?? testsData.GetType().GetProperty("TestsRoot");
            object raw = testsProp?.GetValue(testsData);
            if (raw == null && clashDoc.TestsData.Value != null)
            {
                var valRootProp = clashDoc.TestsData.Value.GetType().GetProperty("TestsRoot");
                raw = valRootProp?.GetValue(clashDoc.TestsData.Value);
            }
            if (raw is System.Collections.IEnumerable seq)
            {
                foreach (object item in seq)
                {
                    if (item is ClashTest ct) result.Add(ct);
                    else if (item is GroupItem grp) CollectTestsRecursive(grp, result);
                }
            }
            else if (raw is GroupItem grp)
            {
                CollectTestsRecursive(grp, result);
            }
            return result;
        }

        private static void CollectTestsRecursive(GroupItem group, List<ClashTest> acc)
        {
            if (group?.Children == null) return;
            foreach (SavedItem child in group.Children)
            {
                if (child is ClashTest ct) acc.Add(ct);
                else if (child is GroupItem sub) CollectTestsRecursive(sub, acc);
            }
        }

        // ------------------------------------------------------------------
        // Read Operations
        // ------------------------------------------------------------------

        private static JObject Summary(DocumentClash clashDoc, JObject args)
        {
            var clashTests = EnumerateClashTests(clashDoc);
            string testFilter = (args.Value<string>("test_name") ?? string.Empty).Trim();

            var tests = new JArray();
            foreach (ClashTest test in clashTests)
            {
                if (!NavisCommands.Matches(test.DisplayName, testFilter)) continue;
                tests.Add(SerializeTestSummary(test));
            }
            return new JObject
            {
                ["operation"] = "summary",
                ["test_count"] = tests.Count,
                ["tests"] = tests
            };
        }

        private static JObject Results(DocumentClash clashDoc, JObject args)
        {
            var clashTests = EnumerateClashTests(clashDoc);
            string testFilter = (args.Value<string>("test_name") ?? string.Empty).Trim();
            string clashFilter = (args.Value<string>("clash_name") ?? string.Empty).Trim();
            string statusFilter = (args.Value<string>("status_filter") ?? "all").Trim().ToLowerInvariant();
            int limit = Math.Max(1, Math.Min(5000, args.Value<int?>("limit") ?? 200));

            var rows = new JArray();
            foreach (ClashTest test in clashTests)
            {
                NavisCancellation.ThrowIfCancelled();
                if (rows.Count >= limit) break;
                if (!NavisCommands.Matches(test.DisplayName, testFilter)) continue;

                foreach (SavedItem child in test.Children)
                {
                    NavisCancellation.ThrowIfCancelled();
                    CollectClashResults(test.DisplayName ?? string.Empty, child, clashFilter, statusFilter, limit, rows);
                    if (rows.Count >= limit) break;
                }
            }

            return new JObject
            {
                ["operation"] = "results",
                ["count"] = rows.Count,
                ["clashes"] = rows
            };
        }

        private static JObject ExportCsv(Document doc, DocumentClash clashDoc, JObject args)
        {
            JObject res = Results(clashDoc, args);
            JArray rows = (JArray)res["clashes"];

            string salidas = EnsureSalidasDir();
            string safeDoc = NavisCommands.Sanitize(Path.GetFileNameWithoutExtension(doc.Title));
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string csvPath = Path.Combine(salidas, "navis_clashes_" + safeDoc + "_" + stamp + ".csv");

            var lines = new List<string>
            {
                "test_name,clash_name,status,distance,grid_location,item1,item2,assigned_to,priority,description"
            };
            foreach (JObject r in rows.OfType<JObject>())
            {
                lines.Add(string.Join(",",
                    NavisCommands.Csv(r.Value<string>("test_name")),
                    NavisCommands.Csv(r.Value<string>("clash_name")),
                    NavisCommands.Csv(r.Value<string>("status")),
                    r.Value<double>("distance").ToString("0.####", CultureInfo.InvariantCulture),
                    NavisCommands.Csv(r.Value<string>("grid_location")),
                    NavisCommands.Csv(r.Value<string>("item1")),
                    NavisCommands.Csv(r.Value<string>("item2")),
                    NavisCommands.Csv(r.Value<string>("assigned_to")),
                    (r.Value<int?>("priority") ?? 0).ToString(CultureInfo.InvariantCulture),
                    NavisCommands.Csv(r.Value<string>("description"))));
            }
            File.WriteAllLines(csvPath, lines, new UTF8Encoding(false));

            return new JObject
            {
                ["operation"] = "export_csv",
                ["rows_exported"] = rows.Count,
                ["csv_path"] = csvPath
            };
        }

        // ------------------------------------------------------------------
        // Test Management & Execution Operations
        // ------------------------------------------------------------------

        private static JObject CreateTest(Document doc, DocumentClash clashDoc, JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(testName))
                throw new ArgumentException("test_name is required when operation='create_test'.");

            var existing = FindTest(clashDoc, testName, exactOnly: true);
            if (existing != null)
                throw new InvalidOperationException("A clash test with that name already exists: " + testName);

            string typeStr = (args.Value<string>("test_type") ?? "Hard").Trim();
            if (!Enum.TryParse(typeStr, true, out ClashTestType testType))
                throw new ArgumentException("Invalid test_type: " + typeStr);

            double tolerance = args.Value<double?>("tolerance") ?? 0.001;
            bool mergeComposites = args.Value<bool?>("merge_composites") ?? true;
            bool selfIntersectA = args.Value<bool?>("self_intersect_a") ?? false;
            bool selfIntersectB = args.Value<bool?>("self_intersect_b") ?? false;

            var test = new ClashTest
            {
                DisplayName = testName,
                TestType = testType,
                Tolerance = Math.Max(0.0, tolerance),
                MergeComposites = mergeComposites
            };

            string selA = (args.Value<string>("selection_a") ?? string.Empty).Trim();
            string selB = (args.Value<string>("selection_b") ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(selA))
                PopulateClashSelection(doc, test.SelectionA, selA, selfIntersectA);
            if (!string.IsNullOrEmpty(selB))
                PopulateClashSelection(doc, test.SelectionB, selB, selfIntersectB);

            // Optional 4D TimeLiner / Animator clash test configuration
            string simStr = (args.Value<string>("simulation_type") ?? "none").Trim();
            if (Enum.TryParse(simStr, true, out SimulationType simType) && simType != SimulationType.None)
            {
                test.SimulationType = simType;
                double simStep = args.Value<double?>("simulation_step") ?? 86400.0;
                if (simStep > 0) test.SimulationStep = simStep;
            }

#if !(NAVIS2024 || NAVIS2025)
            string defaultAssignee = (args.Value<string>("assigned_to") ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(defaultAssignee))
                test.DefaultAssignee = new Assignee(defaultAssignee);

            if (args["priority"] != null && args["priority"].Type != JTokenType.Null)
                test.Priority = args.Value<int>("priority");
#endif

            AddClashTest(clashDoc.TestsData, test);

            ClashTest created = FindTest(clashDoc, testName, exactOnly: true);
            bool runImmediately = args.Value<bool?>("run_immediately") == true;
            if (runImmediately && created != null)
            {
                clashDoc.TestsData.TestsRunTest(created);
                created = FindTest(clashDoc, testName, exactOnly: true);
            }

            return new JObject
            {
                ["operation"] = "create_test",
                ["created"] = true,
                ["ran"] = runImmediately,
                ["test"] = created != null ? SerializeTestSummary(created) : new JObject { ["name"] = testName }
            };
        }

        private static JObject DeleteTest(DocumentClash clashDoc, JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(testName))
                throw new ArgumentException("test_name is required when operation='delete_test'.");

            ClashTest target = FindTest(clashDoc, testName, exactOnly: false);
            if (target == null)
                throw new InvalidOperationException("Clash test not found: " + testName);

            string deletedName = target.DisplayName ?? testName;
            RemoveClashTest(clashDoc.TestsData, target);

            return new JObject
            {
                ["operation"] = "delete_test",
                ["deleted"] = true,
                ["test_name"] = deletedName
            };
        }

        private static JObject RunTest(DocumentClash clashDoc, JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            bool runAll = args.Value<bool?>("run_all") == true || string.IsNullOrEmpty(testName);

            if (runAll)
            {
                clashDoc.TestsData.TestsRunAllTests();
                var summaries = new JArray();
                foreach (ClashTest t in EnumerateClashTests(clashDoc))
                    summaries.Add(SerializeTestSummary(t));

                return new JObject
                {
                    ["operation"] = "run_test",
                    ["run_all"] = true,
                    ["tests_run"] = summaries.Count,
                    ["tests"] = summaries
                };
            }

            ClashTest target = FindTest(clashDoc, testName, exactOnly: false);
            if (target == null)
                throw new InvalidOperationException("Clash test not found: " + testName);

            // T85: Capture DisplayName BEFORE TestsRunTest (which disposes target's NativeHandle WeakRef)
            string targetDisplayName = target.DisplayName ?? testName;
            clashDoc.TestsData.TestsRunTest(target);

            // Re-acquire fresh DocumentClash after run_test so post-refresh WeakRefs never fail
            DocumentClash freshClash = RequireClash(NavisCommands.RequireDoc());
            ClashTest refreshed = FindTest(freshClash, targetDisplayName, exactOnly: true);

            return new JObject
            {
                ["operation"] = "run_test",
                ["run_all"] = false,
                ["test_name"] = targetDisplayName,
                ["test"] = refreshed != null ? SerializeTestSummary(refreshed) : new JObject { ["name"] = targetDisplayName, ["status"] = "Complete" }
            };
        }

        private static JObject ClearResults(DocumentClash clashDoc, JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            bool compactOnly = args.Value<bool?>("compact") == true;

            if (string.IsNullOrEmpty(testName))
            {
                if (compactOnly)
                {
                    clashDoc.TestsData.TestsCompactAllTests();
                    return new JObject { ["operation"] = "clear_results", ["compacted_all"] = true };
                }
                throw new ArgumentException("test_name is required when operation='clear_results' (unless compact=true).");
            }

            ClashTest target = FindTest(clashDoc, testName, exactOnly: false);
            if (target == null)
                throw new InvalidOperationException("Clash test not found: " + testName);

            if (compactOnly)
                clashDoc.TestsData.TestsCompactTest(target);
            else
                clashDoc.TestsData.TestsClearResults(target);

            return new JObject
            {
                ["operation"] = "clear_results",
                ["test_name"] = target.DisplayName ?? testName,
                ["compacted"] = compactOnly,
                ["cleared"] = !compactOnly
            };
        }

        // ------------------------------------------------------------------
        // Result Triage & Viewport Operations
        // ------------------------------------------------------------------

        private static JObject UpdateResult(DocumentClash clashDoc, JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            string clashName = (args.Value<string>("clash_name") ?? string.Empty).Trim();
            string statusFilter = (args.Value<string>("status_filter") ?? "all").Trim().ToLowerInvariant();
            int limit = Math.Max(1, Math.Min(1000, args.Value<int?>("limit") ?? 50));

            if (string.IsNullOrEmpty(testName) && string.IsNullOrEmpty(clashName))
                throw new ArgumentException("At least test_name or clash_name is required when operation='update_result'.");

            string newStatusStr = (args.Value<string>("new_status") ?? string.Empty).Trim();
            ClashResultStatus? newStatus = null;
            if (!string.IsNullOrEmpty(newStatusStr))
            {
                if (!Enum.TryParse(newStatusStr, true, out ClashResultStatus parsed))
                    throw new ArgumentException("Invalid new_status: " + newStatusStr);
                newStatus = parsed;
            }

            string assignedTo = args["assigned_to"] != null ? (args.Value<string>("assigned_to") ?? string.Empty).Trim() : null;
            string approvedBy = args["approved_by"] != null ? (args.Value<string>("approved_by") ?? string.Empty).Trim() : null;
            string description = args["description"] != null ? (args.Value<string>("description") ?? string.Empty) : null;
            int? priority = args["priority"] != null && args["priority"].Type != JTokenType.Null ? args.Value<int>("priority") : (int?)null;
            string commentBody = (args.Value<string>("comment") ?? string.Empty).Trim();
            string author = (args.Value<string>("author") ?? Environment.UserName ?? "Sutra").Trim();

            var matches = FindMatchingResults(clashDoc, testName, clashName, statusFilter, limit);
            if (matches.Count == 0)
                throw new InvalidOperationException("No matching clash results found.");

            var updatedArr = new JArray();
            foreach (var m in matches)
            {
                ClashResult cr = m.Result;
                if (newStatus.HasValue)
                    ApplyResultStatus(clashDoc.TestsData, cr, newStatus.Value, !string.IsNullOrEmpty(approvedBy) ? approvedBy : author);
                if (assignedTo != null)
                    ApplyResultAssignedTo(clashDoc.TestsData, cr, assignedTo);
                if (approvedBy != null)
                    ApplyResultApprovedBy(clashDoc.TestsData, cr, approvedBy);
                if (description != null)
                    clashDoc.TestsData.TestsEditResultDescription(cr, description);
                if (priority.HasValue)
                    ApplyResultPriority(clashDoc.TestsData, cr, priority.Value);
                if (!string.IsNullOrEmpty(commentBody))
                {
                    var comments = cr.Comments != null ? new CommentCollection(cr.Comments) : new CommentCollection();
                    comments.Add(CreateComment(commentBody, author));
                    clashDoc.TestsData.TestsEditResultComments(cr, comments);
                }

                updatedArr.Add(new JObject
                {
                    ["test_name"] = m.TestName,
                    ["clash_name"] = cr.DisplayName ?? string.Empty,
                    ["status"] = cr.Status.ToString(),
                    ["assigned_to"] = GetAssignedToName(cr)
                });
            }

            return new JObject
            {
                ["operation"] = "update_result",
                ["updated_count"] = updatedArr.Count,
                ["updated"] = updatedArr
            };
        }

        private static JObject FocusResult(Document doc, DocumentClash clashDoc, JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            string clashName = (args.Value<string>("clash_name") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(clashName))
                throw new ArgumentException("clash_name is required when operation='focus_result'.");

            var matches = FindMatchingResults(clashDoc, testName, clashName, "all", 1);
            if (matches.Count == 0)
                throw new InvalidOperationException("Clash result not found: " + clashName);

            ClashResult cr = matches[0].Result;
            Viewpoint vp = clashDoc.TestsData.TestsViewpointForResult(cr);
            bool cameraApplied = false;
            if (vp != null)
            {
                doc.CurrentViewpoint.CopyFrom(vp);
                cameraApplied = true;
            }

            bool selectItems = args.Value<bool?>("select_items") ?? true;
            int selectedCount = 0;
            if (selectItems)
            {
                var col = new ModelItemCollection();
                if (cr.CompositeItem1 != null) col.Add(cr.CompositeItem1);
                else if (cr.Item1 != null) col.Add(cr.Item1);
                if (cr.CompositeItem2 != null) col.Add(cr.CompositeItem2);
                else if (cr.Item2 != null) col.Add(cr.Item2);
                if (col.Count > 0)
                {
                    doc.CurrentSelection.CopyFrom(col);
                    selectedCount = col.Count;
                }
            }

            return new JObject
            {
                ["operation"] = "focus_result",
                ["test_name"] = matches[0].TestName,
                ["clash_name"] = cr.DisplayName ?? string.Empty,
                ["camera_applied"] = cameraApplied,
                ["selected_count"] = selectedCount,
                ["status"] = cr.Status.ToString(),
                ["distance"] = Math.Round(cr.Distance, 4)
            };
        }

        private static JObject CaptureImage(Document doc, DocumentClash clashDoc, JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            string clashName = (args.Value<string>("clash_name") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(clashName))
                throw new ArgumentException("clash_name is required when operation='capture_image'.");

            int width = Math.Max(160, Math.Min(3840, args.Value<int?>("image_width") ?? 800));
            int height = Math.Max(120, Math.Min(2160, args.Value<int?>("image_height") ?? 600));

            var matches = FindMatchingResults(clashDoc, testName, clashName, "all", 1);
            if (matches.Count == 0)
                throw new InvalidOperationException("Clash result not found: " + clashName);

            ClashResult cr = matches[0].Result;
            string salidas = EnsureSalidasDir();
            string safeClash = NavisCommands.Sanitize(cr.DisplayName);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string imgPath = Path.Combine(salidas, "navis_clash_" + safeClash + "_" + stamp + ".png");

            using (Bitmap bmp = clashDoc.TestsData.TestsImageForResult(cr, ImageGenerationStyle.Scene, width, height))
            {
                if (bmp == null)
                    throw new InvalidOperationException("Navisworks did not generate an image for clash: " + clashName);
                bmp.Save(imgPath, ImageFormat.Png);
            }

            return new JObject
            {
                ["operation"] = "capture_image",
                ["test_name"] = matches[0].TestName,
                ["clash_name"] = cr.DisplayName ?? string.Empty,
                ["image_path"] = imgPath,
                ["width"] = width,
                ["height"] = height
            };
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private static void PopulateClashSelection(Document doc, ClashSelection target, string selector, bool selfIntersect)
        {
            target.SelfIntersect = selfIntersect;

            if (string.Equals(selector, "all", StringComparison.OrdinalIgnoreCase))
            {
                target.Selection.SelectAll();
                return;
            }

            if (string.Equals(selector, "current_selection", StringComparison.OrdinalIgnoreCase))
            {
                ModelItemCollection cur = doc.CurrentSelection?.SelectedItems;
                if (cur == null || cur.Count == 0)
                    throw new InvalidOperationException("Current selection is empty for clash selection.");
                target.Selection.CopyFrom(cur);
                return;
            }

            // 1. Try Selection Sets / Search Sets first (preserves dynamic link).
            var sets = new List<(string Path, SelectionSet Set)>();
            NavisCommands.CollectSelectionSets(doc.SelectionSets?.RootItem, string.Empty, sets);
            var setMatch = sets.FirstOrDefault(x =>
                string.Equals(x.Set.DisplayName, selector, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.Path, selector, StringComparison.OrdinalIgnoreCase));
            if (setMatch.Set != null)
            {
                SelectionSource src = doc.SelectionSets.CreateSelectionSource(setMatch.Set);
                target.Selection.CopyFrom(new SelectionSourceCollection { src });
                return;
            }

            // 2. Try appended model root by filename or display name.
            if (doc.Models != null)
            {
                var modelRoots = new ModelItemCollection();
                foreach (Model m in doc.Models)
                {
                    if (m.RootItem == null) continue;
                    if (NavisCommands.Matches(m.RootItem.DisplayName, selector) ||
                        NavisCommands.Matches(m.FileName, selector) ||
                        NavisCommands.Matches(m.SourceFileName, selector))
                    {
                        modelRoots.Add(m.RootItem);
                    }
                }
                if (modelRoots.Count > 0)
                {
                    target.Selection.CopyFrom(modelRoots);
                    return;
                }
            }

            throw new InvalidOperationException("Could not resolve clash selection target (not a Selection/Search Set or appended model): " + selector);
        }

        private static ClashTest FindTest(DocumentClash clashDoc, string testName, bool exactOnly)
        {
            var tests = EnumerateClashTests(clashDoc);
            var exact = tests.FirstOrDefault(t => string.Equals(t.DisplayName, testName, StringComparison.OrdinalIgnoreCase));
            if (exact != null || exactOnly) return exact;
            return tests.FirstOrDefault(t => NavisCommands.Matches(t.DisplayName, testName));
        }

        private static List<(string TestName, ClashResult Result)> FindMatchingResults(
            DocumentClash clashDoc,
            string testName,
            string clashName,
            string statusFilter,
            int limit)
        {
            var matches = new List<(string TestName, ClashResult Result)>();
            foreach (ClashTest test in EnumerateClashTests(clashDoc))
            {
                NavisCancellation.ThrowIfCancelled();
                if (matches.Count >= limit) break;
                if (!string.IsNullOrEmpty(testName) && !NavisCommands.Matches(test.DisplayName, testName))
                    continue;
                foreach (SavedItem child in test.Children)
                {
                    NavisCancellation.ThrowIfCancelled();
                    FindResultsRecursive(test.DisplayName ?? string.Empty, child, clashName, statusFilter, limit, matches);
                    if (matches.Count >= limit) break;
                }
            }
            return matches;
        }

        private static void FindResultsRecursive(
            string testName,
            SavedItem item,
            string clashName,
            string statusFilter,
            int limit,
            List<(string TestName, ClashResult Result)> acc)
        {
            if (acc.Count >= limit) return;
            if (item is ClashResult cr)
            {
                string st = cr.Status.ToString();
                if (statusFilter != "all" && !string.Equals(st, statusFilter, StringComparison.OrdinalIgnoreCase))
                    return;
                if (!string.IsNullOrEmpty(clashName) &&
                    !string.Equals(cr.DisplayName, clashName, StringComparison.OrdinalIgnoreCase) &&
                    !NavisCommands.Matches(cr.DisplayName, clashName))
                    return;
                acc.Add((testName, cr));
            }
            else if (item is GroupItem grp)
            {
                foreach (SavedItem c in grp.Children)
                {
                    FindResultsRecursive(testName, c, clashName, statusFilter, limit, acc);
                    if (acc.Count >= limit) break;
                }
            }
        }

        private static JObject SerializeTestSummary(ClashTest test)
        {
            int total = 0, nNew = 0, nActive = 0, nReviewed = 0, nApproved = 0, nResolved = 0;
            foreach (SavedItem child in test.Children)
            {
                NavisCancellation.ThrowIfCancelled();
                CountClashResults(child, ref total, ref nNew, ref nActive, ref nReviewed, ref nApproved, ref nResolved);
            }

            var obj = new JObject
            {
                ["name"] = test.DisplayName ?? string.Empty,
                ["test_type"] = test.TestType.ToString(),
                ["tolerance"] = Math.Round(test.Tolerance, 5),
                ["status"] = test.Status.ToString(),
                ["simulation_type"] = test.SimulationType.ToString(),
                ["last_run"] = test.LastRun.HasValue ? test.LastRun.Value.ToString("o", CultureInfo.InvariantCulture) : null,
                ["total_clashes"] = total,
                ["new"] = nNew,
                ["active"] = nActive,
                ["reviewed"] = nReviewed,
                ["approved"] = nApproved,
                ["resolved"] = nResolved
            };
            if (test.SimulationType != SimulationType.None)
                obj["simulation_step_seconds"] = test.SimulationStep;
#if !(NAVIS2024 || NAVIS2025)
            obj["priority"] = test.Priority;
            if (test.DefaultAssignee != null && test.DefaultAssignee.Assigned)
                obj["default_assignee"] = test.DefaultAssignee.DisplayName ?? string.Empty;
#endif
            return obj;
        }

        private static void CountClashResults(
            SavedItem item,
            ref int total, ref int nNew, ref int nActive, ref int nReviewed, ref int nApproved, ref int nResolved)
        {
            if (item is ClashResult cr)
            {
                total++;
                switch (cr.Status)
                {
                    case ClashResultStatus.New: nNew++; break;
                    case ClashResultStatus.Active: nActive++; break;
                    case ClashResultStatus.Reviewed: nReviewed++; break;
                    case ClashResultStatus.Approved: nApproved++; break;
                    case ClashResultStatus.Resolved: nResolved++; break;
                }
            }
            else if (item is GroupItem grp)
            {
                foreach (SavedItem c in grp.Children)
                    CountClashResults(c, ref total, ref nNew, ref nActive, ref nReviewed, ref nApproved, ref nResolved);
            }
        }

        private static void CollectClashResults(
            string testName,
            SavedItem item,
            string clashFilter,
            string statusFilter,
            int limit,
            JArray target)
        {
            if (target.Count >= limit) return;
            if (item is ClashResult cr)
            {
                string st = cr.Status.ToString();
                if (statusFilter != "all" && !string.Equals(st, statusFilter, StringComparison.OrdinalIgnoreCase))
                    return;
                if (!string.IsNullOrEmpty(clashFilter) && !NavisCommands.Matches(cr.DisplayName, clashFilter))
                    return;

                Point3D c = cr.Center;
                string centerStr = c != null
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0.###},{1:0.###},{2:0.###}", c.X, c.Y, c.Z)
                    : string.Empty;

                var row = new JObject
                {
                    ["test_name"] = testName,
                    ["clash_name"] = cr.DisplayName ?? string.Empty,
                    ["status"] = st,
                    ["distance"] = Math.Round(cr.Distance, 4),
                    ["grid_location"] = centerStr,
                    ["item1"] = cr.CompositeItem1?.DisplayName ?? string.Empty,
                    ["item2"] = cr.CompositeItem2?.DisplayName ?? string.Empty,
                    ["assigned_to"] = GetAssignedToName(cr),
                    ["approved_by"] = GetApprovedByName(cr),
                    ["priority"] = GetResultPriority(cr),
                    ["description"] = cr.Description ?? string.Empty,
                    ["comments_count"] = cr.Comments?.Count ?? 0
                };

                if (cr.SimulationStartTime.HasValue || cr.SimulationEndTime.HasValue)
                {
                    row["simulation_start"] = cr.SimulationStartTime?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                    row["simulation_end"] = cr.SimulationEndTime?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                    row["simulation_name"] = cr.SimulationName ?? string.Empty;
                }

                target.Add(row);
            }
            else if (item is GroupItem grp)
            {
                foreach (SavedItem c in grp.Children)
                {
                    CollectClashResults(testName, c, clashFilter, statusFilter, limit, target);
                    if (target.Count >= limit) break;
                }
            }
        }

        private static void AddClashTest(DocumentClashTests testsData, ClashTest test)
        {
#if NAVIS2027
            testsData.TestsAddCopy(testsData.Value.TestsRoot, test);
#else
            testsData.TestsAddCopy(test);
#endif
        }

        private static void RemoveClashTest(DocumentClashTests testsData, ClashTest target)
        {
#if NAVIS2027
            testsData.TestsRemove(target.Parent ?? testsData.Value.TestsRoot, target);
#else
            testsData.TestsRemove(target);
#endif
        }

        private static Comment CreateComment(string body, string author)
        {
#if NAVIS2027
            return new Comment(body, CommentStatus.New, new Assignee(author));
#else
            return new Comment(body, CommentStatus.New, author);
#endif
        }

        private static void ApplyResultStatus(DocumentClashTests testsData, ClashResult cr, ClashResultStatus status, string who)
        {
#if NAVIS2024 || NAVIS2025
            testsData.TestsEditResultStatus(cr, status);
#else
            testsData.TestsEditResultStatus(cr, status, new Assignee(who));
#endif
        }

        private static void ApplyResultAssignedTo(DocumentClashTests testsData, ClashResult cr, string assignedTo)
        {
#if NAVIS2024 || NAVIS2025
            testsData.TestsEditResultAssignedTo(cr, assignedTo);
#else
            testsData.TestsEditResultAssignedTo(cr, string.IsNullOrEmpty(assignedTo) ? new Assignee() : new Assignee(assignedTo));
#endif
        }

        private static void ApplyResultApprovedBy(DocumentClashTests testsData, ClashResult cr, string approvedBy)
        {
#if NAVIS2024 || NAVIS2025
            testsData.TestsEditResultApprovedBy(cr, approvedBy);
#else
            testsData.TestsEditResultApprovedBy(cr, string.IsNullOrEmpty(approvedBy) ? new Assignee() : new Assignee(approvedBy));
#endif
        }

        private static void ApplyResultPriority(DocumentClashTests testsData, ClashResult cr, int priority)
        {
#if !(NAVIS2024 || NAVIS2025)
            testsData.TestsEditResultPriority(cr, priority);
#endif
        }

        private static string GetAssignedToName(ClashResult cr)
        {
#if NAVIS2024 || NAVIS2025
            return cr.AssignedTo ?? string.Empty;
#else
            return cr.AssignedTo?.DisplayName ?? string.Empty;
#endif
        }

        private static string GetApprovedByName(ClashResult cr)
        {
#if NAVIS2024 || NAVIS2025
            return cr.ApprovedBy ?? string.Empty;
#else
            return cr.ApprovedBy?.DisplayName ?? string.Empty;
#endif
        }

        private static int GetResultPriority(ClashResult cr)
        {
#if NAVIS2024 || NAVIS2025
            return 0;
#else
            return cr.Priority;
#endif
        }

        private static string EnsureSalidasDir()
        {
            string dataRoot = Environment.GetEnvironmentVariable("SCIO_DATA_ROOT");
            if (string.IsNullOrWhiteSpace(dataRoot))
                dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scio");
            string salidas = Path.Combine(dataRoot, "salidas");
            Directory.CreateDirectory(salidas);
            return salidas;
        }
    }
}
