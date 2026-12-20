using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Navisworks.Api;
using Newtonsoft.Json.Linq;

namespace Scio.Navisworks
{
    /// <summary>
    /// Clean-room Navisworks Selection Set and Search Set operations (NW-05 &amp; NW-06):
    /// list, inspect, select (with add_to_selection), create_folder, create_from_tree
    /// (prefers Search Set by default, or explicit Selection Set), create_from_selection,
    /// create_search_set, edit_conditions, merge, rename (set or folder), and delete
    /// (set or empty folder).
    /// </summary>
    internal static class NavisSelectionSetCommands
    {
        private const int DefaultTimeoutMs = 20000;
        private const int DefaultMaxItems = 50000;

        public static JObject Execute(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            string op = (args.Value<string>("operation") ?? "list").Trim().ToLowerInvariant();

            switch (op)
            {
                case "list":
                    return ListSets(doc, args);
                case "inspect":
                    return InspectSet(doc, args);
                case "select":
                    return SelectSet(doc, args);
                case "create_folder":
                    return CreateFolder(doc, args);
                case "create_from_tree":
                    return CreateFromTree(doc, args);
                case "create_from_selection":
                    return CreateFromSelection(doc, args);
                case "create_search_set":
                    return CreateSearchSet(doc, args);
                case "edit_conditions":
                    return EditConditions(doc, args);
                case "merge":
                    return MergeSets(doc, args);
                case "rename":
                    return RenameItem(doc, args);
                case "delete":
                    return DeleteItem(doc, args);
                default:
                    throw new ArgumentException("Unsupported navis_selection_sets operation: " + op);
            }
        }

        private static string GetFolderArg(JObject args)
            => (args.Value<string>("folder") ?? args.Value<string>("folder_path") ?? string.Empty).Trim();

