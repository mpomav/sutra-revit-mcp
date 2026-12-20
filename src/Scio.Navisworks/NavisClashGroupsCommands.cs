using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;
using Newtonsoft.Json.Linq;

namespace Scio.Navisworks
{
    /// <summary>
    /// T87 (batch update_results_batch) and T95 (ClashResultGroup support + paginated results with offset,
    /// groups summary, group_by_rule, edit_group, and ungroup) with WeakRef-safe fresh re-lookups.
    /// </summary>
    internal static class NavisClashGroupsCommands
    {
        private static DocumentClash FreshClash()
        {
            Document doc = NavisCommands.RequireDoc();
            DocumentClash clashDoc = doc.GetClash();
            if (clashDoc == null)
                throw new InvalidOperationException("Clash Detective is unavailable (requires Navisworks Manage).");
            return clashDoc;
        }

        private static ClashTest FindTestFresh(string testName)
        {
            var clashDoc = FreshClash();
            var tests = NavisClashCommands.EnumerateClashTests(clashDoc);
            return tests.FirstOrDefault(t => string.Equals(t.DisplayName, testName, StringComparison.OrdinalIgnoreCase))
                ?? tests.FirstOrDefault(t => (t.DisplayName ?? string.Empty).IndexOf(testName, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string ReadAssignee(SavedItem item)
        {
            try
            {
                var prop = item.GetType().GetProperty("AssignedTo", BindingFlags.Public | BindingFlags.Instance);
                return prop?.GetValue(item)?.ToString() ?? string.Empty;
            }
            catch { return string.Empty; }
        }

        private static void SetAssigneeCompat(DocumentClashTests td, SavedItem item, string assignee)
        {
            if (item is not IClashResult icr) return;
            var mAny = td.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "TestsEditResultAssignedTo" && m.GetParameters().Length == 2);
            if (mAny != null)
            {
                var pType = mAny.GetParameters()[1].ParameterType;
                object val = pType == typeof(string) ? (object)assignee : Activator.CreateInstance(pType, assignee);
                mAny.Invoke(td, new object[] { icr, val });
            }
        }

        private static void EditStatusCompat(DocumentClashTests td, SavedItem item, ClashResultStatus status)
        {
            if (item is not IClashResult icr) return;
            var m2 = td.GetType().GetMethod("TestsEditResultStatus", new[] { typeof(IClashResult), typeof(ClashResultStatus) });
            if (m2 != null) { m2.Invoke(td, new object[] { icr, status }); return; }
            var m3 = td.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "TestsEditResultStatus" && m.GetParameters().Length == 3);
            if (m3 != null)
            {
                var userType = m3.GetParameters()[2].ParameterType;
                object userVal = userType == typeof(string) ? (object)"Sutra" : Activator.CreateInstance(userType, "Sutra");
                m3.Invoke(td, new object[] { icr, status, userVal });
            }
        }

        private static void EditDescriptionCompat(DocumentClashTests td, SavedItem item, string description)
        {
            if (item is not IClashResult icr) return;
            td.TestsEditResultDescription(icr, description);
        }

        private static string GetModelName(ModelItem item)
        {
            try
            {
                var root = item?.AncestorsAndSelf.LastOrDefault(x => x.Model != null);
                return root?.DisplayName ?? string.Empty;
            }
            catch { return string.Empty; }
        }

        private static string GetRevitTypeName(ModelItem item)
        {
            if (item == null) return string.Empty;
            try
            {
                var pType = item.PropertyCategories.FindPropertyByDisplayName("Element", "Type")
                    ?? item.PropertyCategories.FindPropertyByDisplayName("Item", "Type")
                    ?? item.PropertyCategories.FindPropertyByDisplayName("Revit Type", "Name");
                string t = pType?.Value?.ToDisplayString();
                if (!string.IsNullOrWhiteSpace(t)) return t;
            }
            catch { }
            return item.DisplayName ?? string.Empty;
        }

        private static string GetLevelName(ModelItem item)
        {
            if (item == null) return string.Empty;
            try
            {
                var p = item.PropertyCategories.FindPropertyByDisplayName("Element", "Level")
                    ?? item.PropertyCategories.FindPropertyByDisplayName("Item", "Layer");
                return p?.Value?.ToDisplayString() ?? string.Empty;
            }
            catch { return string.Empty; }
        }

        // --- T95: operation = "groups" ---
        public static JObject Groups(JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            var testNamesSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (args["test_names"] is JArray tnArr)
                foreach (var tn in tnArr) { string s = (tn?.ToString() ?? string.Empty).Trim(); if (!string.IsNullOrEmpty(s)) testNamesSet.Add(s); }

            bool allTests = args.Value<bool?>("all_tests") == true || (string.IsNullOrEmpty(testName) && testNamesSet.Count == 0);
            var clashDoc = FreshClash();
            var tests = NavisClashCommands.EnumerateClashTests(clashDoc);
            if (testNamesSet.Count > 0)
            {
                tests = tests.Where(t => testNamesSet.Contains(t.DisplayName ?? string.Empty)).ToList();
            }
            else if (!allTests)
            {
                var one = tests.FirstOrDefault(t => string.Equals(t.DisplayName, testName, StringComparison.OrdinalIgnoreCase))
                    ?? tests.FirstOrDefault(t => (t.DisplayName ?? string.Empty).IndexOf(testName, StringComparison.OrdinalIgnoreCase) >= 0);
                tests = one != null ? new List<ClashTest> { one } : new List<ClashTest>();
            }

            var outTests = new JArray();
            foreach (var t in tests)
            {
                var grpArr = new JArray();
                int ungrouped = 0;

                foreach (SavedItem child in t.Children)
                {
                    if (child is ClashResultGroup grp)
                    {
                        var statusCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        var pairCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        int count = 0;

                        foreach (ClashResult cr in grp.Children.OfType<ClashResult>())
                        {
                            NavisCancellation.ThrowIfCancelled();
                            count++;
                            string st = cr.Status.ToString();
                            statusCounts[st] = statusCounts.TryGetValue(st, out int sc) ? sc + 1 : 1;
                            string pair = $"{GetRevitTypeName(cr.CompositeItem1)} x {GetRevitTypeName(cr.CompositeItem2)}";
                            pairCounts[pair] = pairCounts.TryGetValue(pair, out int pc) ? pc + 1 : 1;
                        }

                        var topPairs = new JArray(pairCounts.OrderByDescending(kv => kv.Value).Take(5)
                            .Select(kv => new JObject { ["pair"] = kv.Key, ["count"] = kv.Value }));

                        grpArr.Add(new JObject
                        {
                            ["group_name"] = grp.DisplayName ?? string.Empty,
                            ["guid"] = grp.Guid.ToString(),
                            ["status"] = grp.Status.ToString(),
                            ["assigned_to"] = ReadAssignee(grp),
                            ["count"] = count,
                            ["internal_statuses"] = JObject.FromObject(statusCounts),
                            ["top_pairs"] = topPairs
                        });
                    }
                    else if (child is ClashResult)
                    {
                        ungrouped++;
                    }
                }

                outTests.Add(new JObject
                {
                    ["test_name"] = t.DisplayName ?? string.Empty,
                    ["group_count"] = grpArr.Count,
                    ["ungrouped_results"] = ungrouped,
                    ["groups"] = grpArr
                });
            }

            return new JObject
            {
                ["operation"] = "groups",
                ["test_count"] = outTests.Count,
                ["tests"] = outTests
            };
        }

        // --- T95: Paginated results with offset + group_name + group_status + model1/2 + item1/2_type ---
        public static JObject ResultsPaged(JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            string statusFilter = (args.Value<string>("status") ?? "all").Trim().ToLowerInvariant();
            string groupFilter = (args.Value<string>("group_name") ?? string.Empty).Trim();
            int offset = Math.Max(0, args.Value<int?>("offset") ?? 0);
            int limit = Math.Max(1, Math.Min(5000, args.Value<int?>("limit") ?? 500));

            var clashDoc = FreshClash();
            var tests = NavisClashCommands.EnumerateClashTests(clashDoc);
            if (!string.IsNullOrEmpty(testName))
            {
                var one = tests.FirstOrDefault(t => string.Equals(t.DisplayName, testName, StringComparison.OrdinalIgnoreCase))
                    ?? tests.FirstOrDefault(t => (t.DisplayName ?? string.Empty).IndexOf(testName, StringComparison.OrdinalIgnoreCase) >= 0);
                tests = one != null ? new List<ClashTest> { one } : new List<ClashTest>();
            }

            var flat = new List<(string TestName, string GroupName, string GroupStatus, ClashResult Cr)>();
            foreach (var t in tests)
            {
                string tn = t.DisplayName ?? string.Empty;
                foreach (SavedItem child in t.Children)
                {
                    if (child is ClashResultGroup grp)
                    {
                        string gn = grp.DisplayName ?? string.Empty;
                        string gs = grp.Status.ToString();
                        foreach (ClashResult cr in grp.Children.OfType<ClashResult>())
                            flat.Add((tn, gn, gs, cr));
                    }
                    else if (child is ClashResult cr)
                    {
                        flat.Add((tn, string.Empty, string.Empty, cr));
                    }
                }
            }

            var filtered = flat.Where(x =>
                (statusFilter == "all" || string.Equals(x.Cr.Status.ToString(), statusFilter, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrEmpty(groupFilter) || string.Equals(x.GroupName, groupFilter, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            Document activeDoc = NavisCommands.RequireDoc();
            double toMeters = UnitConversion.ScaleFactor(activeDoc.Units, Units.Meters);
            string docUnits = activeDoc.Units.ToString();
            var page = new JArray();
            foreach (var item in filtered.Skip(offset).Take(limit))
            {
                var cr = item.Cr;
                page.Add(new JObject
                {
                    ["test_name"] = item.TestName,
                    ["guid"] = cr.Guid.ToString(),
                    ["clash_name"] = cr.DisplayName ?? string.Empty,
                    ["status"] = cr.Status.ToString(),
                    ["group_name"] = item.GroupName,
                    ["group_status"] = item.GroupStatus,
                    ["distance"] = Math.Round(cr.Distance * toMeters, 4),
                    ["assigned_to"] = ReadAssignee(cr),
                    ["model1"] = GetModelName(cr.CompositeItem1),
                    ["model2"] = GetModelName(cr.CompositeItem2),
                    ["item1"] = GetRevitTypeName(cr.CompositeItem1),
                    ["item2"] = GetRevitTypeName(cr.CompositeItem2),
                    ["x_m"] = Math.Round(cr.Center.X * toMeters, 3),
                    ["y_m"] = Math.Round(cr.Center.Y * toMeters, 3),
                    ["z_m"] = Math.Round(cr.Center.Z * toMeters, 3),
                    ["doc_units"] = docUnits,
                    ["description"] = cr.Description ?? string.Empty
                });
            }

            int nextOffset = offset + page.Count;
            return new JObject
            {
                ["operation"] = "results",
                ["total_matched"] = filtered.Count,
                ["offset"] = offset,
                ["limit"] = limit,
                ["returned"] = page.Count,
                ["next_offset"] = nextOffset < filtered.Count ? nextOffset : -1,
                ["results"] = page
            };
        }

        // --- T87: operation = "update_results_batch" ---
        public static JObject UpdateResultsBatch(JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            var testNamesSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (args["test_names"] is JArray tnArr)
                foreach (var tn in tnArr) { string s = (tn?.ToString() ?? string.Empty).Trim(); if (!string.IsNullOrEmpty(s)) testNamesSet.Add(s); }

            string statusFilter = (args.Value<string>("status_filter") ?? "all").Trim().ToLowerInvariant();
            string groupFilter = (args.Value<string>("group_name") ?? string.Empty).Trim();
            string assigneePattern = (args.Value<string>("assignee_pattern") ?? string.Empty).Trim();
            string assigneeContains = (args.Value<string>("assignee_contains") ?? string.Empty).Trim();
            string pairContains = (args.Value<string>("pair_contains") ?? string.Empty).Trim();
            string newAssignee = args.Value<string>("new_assignee") ?? args.Value<string>("assigned_to");
            string newStatusStr = (args.Value<string>("new_status") ?? string.Empty).Trim();
            bool dryRun = args.Value<bool?>("dry_run") ?? true;

            Regex rx = !string.IsNullOrEmpty(assigneePattern)
                ? new Regex(assigneePattern, RegexOptions.IgnoreCase | RegexOptions.Compiled)
                : null;

            ClashResultStatus parsedStatus = ClashResultStatus.Active;
            bool hasNewStatus = !string.IsNullOrEmpty(newStatusStr) &&
                Enum.TryParse<ClashResultStatus>(newStatusStr, true, out parsedStatus);
            ClashResultStatus targetStatus = hasNewStatus ? parsedStatus : ClashResultStatus.Active;

            var clashDoc = FreshClash();
            var tests = NavisClashCommands.EnumerateClashTests(clashDoc);
            if (testNamesSet.Count > 0)
            {
                tests = tests.Where(t => testNamesSet.Contains(t.DisplayName ?? string.Empty)).ToList();
            }
            else if (!string.IsNullOrEmpty(testName))
            {
                var one = tests.FirstOrDefault(t => string.Equals(t.DisplayName, testName, StringComparison.OrdinalIgnoreCase))
                    ?? tests.FirstOrDefault(t => (t.DisplayName ?? string.Empty).IndexOf(testName, StringComparison.OrdinalIgnoreCase) >= 0);
                tests = one != null ? new List<ClashTest> { one } : new List<ClashTest>();
            }

            // Collect Guids first so edits never invalidate enumerators (WeakRef-safe)
            var matchedGuids = new List<Guid>();
            foreach (var t in tests)
            {
                foreach (SavedItem child in t.Children)
                {
                    if (!string.IsNullOrEmpty(groupFilter))
                    {
                        if (child is not ClashResultGroup grpMatch || !string.Equals(grpMatch.DisplayName, groupFilter, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    var items = child is ClashResultGroup g
                        ? g.Children.OfType<ClashResult>().Cast<SavedItem>()
                        : (child is ClashResult ? new[] { child } : Enumerable.Empty<SavedItem>());
                    foreach (SavedItem si in items)
                    {
                        NavisCancellation.ThrowIfCancelled();
                        if (si is not ClashResult cr) continue;
                        if (statusFilter != "all" && !string.Equals(cr.Status.ToString(), statusFilter, StringComparison.OrdinalIgnoreCase))
                            continue;
                        string curAss = ReadAssignee(cr);
                        if (rx != null && !rx.IsMatch(curAss)) continue;
                        if (!string.IsNullOrEmpty(assigneeContains) && curAss.IndexOf(assigneeContains, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (!string.IsNullOrEmpty(pairContains))
                        {
                            string pairStr = $"{GetRevitTypeName(cr.CompositeItem1)} x {GetRevitTypeName(cr.CompositeItem2)}";
                            if (pairStr.IndexOf(pairContains, StringComparison.OrdinalIgnoreCase) < 0)
                                continue;
                        }
                        matchedGuids.Add(cr.Guid);
                    }
                }
            }

            int updated = 0;
            if (!dryRun && matchedGuids.Count > 0)
            {
                var td = FreshClash().TestsData;
                foreach (Guid g in matchedGuids)
                {
                    SavedItem fresh = td.ResolveGuid(g);
                    if (fresh == null) continue;
                    if (newAssignee != null) SetAssigneeCompat(td, fresh, newAssignee);
                    if (hasNewStatus) EditStatusCompat(td, fresh, targetStatus);
                    updated++;
                }
            }

            return new JObject
            {
                ["operation"] = "update_results_batch",
                ["dry_run"] = dryRun,
                ["matched_count"] = matchedGuids.Count,
                ["updated_count"] = dryRun ? 0 : updated,
                ["new_assignee"] = newAssignee ?? string.Empty,
                ["new_status"] = hasNewStatus ? targetStatus.ToString() : string.Empty
            };
        }

        // --- T95: operation = "group_by_rule" ---
        public static JObject GroupByRule(JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(testName))
                throw new ArgumentException("test_name is required for group_by_rule.");

            string rule = (args.Value<string>("rule") ?? "pair").Trim().ToLowerInvariant();
            string onlyStatus = (args.Value<string>("only_status") ?? string.Empty).Trim();
            int minCount = Math.Max(2, args.Value<int?>("min_count") ?? 5);
            string prefix = (args.Value<string>("prefix") ?? string.Empty).Trim();
            bool dryRun = args.Value<bool?>("dry_run") ?? true;

            var allowedStatuses = new HashSet<string>(
                onlyStatus.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()),
                StringComparer.OrdinalIgnoreCase);

            var test = FindTestFresh(testName) ?? throw new InvalidOperationException($"Clash test not found: '{testName}'.");
            string exactTestName = test.DisplayName;

            var buckets = new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
            int ungroupedScanned = 0;

            foreach (ClashResult cr in test.Children.OfType<ClashResult>())
            {
                NavisCancellation.ThrowIfCancelled();
                ungroupedScanned++;
                if (allowedStatuses.Count > 0 && !allowedStatuses.Contains(cr.Status.ToString()))
                    continue;

                string key = rule switch
                {
                    "item1_type" => GetRevitTypeName(cr.CompositeItem1),
                    "item2_type" => GetRevitTypeName(cr.CompositeItem2),
                    "model_pair" => $"{GetModelName(cr.CompositeItem1)} x {GetModelName(cr.CompositeItem2)}",
                    "level" => string.IsNullOrEmpty(GetLevelName(cr.CompositeItem1)) ? "(sin nivel)" : GetLevelName(cr.CompositeItem1),
                    _ => $"{GetRevitTypeName(cr.CompositeItem1)} x {GetRevitTypeName(cr.CompositeItem2)}"
                };
                if (string.IsNullOrWhiteSpace(key)) key = "Sin clasificar";
                if (!buckets.TryGetValue(key, out var list))
                    buckets[key] = list = new List<Guid>();
                list.Add(cr.Guid);
            }

            var planned = buckets.Where(kv => kv.Value.Count >= minCount).OrderByDescending(kv => kv.Value.Count).ToList();
            var groupsOut = new JArray();
            int totalGrouped = 0;

            foreach (var kv in planned)
            {
                string grpName = string.IsNullOrEmpty(prefix) ? kv.Key : (prefix + kv.Key);
                groupsOut.Add(new JObject { ["group_name"] = grpName, ["count"] = kv.Value.Count });
                totalGrouped += kv.Value.Count;

                if (!dryRun)
                {
                    var td = FreshClash().TestsData;
                    var freshTest = FindTestFresh(exactTestName);
                    if (freshTest == null) continue;
                    var grp = new ClashResultGroup { DisplayName = grpName };
                    td.TestsAddCopy(freshTest, grp);

                    freshTest = FindTestFresh(exactTestName);
                    var liveGrp = freshTest?.Children.OfType<ClashResultGroup>()
                        .LastOrDefault(g => string.Equals(g.DisplayName, grpName, StringComparison.OrdinalIgnoreCase));
                    if (liveGrp == null) continue;

                    foreach (Guid rGuid in kv.Value)
                    {
                        var liveRes = td.ResolveGuid(rGuid);
                        if (liveRes != null && liveRes.Parent != null)
                        {
                            try { td.TestsMove(liveRes.Parent, liveRes.Parent.Children.IndexOf(liveRes), liveGrp, liveGrp.Children.Count); }
                            catch { }
                        }
                    }
                }
            }

            return new JObject
            {
                ["operation"] = "group_by_rule",
                ["test_name"] = exactTestName,
                ["rule"] = rule,
                ["dry_run"] = dryRun,
                ["ungrouped_scanned"] = ungroupedScanned,
                ["groups_created_or_planned"] = groupsOut.Count,
                ["results_grouped"] = totalGrouped,
                ["groups"] = groupsOut
            };
        }

        // --- T95: operation = "edit_group" ---
        public static JObject EditGroup(JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            string groupName = (args.Value<string>("group_name") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(testName) || string.IsNullOrEmpty(groupName))
                throw new ArgumentException("test_name and group_name are required for edit_group.");

            string newStatusStr = (args.Value<string>("new_status") ?? string.Empty).Trim();
            string assignedTo = args.Value<string>("new_assignee") ?? args.Value<string>("assigned_to");
            string description = args.Value<string>("description");
            bool applyChildren = args.Value<bool?>("apply_to_children") ?? true;
            bool dryRun = args.Value<bool?>("dry_run") ?? false;

            var test = FindTestFresh(testName) ?? throw new InvalidOperationException($"Clash test not found: '{testName}'.");
            var grp = test.Children.OfType<ClashResultGroup>()
                .FirstOrDefault(g => string.Equals(g.DisplayName, groupName, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"ClashResultGroup '{groupName}' not found in '{testName}'.");

            Guid grpGuid = grp.Guid;
            var childGuids = applyChildren ? grp.Children.OfType<ClashResult>().Select(c => c.Guid).ToList() : new List<Guid>();
            ClashResultStatus st = ClashResultStatus.Active;
            bool hasStatus = !string.IsNullOrEmpty(newStatusStr) && Enum.TryParse<ClashResultStatus>(newStatusStr, true, out st);

            int edited = 0;
            if (!dryRun)
            {
                var td = FreshClash().TestsData;
                var targets = new List<Guid> { grpGuid };
                targets.AddRange(childGuids);

                foreach (Guid g in targets)
                {
                    var item = td.ResolveGuid(g);
                    if (item == null) continue;
                    if (hasStatus) EditStatusCompat(td, item, st);
                    if (assignedTo != null) SetAssigneeCompat(td, item, assignedTo);
                    if (description != null) EditDescriptionCompat(td, item, description);
                    edited++;
                }
            }

            return new JObject
            {
                ["operation"] = "edit_group",
                ["dry_run"] = dryRun,
                ["test_name"] = testName,
                ["group_name"] = groupName,
                ["edited_items"] = dryRun ? 0 : edited,
                ["children_matched"] = childGuids.Count
            };
        }

        // --- T95: operation = "ungroup" ---
        public static JObject Ungroup(JObject args)
        {
            string testName = (args.Value<string>("test_name") ?? string.Empty).Trim();
            string groupName = (args.Value<string>("group_name") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(testName) || string.IsNullOrEmpty(groupName))
                throw new ArgumentException("test_name and group_name are required for ungroup.");

            var test = FindTestFresh(testName) ?? throw new InvalidOperationException($"Clash test not found: '{testName}'.");
            var grp = test.Children.OfType<ClashResultGroup>()
                .FirstOrDefault(g => string.Equals(g.DisplayName, groupName, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"ClashResultGroup '{groupName}' not found in '{testName}'.");

            bool dryRun = args.Value<bool?>("dry_run") ?? false;
            Guid grpGuid = grp.Guid;
            int childCount = grp.Children.Count;
            int movedOut = 0;

            if (!dryRun)
            {
                var td = FreshClash().TestsData;
                var liveGrp = td.ResolveGuid(grpGuid) as ClashResultGroup;
                if (liveGrp != null && liveGrp.Parent != null)
                {
                    var parent = liveGrp.Parent;
                    while (liveGrp.Children.Count > 0)
                    {
                        td.TestsMove(liveGrp, 0, parent, parent.Children.Count);
                        movedOut++;
                    }
                    td.TestsRemove(parent, liveGrp);
                }
            }

            return new JObject
            {
                ["operation"] = "ungroup",
                ["dry_run"] = dryRun,
                ["test_name"] = testName,
                ["group_name"] = groupName,
                ["results_ungrouped"] = dryRun ? 0 : movedOut,
                ["children_in_group"] = childCount
            };
        }
    }
}