        private static JObject ListSets(Document doc, JObject args)
        {
            string name = (args.Value<string>("name") ?? string.Empty).Trim();
            string folder = GetFolderArg(args);
            int limit = Math.Max(1, Math.Min(1000, args.Value<int?>("limit") ?? 200));

            var list = new List<(string Path, SelectionSet Set)>();
            NavisCommands.CollectSelectionSets(doc.SelectionSets?.RootItem, string.Empty, list);

            var arr = new JArray();
            foreach (var entry in list)
            {
                if (arr.Count >= limit) break;
                if (!string.IsNullOrEmpty(folder) && entry.Path.IndexOf(folder, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (!NavisCommands.Matches(entry.Path, name)) continue;
                arr.Add(new JObject
                {
                    ["name"] = entry.Set.DisplayName ?? string.Empty,
                    ["path"] = entry.Path,
                    ["is_search_set"] = entry.Set.HasSearch,
                    ["is_explicit"] = entry.Set.HasExplicitModelItems
                });
            }

            return new JObject
            {
                ["operation"] = "list",
                ["count"] = arr.Count,
                ["selection_sets"] = arr
            };
        }

        private static JObject InspectSet(Document doc, JObject args)
        {
            var entry = RequireSet(doc, ResolveTargetPath(args));
            SelectionSet ss = entry.Set;

            int itemCount = 0;
            try { itemCount = ss.GetSelectedItems()?.Count ?? 0; } catch { }

            var conditions = new JArray();
            if (ss.HasSearch && ss.Search?.SearchConditions != null)
            {
                foreach (SearchCondition sc in ss.Search.SearchConditions)
                {
                    conditions.Add(new JObject
                    {
                        ["category"] = sc.CategoryCombinedName?.DisplayName ?? sc.CategoryCombinedName?.Name ?? string.Empty,
                        ["property"] = sc.PropertyCombinedName?.DisplayName ?? sc.PropertyCombinedName?.Name ?? string.Empty,
                        ["comparison"] = sc.Comparison.ToString(),
                        ["value"] = sc.Value != null ? sc.Value.ToString() : string.Empty,
                        ["options"] = sc.Options.ToString(),
                        ["starts_group"] = (sc.Options & SearchConditionOptions.StartGroup) != 0,
                        ["negated"] = (sc.Options & SearchConditionOptions.NegateCondition) != 0
                    });
                }
            }

            return new JObject
            {
                ["operation"] = "inspect",
                ["name"] = ss.DisplayName ?? string.Empty,
                ["path"] = entry.Path,
                ["is_search_set"] = ss.HasSearch,
                ["is_explicit"] = ss.HasExplicitModelItems,
                ["item_count"] = itemCount,
                ["conditions_count"] = conditions.Count,
                ["conditions"] = conditions
            };
        }

        private static JObject SelectSet(Document doc, JObject args)
        {
            var entry = RequireSet(doc, ResolveTargetPath(args));
            bool addToSelection = args.Value<bool?>("add_to_selection") == true;

            ModelItemCollection items = entry.Set.GetSelectedItems() ?? new ModelItemCollection();
            if (addToSelection)
                doc.CurrentSelection.AddRange(items);
            else
                doc.CurrentSelection.CopyFrom(items);

            return new JObject
            {
                ["operation"] = "select",
                ["name"] = entry.Path,
                ["add_to_selection"] = addToSelection,
                ["set_item_count"] = items.Count,
                ["selected_count"] = doc.CurrentSelection?.SelectedItems?.Count ?? items.Count
            };
        }

        // ------------------------------------------------------------------
        // create_folder
        // ------------------------------------------------------------------

        private static JObject CreateFolder(Document doc, JObject args)
        {
            string folderArg = GetFolderArg(args);
            string nameArg = (args.Value<string>("name") ?? string.Empty).Trim();
            bool dryRun = args.Value<bool?>("dry_run") == true;

            string fullPath = CombineFolderAndName(folderArg, nameArg);
            if (string.IsNullOrWhiteSpace(fullPath))
                throw new ArgumentException("folder or name is required when operation='create_folder'.");

            string[] parts = fullPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            GroupItem current = doc.SelectionSets.RootItem;
            var createdSegments = new JArray();
            bool existed = true;

            foreach (string rawSeg in parts)
            {
                string seg = rawSeg.Trim();
                if (string.IsNullOrEmpty(seg)) continue;

                GroupItem found = FindChildFolder(current, seg);
                if (found != null)
                {
                    current = found;
                }
                else
                {
                    existed = false;
                    createdSegments.Add(seg);
                    if (!dryRun)
                    {
                        var folder = new FolderItem { DisplayName = seg };
                        doc.SelectionSets.AddCopy(current, folder);
                        current = FindChildFolder(current, seg)
                            ?? (current.Children[current.Children.Count - 1] as GroupItem)
                            ?? current;
                    }
                    else
                    {
                        // In dry_run we don't mutate; remaining segments would also be created.
                        current = null;
                    }
                }
            }

            return new JObject
            {
                ["operation"] = "create_folder",
                ["path"] = string.Join("/", parts.Select(p => p.Trim())),
                ["created"] = !existed && !dryRun,
                ["already_exists"] = existed,
                ["created_folders"] = createdSegments,
                ["dry_run"] = dryRun
            };
        }

        // ------------------------------------------------------------------
        // create_from_tree (prefers Search Set by default, or Selection Set)
        // ------------------------------------------------------------------

        private sealed class TreeResolveHit
        {
            public Model Model;
            public ModelItem Node;
            public ModelItem ParentNode;
            public string LeafName;
            public string ResolvedPath;
        }

        private static JObject CreateFromTree(Document doc, JObject args)
        {
            var sw = Stopwatch.StartNew();
            string name = (args.Value<string>("name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("name is required when operation='create_from_tree'.");

            var treePathsArr = args["tree_paths"] as JArray;
            if (treePathsArr == null || treePathsArr.Count == 0)
                throw new ArgumentException("tree_paths (non-empty array of string arrays) is required when operation='create_from_tree'.");

            string folderPath = GetFolderArg(args);
            string onExists = (args.Value<string>("on_exists") ?? "error").Trim().ToLowerInvariant();
            if (onExists != "error" && onExists != "replace" && onExists != "append")
                throw new ArgumentException("Unsupported on_exists value (expected error|replace|append): " + onExists);

            // Always prefer creating Search Sets over explicit Selection Sets unless explicitly overridden.
            string setType = (args.Value<string>("set_type") ?? "search_set").Trim().ToLowerInvariant();
            if (setType != "search_set" && setType != "selection_set")
                throw new ArgumentException("Unsupported set_type (expected search_set|selection_set): " + setType);

            bool includeHidden = args.Value<bool?>("include_hidden") ?? true;
            bool dryRun = args.Value<bool?>("dry_run") == true;
            int maxItems = Math.Max(1, Math.Min(500000, args.Value<int?>("max_items") ?? DefaultMaxItems));
            int timeoutMs = Math.Max(500, Math.Min(60000, args.Value<int?>("timeout_ms") ?? DefaultTimeoutMs));

            // Check on_exists early if folder already exists.
            GroupItem existingFolder = FindExistingFolder(doc, folderPath);
            SelectionSet existingSet = existingFolder != null ? FindChildSet(existingFolder, name, out _) : null;
            if (existingSet != null && onExists == "error")
                throw new InvalidOperationException("set_exists: Selection/Search Set already exists at '" + CombineFolderAndName(folderPath, name) + "'.");

            var hits = new List<TreeResolveHit>();
            var seenNodes = new HashSet<ModelItem>();
            var skipped = new List<string>();

            foreach (JToken pathTok in treePathsArr)
            {
                if (sw.ElapsedMilliseconds >= timeoutMs)
                    throw new TimeoutException($"timeout: create_from_tree exceeded {timeoutMs} ms limit.");

                if (!(pathTok is JArray segsArr) || segsArr.Count == 0)
                    throw new ArgumentException("Each entry in tree_paths must be a non-empty array of node names.");

                var segments = segsArr.Select(t => (t?.Value<string>() ?? string.Empty).Trim()).ToList();
                if (string.IsNullOrEmpty(segments[0]))
                    throw new ArgumentException("First segment of each tree_paths entry must be a model name/substring.");

                Model model = ResolveUniqueModel(doc, segments[0]);
                ModelItem root = model.RootItem;
                if (root == null)
                    throw new InvalidOperationException("model_not_found: Model has no RootItem: " + segments[0]);

                int hitsBeforePath = hits.Count;
                string lastResolved = segments[0];
                WalkTreePath(
                    model,
                    root,
                    null,
                    segments,
                    1,
                    segments[0],
                    includeHidden,
                    maxItems,
                    timeoutMs,
                    sw,
                    hits,
                    seenNodes,
                    skipped,
                    ref lastResolved);

                if (hits.Count == hitsBeforePath)
                {
                    throw new InvalidOperationException(
                        $"path_not_found: No nodes matched [{string.Join(" / ", segments)}]. Last resolved node: '{lastResolved}'.");
                }
            }

            if (hits.Count > maxItems)
                throw new InvalidOperationException($"too_many_items: Resolved {hits.Count} nodes, exceeding max_items ({maxItems}).");

            string fullPath = CombineFolderAndName(folderPath, name);
            bool replaced = existingSet != null && (onExists == "replace" || onExists == "append");
            bool isSearchSet = setType == "search_set";

            if (dryRun)
            {
                return new JObject
                {
                    ["operation"] = "create_from_tree",
                    ["path"] = fullPath,
                    ["set_type"] = setType,
                    ["is_search_set"] = isSearchSet,
                    ["created"] = false,
                    ["replaced"] = replaced,
                    ["resolved_nodes"] = hits.Count,
                    ["item_count"] = hits.Count,
                    ["skipped"] = new JArray(skipped),
                    ["elapsed_ms"] = sw.ElapsedMilliseconds,
                    ["dry_run"] = true
                };
            }

            GroupItem targetFolder = ResolveOrCreateFolder(doc, folderPath, createIfMissing: true);
            existingSet = FindChildSet(targetFolder, name, out int existingIdx);
            if (existingSet != null && onExists == "error")
                throw new InvalidOperationException("set_exists: Selection/Search Set already exists at '" + fullPath + "'.");

            SelectionSet newSet;
            if (isSearchSet)
            {
                Search search = BuildScopedSearchFromTreeHits(hits, existingSet, onExists == "append");
                newSet = new SelectionSet(search) { DisplayName = name };
            }
            else
            {
                var items = new ModelItemCollection();
                if (existingSet != null && onExists == "append")
                {
                    try
                    {
                        var prev = existingSet.GetSelectedItems();
                        if (prev != null) items.AddRange(prev);
                    }
                    catch { }
                }
                foreach (var h in hits)
                    items.Add(h.Node);
                newSet = new SelectionSet(items) { DisplayName = name };
            }

            if (existingSet != null && existingIdx >= 0)
                doc.SelectionSets.ReplaceWithCopy(targetFolder, existingIdx, newSet);
            else
                doc.SelectionSets.AddCopy(targetFolder, newSet);

            // Post-commit read-back verification.
            SelectionSet verified = FindChildSet(targetFolder, name, out _);
            int verifiedCount = hits.Count;
            if (verified != null)
            {
                try
                {
                    if (verified.HasExplicitModelItems)
                        verifiedCount = verified.ExplicitModelItems?.Count ?? hits.Count;
                    else if (verified.HasSearch)
                        verifiedCount = verified.Search?.FindAll(doc, false)?.Count ?? hits.Count;
                }
                catch { }
            }

            return new JObject
            {
                ["operation"] = "create_from_tree",
                ["path"] = fullPath,
                ["set_type"] = setType,
                ["is_search_set"] = verified?.HasSearch ?? isSearchSet,
                ["created"] = existingSet == null,
                ["replaced"] = existingSet != null,
                ["resolved_nodes"] = hits.Count,
                ["item_count"] = verifiedCount,
                ["skipped"] = new JArray(skipped),
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["dry_run"] = false
            };
        }

        private static Search BuildScopedSearchFromTreeHits(
            List<TreeResolveHit> hits,
            SelectionSet existingSet,
            bool appendToExisting)
        {
            var search = new Search();
            var scopeCollection = new ModelItemCollection();
            var scopeSeen = new HashSet<ModelItem>();

            // Preserve existing Search conditions and selection scope on append.
            if (appendToExisting && existingSet != null && existingSet.HasSearch && existingSet.Search != null)
            {
                try
                {
                    if (existingSet.Search.Selection != null && existingSet.Search.Selection.HasExplicitSelection)
                    {
                        foreach (ModelItem mi in existingSet.Search.Selection.ExplicitSelection)
                        {
                            if (scopeSeen.Add(mi)) scopeCollection.Add(mi);
                        }
                    }
                }
                catch { }

                var prevConds = new List<SearchCondition>();
                foreach (SearchCondition sc in existingSet.Search.SearchConditions)
                    prevConds.Add(sc);
                if (prevConds.Count > 0)
                    search.SearchConditions.AddGroup(prevConds);
            }

            // Scope the Search strictly to the matched parent/model nodes so Navisworks
            // never scans unrelated models in the federated NWF, and match leaf names dynamically.
            var addedLeafNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in hits)
            {
                ModelItem scopeNode = h.ParentNode ?? h.Model.RootItem ?? h.Node;
                if (scopeNode != null && scopeSeen.Add(scopeNode))
                    scopeCollection.Add(scopeNode);

                if (!string.IsNullOrEmpty(h.LeafName) && addedLeafNames.Add(h.LeafName))
                {
                    SearchCondition cond = SearchCondition
                        .HasPropertyByName(PropertyCategoryNames.Item, DataPropertyNames.ItemName)
                        .EqualValue(VariantData.FromDisplayString(h.LeafName))
                        .IgnoreStringValueCase();
                    search.SearchConditions.AddGroup(new[] { cond });
                }
            }

            if (scopeCollection.Count > 0)
                search.Selection.CopyFrom(scopeCollection);
            else
                search.Selection.SelectAll();

            search.Locations = SearchLocations.DescendantsAndSelf;
            search.PruneBelowMatch = true;
            return search;
        }

        private static Model ResolveUniqueModel(Document doc, string modelQuery)
        {
            var exact = new List<Model>();
            var partial = new List<Model>();

            foreach (Model m in doc.Models)
            {
                string rootName = m.RootItem?.DisplayName ?? string.Empty;
                string fileName = m.FileName ?? string.Empty;
                string fileOnly = string.IsNullOrEmpty(fileName) ? string.Empty : System.IO.Path.GetFileName(fileName);
                string srcName = m.SourceFileName ?? string.Empty;

                if (string.Equals(rootName, modelQuery, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileOnly, modelQuery, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileName, modelQuery, StringComparison.OrdinalIgnoreCase))
                {
                    exact.Add(m);
                }
                else if (NavisCommands.Matches(rootName, modelQuery) ||
                         NavisCommands.Matches(fileName, modelQuery) ||
                         NavisCommands.Matches(srcName, modelQuery))
                {
                    partial.Add(m);
                }
            }

            var chosen = exact.Count > 0 ? exact : partial;
            if (chosen.Count == 0)
                throw new InvalidOperationException("model_not_found: No appended model matched '" + modelQuery + "'.");
            if (chosen.Count > 1)
            {
                string names = string.Join(", ", chosen.Select(m => m.RootItem?.DisplayName ?? m.FileName));
                throw new InvalidOperationException($"ambiguous_model: '{modelQuery}' matched {chosen.Count} models ({names}).");
            }
            return chosen[0];
        }

        private static void WalkTreePath(
            Model model,
            ModelItem current,
            ModelItem parent,
            List<string> segments,
            int segIndex,
            string currentPath,
            bool includeHidden,
            int maxItems,
            int timeoutMs,
            Stopwatch sw,
            List<TreeResolveHit> hits,
            HashSet<ModelItem> seenNodes,
            List<string> skipped,
            ref string lastResolved)
        {
            if (sw.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException($"timeout: create_from_tree exceeded {timeoutMs} ms limit.");

            if (segIndex >= segments.Count)
            {
                if (!includeHidden && current.IsHidden)
                    return;
                if (seenNodes.Add(current))
                {
                    if (hits.Count >= maxItems)
                        throw new InvalidOperationException($"too_many_items: Exceeded max_items ({maxItems}).");
                    hits.Add(new TreeResolveHit
                    {
                        Model = model,
                        Node = current,
                        ParentNode = parent,
                        LeafName = current.DisplayName ?? string.Empty,
                        ResolvedPath = currentPath
                    });
                }
                return;
            }

            string seg = segments[segIndex];
            if (seg == "*")
            {
                foreach (ModelItem child in current.Children)
                {
                    NavisCancellation.ThrowIfCancelled();
                    if (sw.ElapsedMilliseconds >= timeoutMs)
                        throw new TimeoutException($"timeout: create_from_tree exceeded {timeoutMs} ms limit.");
                    string childName = string.IsNullOrEmpty(child.DisplayName) ? "<unnamed>" : child.DisplayName;
                    string nextPath = currentPath + "/" + childName;
                    lastResolved = nextPath;

                    int before = hits.Count;
                    WalkTreePath(model, child, current, segments, segIndex + 1, nextPath, includeHidden, maxItems, timeoutMs, sw, hits, seenNodes, skipped, ref lastResolved);
                    if (hits.Count == before && segIndex + 1 < segments.Count)
                    {
                        skipped.Add(nextPath + "/" + string.Join("/", segments.Skip(segIndex + 1)));
                    }
                }
                return;
            }

            bool matchedAny = false;
            foreach (ModelItem child in current.Children)
            {
                NavisCancellation.ThrowIfCancelled();
                if (sw.ElapsedMilliseconds >= timeoutMs)
                    throw new TimeoutException($"timeout: create_from_tree exceeded {timeoutMs} ms limit.");
                if (string.Equals(child.DisplayName, seg, StringComparison.OrdinalIgnoreCase))
                {
                    matchedAny = true;
                    string nextPath = currentPath + "/" + (child.DisplayName ?? seg);
                    lastResolved = nextPath;
                    WalkTreePath(model, child, current, segments, segIndex + 1, nextPath, includeHidden, maxItems, timeoutMs, sw, hits, seenNodes, skipped, ref lastResolved);
                }
            }

            if (!matchedAny && segIndex == 1)
            {
                // Top-level explicit segment didn't match; lastResolved remains parent path for path_not_found diagnostic.
            }
        }

        // ------------------------------------------------------------------
        // create_from_selection
        // ------------------------------------------------------------------

        private static JObject CreateFromSelection(Document doc, JObject args)
        {
            string name = (args.Value<string>("name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("name is required when operation='create_from_selection'.");

            string folderPath = GetFolderArg(args);
            string onExists = (args.Value<string>("on_exists") ?? "error").Trim().ToLowerInvariant();
            if (onExists != "error" && onExists != "replace" && onExists != "append")
                throw new ArgumentException("Unsupported on_exists value (expected error|replace|append): " + onExists);

            bool includeHidden = args.Value<bool?>("include_hidden") ?? true;
            bool dryRun = args.Value<bool?>("dry_run") == true;
            int maxItems = Math.Max(1, Math.Min(500000, args.Value<int?>("max_items") ?? DefaultMaxItems));

            ModelItemCollection selected = doc.CurrentSelection?.SelectedItems;
            if (selected == null || selected.Count == 0)
                throw new InvalidOperationException("empty_selection: Current Navisworks selection is empty.");

            var filtered = new ModelItemCollection();
            foreach (ModelItem mi in selected)
            {
                if (!includeHidden && mi.IsHidden) continue;
                filtered.Add(mi);
                if (filtered.Count > maxItems)
                    throw new InvalidOperationException($"too_many_items: Selection exceeds max_items ({maxItems}).");
            }

            if (filtered.Count == 0)
                throw new InvalidOperationException("empty_selection: No visible items in current selection.");

            string fullPath = CombineFolderAndName(folderPath, name);
            GroupItem existingFolder = FindExistingFolder(doc, folderPath);
            SelectionSet existingSet = existingFolder != null ? FindChildSet(existingFolder, name, out _) : null;
            if (existingSet != null && onExists == "error")
                throw new InvalidOperationException("set_exists: Selection/Search Set already exists at '" + fullPath + "'.");

            if (dryRun)
            {
                return new JObject
                {
                    ["operation"] = "create_from_selection",
                    ["path"] = fullPath,
                    ["set_type"] = "selection_set",
                    ["is_search_set"] = false,
                    ["created"] = false,
                    ["replaced"] = existingSet != null,
                    ["item_count"] = filtered.Count,
                    ["dry_run"] = true
                };
            }

            GroupItem targetFolder = ResolveOrCreateFolder(doc, folderPath, createIfMissing: true);
            existingSet = FindChildSet(targetFolder, name, out int existingIdx);
            if (existingSet != null && onExists == "error")
                throw new InvalidOperationException("set_exists: Selection/Search Set already exists at '" + fullPath + "'.");

            var finalItems = new ModelItemCollection();
            if (existingSet != null && onExists == "append")
            {
                try
                {
                    var prev = existingSet.GetSelectedItems();
                    if (prev != null) finalItems.AddRange(prev);
                }
                catch { }
            }
            finalItems.AddRange(filtered);
            if (finalItems.Count > maxItems)
                throw new InvalidOperationException($"too_many_items: Combined selection exceeds max_items ({maxItems}).");

            var newSet = new SelectionSet(finalItems) { DisplayName = name };
            if (existingSet != null && existingIdx >= 0)
                doc.SelectionSets.ReplaceWithCopy(targetFolder, existingIdx, newSet);
            else
                doc.SelectionSets.AddCopy(targetFolder, newSet);

            SelectionSet verified = FindChildSet(targetFolder, name, out _);
            int verifiedCount = verified?.ExplicitModelItems?.Count ?? finalItems.Count;

            return new JObject
            {
                ["operation"] = "create_from_selection",
                ["path"] = fullPath,
                ["set_type"] = "selection_set",
                ["is_search_set"] = false,
                ["created"] = existingSet == null,
                ["replaced"] = existingSet != null,
                ["item_count"] = verifiedCount,
                ["dry_run"] = false
            };
        }

        // ------------------------------------------------------------------
        // create_search_set / edit_conditions / merge
        // ------------------------------------------------------------------

        private static JObject CreateSearchSet(Document doc, JObject args)
        {
            string name = (args.Value<string>("name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("name is required when operation='create_search_set'.");

            string folderPath = GetFolderArg(args);
            bool createFolders = args.Value<bool?>("create_folders") ?? true;

            Search search = BuildSearchFromArgs(args);
            var newSet = new SelectionSet(search) { DisplayName = name };

            GroupItem targetFolder = ResolveOrCreateFolder(doc, folderPath, createFolders);
            doc.SelectionSets.AddCopy(targetFolder, newSet);

            string fullPath = CombineFolderAndName(folderPath, name);
            int itemCount = 0;
            try { itemCount = search.FindAll(doc, false)?.Count ?? 0; } catch { }

            return new JObject
            {
                ["operation"] = "create_search_set",
                ["created"] = true,
                ["name"] = name,
                ["path"] = fullPath,
                ["is_search_set"] = true,
                ["conditions_count"] = search.SearchConditions.Count,
                ["matching_item_count"] = itemCount
            };
        }

        private static JObject EditConditions(Document doc, JObject args)
        {
            var entry = RequireSet(doc, ResolveTargetPath(args));
            if (!entry.Set.HasSearch)
                throw new InvalidOperationException("Target set is not a Search Set: " + entry.Path);

            string editMode = (args.Value<string>("edit_mode") ?? "replace").Trim().ToLowerInvariant();
            GroupItem parent = entry.Set.Parent ?? doc.SelectionSets.RootItem;
            int idx = parent.Children.IndexOf(entry.Set);
            if (idx < 0)
                throw new InvalidOperationException("Unable to locate index of Search Set: " + entry.Path);

            var copy = (SelectionSet)entry.Set.CreateCopy();
            Search newSearch = BuildSearchFromArgs(args);

            if (editMode == "append_or_group")
            {
                var merged = new Search(copy.Search);
                var groupConds = new List<SearchCondition>();
                foreach (SearchCondition sc in newSearch.SearchConditions)
                    groupConds.Add(sc);
                if (groupConds.Count > 0)
                    merged.SearchConditions.AddGroup(groupConds);
                copy.Search.Clear();
                foreach (SearchCondition sc in merged.SearchConditions)
                    copy.Search.SearchConditions.Add(sc);
            }
            else
            {
                copy.Search.Clear();
                copy.Search.Selection.SelectAll();
                copy.Search.Locations = newSearch.Locations;
                foreach (SearchCondition sc in newSearch.SearchConditions)
                    copy.Search.SearchConditions.Add(sc);
            }

            doc.SelectionSets.ReplaceWithCopy(parent, idx, copy);

            int itemCount = 0;
            try { itemCount = copy.Search.FindAll(doc, false)?.Count ?? 0; } catch { }

            return new JObject
            {
                ["operation"] = "edit_conditions",
                ["updated"] = true,
                ["edit_mode"] = editMode,
                ["path"] = entry.Path,
                ["conditions_count"] = copy.Search.SearchConditions.Count,
                ["matching_item_count"] = itemCount
            };
        }

        private static JObject MergeSets(Document doc, JObject args)
        {
            var sourceNames = args["source_sets"] as JArray;
            if (sourceNames == null || sourceNames.Count < 2)
                throw new ArgumentException("source_sets (array of at least 2 Search Set names/paths) is required when operation='merge'.");

            string targetName = (args.Value<string>("target_name") ?? args.Value<string>("name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(targetName))
                throw new ArgumentException("target_name (or name) is required when operation='merge'.");

            string folderPath = GetFolderArg(args);
            bool createFolders = args.Value<bool?>("create_folders") ?? true;
            bool deleteSources = args.Value<bool?>("delete_sources") == true;

            var resolvedSources = new List<(string Path, SelectionSet Set)>();
            foreach (JToken tok in sourceNames)
            {
                string sn = (tok?.Value<string>() ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(sn)) continue;
                var entry = RequireSet(doc, sn);
                if (!entry.Set.HasSearch)
                    throw new InvalidOperationException("Merge requires Search Sets; explicit set cannot be merged by conditions: " + entry.Path);
                resolvedSources.Add(entry);
            }

            if (resolvedSources.Count < 2)
                throw new ArgumentException("At least 2 valid Search Sets are required for merge.");

            var combined = new Search();
            combined.Selection.SelectAll();
            combined.Locations = SearchLocations.DescendantsAndSelf;

            foreach (var src in resolvedSources)
            {
                if (src.Set.Search == null) continue;
                var conds = new List<SearchCondition>();
                foreach (SearchCondition sc in src.Set.Search.SearchConditions)
                    conds.Add(sc);
                if (conds.Count > 0)
                    combined.SearchConditions.AddGroup(conds);
            }

            GroupItem targetFolder = !string.IsNullOrEmpty(folderPath)
                ? ResolveOrCreateFolder(doc, folderPath, createFolders)
                : (resolvedSources[0].Set.Parent ?? doc.SelectionSets.RootItem);

            var mergedSet = new SelectionSet(combined) { DisplayName = targetName };

            SelectionSet existing = FindChildSet(targetFolder, targetName, out int existingIdx);
            if (existing != null && existingIdx >= 0)
                doc.SelectionSets.ReplaceWithCopy(targetFolder, existingIdx, mergedSet);
            else
                doc.SelectionSets.AddCopy(targetFolder, mergedSet);

            int deletedCount = 0;
            if (deleteSources)
            {
                foreach (var src in resolvedSources)
                {
                    if (string.Equals(src.Set.DisplayName, targetName, StringComparison.OrdinalIgnoreCase) &&
                        src.Set.Parent == targetFolder)
                        continue;
                    if (doc.SelectionSets.Remove(src.Set))
                        deletedCount++;
                }
            }

            int itemCount = 0;
            try { itemCount = combined.FindAll(doc, false)?.Count ?? 0; } catch { }

            return new JObject
            {
                ["operation"] = "merge",
                ["merged"] = true,
                ["target_name"] = targetName,
                ["is_search_set"] = true,
                ["replaced_existing"] = existing != null,
                ["source_count"] = resolvedSources.Count,
                ["sources"] = new JArray(resolvedSources.Select(s => s.Path)),
                ["deleted_sources"] = deletedCount,
                ["conditions_count"] = combined.SearchConditions.Count,
                ["matching_item_count"] = itemCount
            };
        }

        // ------------------------------------------------------------------
        // rename & delete (supports both Selection/Search Sets AND Folders)
        // ------------------------------------------------------------------

        private static JObject RenameItem(Document doc, JObject args)
        {
            string targetPath = ResolveTargetPath(args);
            string newName = (args.Value<string>("new_name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(newName))
                throw new ArgumentException("new_name is required when operation='rename'.");

            var item = RequireSavedItemOrFolder(doc, targetPath);
            string oldName = item.Item.DisplayName ?? string.Empty;
            doc.SelectionSets.EditDisplayName(item.Item, newName);

            return new JObject
            {
                ["operation"] = "rename",
                ["renamed"] = true,
                ["is_folder"] = item.IsFolder,
                ["old_name"] = oldName,
                ["new_name"] = newName,
                ["old_path"] = item.Path
            };
        }

        private static JObject DeleteItem(Document doc, JObject args)
        {
            string targetPath = ResolveTargetPath(args);
            var item = RequireSavedItemOrFolder(doc, targetPath);

            if (item.IsFolder && item.Item is GroupItem grp && grp.Children != null && grp.Children.Count > 0)
            {
                throw new InvalidOperationException(
                    $"folder_not_empty: Folder '{item.Path}' contains {grp.Children.Count} child item(s) and cannot be deleted.");
            }

            bool removed = doc.SelectionSets.Remove(item.Item);
            return new JObject
            {
                ["operation"] = "delete",
                ["deleted"] = removed,
                ["is_folder"] = item.IsFolder,
                ["deleted_path"] = item.Path,
                ["deleted_name"] = item.Item.DisplayName ?? string.Empty
            };
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private static string ResolveTargetPath(JObject args)
        {
            string folder = GetFolderArg(args);
            string name = (args.Value<string>("name") ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(folder) && !string.IsNullOrEmpty(name) && !name.Contains("/"))
                return CombineFolderAndName(folder, name);
            return !string.IsNullOrEmpty(name) ? name : folder;
        }

        private static string CombineFolderAndName(string folder, string name)
        {
            string f = (folder ?? string.Empty).Trim().Trim('/', '\\');
            string n = (name ?? string.Empty).Trim().Trim('/', '\\');
            if (string.IsNullOrEmpty(f)) return n;
            if (string.IsNullOrEmpty(n)) return f;
            return f + "/" + n;
        }

        private static (string Path, SelectionSet Set) RequireSet(Document doc, string name)
        {
            string trimmed = (name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
                throw new ArgumentException("name is required.");

            var list = new List<(string Path, SelectionSet Set)>();
            NavisCommands.CollectSelectionSets(doc.SelectionSets?.RootItem, string.Empty, list);

            var match = list.FirstOrDefault(x =>
                string.Equals(x.Path, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.Set.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase));
            if (match.Set == null)
                throw new InvalidOperationException("Selection/Search Set not found: " + trimmed);
            return match;
        }

        private static (string Path, SavedItem Item, bool IsFolder) RequireSavedItemOrFolder(Document doc, string target)
        {
            string trimmed = (target ?? string.Empty).Trim().Trim('/', '\\');
            if (string.IsNullOrWhiteSpace(trimmed))
                throw new ArgumentException("name or folder is required.");

            var all = new List<(string Path, SavedItem Item, bool IsFolder)>();
            CollectAllItemsAndFolders(doc.SelectionSets?.RootItem, string.Empty, all);

            var exactPath = all.FirstOrDefault(x => string.Equals(x.Path, trimmed, StringComparison.OrdinalIgnoreCase));
            if (exactPath.Item != null) return exactPath;

            var byName = all.FirstOrDefault(x => string.Equals(x.Item.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase));
            if (byName.Item != null) return byName;

            throw new InvalidOperationException("Selection/Search Set or folder not found: " + trimmed);
        }

        private static void CollectAllItemsAndFolders(GroupItem group, string prefix, List<(string Path, SavedItem Item, bool IsFolder)> acc)
        {
            if (group == null) return;
            foreach (SavedItem item in group.Children)
            {
                NavisCancellation.ThrowIfCancelled();
                string path = string.IsNullOrEmpty(prefix) ? item.DisplayName : prefix + "/" + item.DisplayName;
                if (item is SelectionSet ss)
                {
                    acc.Add((path, ss, false));
                }
                else if (item is GroupItem sub)
                {
                    acc.Add((path, sub, true));
                    CollectAllItemsAndFolders(sub, path, acc);
                }
            }
        }

        private static GroupItem FindChildFolder(GroupItem parent, string seg)
        {
            if (parent?.Children == null) return null;
            foreach (SavedItem child in parent.Children)
            {
                if (child is GroupItem g && !(child is SelectionSet) &&
                    string.Equals(g.DisplayName, seg, StringComparison.OrdinalIgnoreCase))
                    return g;
            }
            return null;
        }

        private static SelectionSet FindChildSet(GroupItem parent, string name, out int index)
        {
            index = -1;
            if (parent?.Children == null) return null;
            for (int i = 0; i < parent.Children.Count; i++)
            {
                if (parent.Children[i] is SelectionSet ss &&
                    string.Equals(ss.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    return ss;
                }
            }
            return null;
        }

        private static GroupItem FindExistingFolder(Document doc, string folderPath)
        {
            GroupItem current = doc.SelectionSets.RootItem;
            if (string.IsNullOrWhiteSpace(folderPath))
                return current;

            string[] parts = folderPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawPart in parts)
            {
                string part = rawPart.Trim();
                if (string.IsNullOrEmpty(part)) continue;
                current = FindChildFolder(current, part);
                if (current == null) return null;
            }
            return current;
        }

        private static GroupItem ResolveOrCreateFolder(Document doc, string folderPath, bool createIfMissing)
        {
            GroupItem current = doc.SelectionSets.RootItem;
            if (string.IsNullOrWhiteSpace(folderPath))
                return current;

            string[] parts = folderPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawPart in parts)
            {
                string part = rawPart.Trim();
                if (string.IsNullOrEmpty(part)) continue;

                GroupItem found = FindChildFolder(current, part);
                if (found != null)
                {
                    current = found;
                }
                else if (createIfMissing)
                {
                    var folder = new FolderItem { DisplayName = part };
                    doc.SelectionSets.AddCopy(current, folder);
                    current = FindChildFolder(current, part)
                        ?? (current.Children[current.Children.Count - 1] as GroupItem)
                        ?? current;
                }
                else
                {
                    throw new InvalidOperationException("Selection Set folder not found: " + folderPath);
                }
            }
            return current;
        }

        private static Search BuildSearchFromArgs(JObject args)
        {
            var search = new Search();
            search.Selection.SelectAll();
            search.Locations = SearchLocations.DescendantsAndSelf;

            if (args["condition_groups"] is JArray groupsArr && groupsArr.Count > 0)
            {
                foreach (JToken gt in groupsArr)
                {
                    if (!(gt is JArray condArr) || condArr.Count == 0) continue;
                    var group = new List<SearchCondition>();
                    foreach (JToken ct in condArr)
                    {
                        if (ct is JObject co)
                            group.Add(BuildCondition(co));
                    }
                    if (group.Count > 0)
                        search.SearchConditions.AddGroup(group);
                }
            }
            else if (args["conditions"] is JArray condsArr && condsArr.Count > 0)
            {
                foreach (JToken ct in condsArr)
                {
                    if (ct is JObject co)
                        search.SearchConditions.Add(BuildCondition(co));
                }
            }
            else
            {
                throw new ArgumentException("Either 'conditions' or 'condition_groups' (non-empty array) is required.");
            }

            if (search.SearchConditions.Count == 0)
                throw new ArgumentException("At least one valid search condition is required.");

            return search;
        }

        private static SearchCondition BuildCondition(JObject co)
        {
            string category = (co.Value<string>("category") ?? string.Empty).Trim();
            string property = (co.Value<string>("property") ?? string.Empty).Trim();
            string comparison = (co.Value<string>("comparison") ?? "contains").Trim().ToLowerInvariant();
            string value = co.Value<string>("value") ?? string.Empty;
            bool ignoreCase = co.Value<bool?>("ignore_case") ?? true;
            bool negate = co.Value<bool?>("negate") == true;
            bool orGroup = co.Value<bool?>("or_group") == true;

            if (string.IsNullOrWhiteSpace(category))
                throw new ArgumentException("Each search condition requires 'category' (e.g. 'Item', 'Element').");

            SearchCondition sc = string.IsNullOrWhiteSpace(property)
                ? SearchCondition.HasCategoryByDisplayName(category)
                : SearchCondition.HasPropertyByDisplayName(category, property);

            switch (comparison)
            {
                case "equals":
                case "equal":
                case "=":
                    sc = sc.EqualValue(VariantData.FromDisplayString(value));
                    break;
                case "not_equals":
                case "!=":
                    sc = sc.EqualValue(VariantData.FromDisplayString(value)).Negate();
                    break;
                case "contains":
                    sc = sc.DisplayStringContains(value);
                    break;
                case "wildcard":
                    sc = sc.DisplayStringWildcard(value);
                    break;
                case "defined":
                    break;
                case "undefined":
                    sc = sc.Negate();
                    break;
                default:
                    throw new ArgumentException("Unsupported search condition comparison: " + comparison);
            }

            if (ignoreCase && comparison != "defined" && comparison != "undefined")
                sc = sc.IgnoreStringValueCase();
            if (negate)
                sc = sc.Negate();
            if (orGroup)
                sc = sc.StartGroup();

            return sc;
        }
    }
}
