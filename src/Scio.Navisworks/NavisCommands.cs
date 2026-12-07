using System;
using System.Collections.Generic;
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
    /// Clean-room Navisworks Manage command handlers (context, Clash Detective,
    /// viewpoints, selection sets, properties, and item search).
    /// </summary>
    internal static class NavisCommands
    {
        public static Dictionary<string, Func<JObject, JObject>> BuildHandlers(string navisYear, string addinVersion)
        {
            return new Dictionary<string, Func<JObject, JObject>>(StringComparer.OrdinalIgnoreCase)
            {
                ["scio_health"] = _ => Health(navisYear, addinVersion),
                ["navis_context"] = Context,
                ["navis_clashes"] = Clashes,
                ["navis_viewpoints"] = Viewpoints,
                ["navis_selection_sets"] = SelectionSets,
                ["navis_properties"] = Properties,
                ["navis_search"] = Search,
                ["navis_bbox"] = BoundingBox,
                ["navis_model_transform"] = ModelTransform
            };
        }

        private static Document RequireDoc()
        {
            Document doc = Application.ActiveDocument;
            if (doc == null)
                throw new InvalidOperationException("No active Navisworks document is open.");
            return doc;
        }

        private static JObject Health(string navisYear, string addinVersion)
        {
            Document doc = Application.ActiveDocument;
            return new JObject
            {
                ["status"] = "ok",
                ["host"] = "navisworks",
                ["navisworks_year"] = navisYear,
                ["addin_version"] = addinVersion,
                ["document_open"] = doc != null,
                ["document_title"] = doc?.Title ?? string.Empty,
                ["file_name"] = doc?.FileName ?? string.Empty
            };
        }

        private static JObject Context(JObject args)
        {
            Document doc = RequireDoc();
            bool includeModels = args.Value<bool?>("include_models") ?? true;

            var modelsArr = new JArray();
            if (includeModels && doc.Models != null)
            {
                foreach (Model m in doc.Models)
                {
                    modelsArr.Add(new JObject
                    {
                        ["file_name"] = m.FileName ?? string.Empty,
                        ["source_file_name"] = m.SourceFileName ?? string.Empty,
                        ["units"] = m.Units.ToString(),
                        ["root_display_name"] = m.RootItem?.DisplayName ?? string.Empty
                    });
                }
            }

            int clashTestCount = 0;
            try
            {
                var clashDoc = doc.GetClash();
                clashTestCount = EnumerateClashTests(clashDoc).Count;
            }
            catch { }

            return new JObject
            {
                ["title"] = doc.Title ?? string.Empty,
                ["file_name"] = doc.FileName ?? string.Empty,
                ["units"] = doc.Units.ToString(),
                ["model_count"] = doc.Models?.Count ?? 0,
                ["models"] = modelsArr,
                ["selected_count"] = doc.CurrentSelection?.SelectedItems?.Count ?? 0,
                ["saved_viewpoints_root_count"] = doc.SavedViewpoints?.RootItem?.Children?.Count ?? 0,
                ["selection_sets_root_count"] = doc.SelectionSets?.RootItem?.Children?.Count ?? 0,
                ["clash_test_count"] = clashTestCount
            };
        }

        private static JObject Clashes(JObject args)
        {
            Document doc = RequireDoc();
            var clashDoc = doc.GetClash();
            if (clashDoc == null)
                throw new InvalidOperationException("Clash Detective is unavailable in this Navisworks session (requires Navisworks Manage).");

            var clashTests = EnumerateClashTests(clashDoc);
            string op = (args.Value<string>("operation") ?? "summary").Trim().ToLowerInvariant();
            string testFilter = (args.Value<string>("test_name") ?? string.Empty).Trim();
            string statusFilter = (args.Value<string>("status_filter") ?? "all").Trim().ToLowerInvariant();
            int limit = Math.Max(1, Math.Min(5000, args.Value<int?>("limit") ?? 200));

            if (op == "summary")
            {
                var tests = new JArray();
                foreach (ClashTest test in clashTests)
                {
                    if (!Matches(test.DisplayName, testFilter)) continue;

                    int total = 0, nNew = 0, nActive = 0, nReviewed = 0, nApproved = 0, nResolved = 0;
                    foreach (SavedItem child in test.Children)
                        CountClashResults(child, ref total, ref nNew, ref nActive, ref nReviewed, ref nApproved, ref nResolved);

                    tests.Add(new JObject
                    {
                        ["name"] = test.DisplayName ?? string.Empty,
                        ["test_type"] = test.TestType.ToString(),
                        ["tolerance"] = Math.Round(test.Tolerance, 5),
                        ["status"] = test.Status.ToString(),
                        ["total_clashes"] = total,
                        ["new"] = nNew,
                        ["active"] = nActive,
                        ["reviewed"] = nReviewed,
                        ["approved"] = nApproved,
                        ["resolved"] = nResolved
                    });
                }
                return new JObject
                {
                    ["operation"] = "summary",
                    ["test_count"] = tests.Count,
                    ["tests"] = tests
                };
            }

            var rows = new JArray();
            foreach (ClashTest test in clashTests)
            {
                if (rows.Count >= limit) break;
                if (!Matches(test.DisplayName, testFilter)) continue;

                foreach (SavedItem child in test.Children)
                {
                    CollectClashResults(test.DisplayName ?? string.Empty, child, statusFilter, limit, rows);
                    if (rows.Count >= limit) break;
                }
            }

            if (op == "export_csv")
            {
                string dataRoot = Environment.GetEnvironmentVariable("SCIO_DATA_ROOT");
                if (string.IsNullOrWhiteSpace(dataRoot))
                    dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scio");
                string salidas = Path.Combine(dataRoot, "salidas");
                Directory.CreateDirectory(salidas);

                string safeDoc = Sanitize(Path.GetFileNameWithoutExtension(doc.Title));
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string csvPath = Path.Combine(salidas, "navis_clashes_" + safeDoc + "_" + stamp + ".csv");

                var lines = new List<string> { "test_name,clash_name,status,distance,grid_location,item1,item2" };
                foreach (JObject r in rows.OfType<JObject>())
                {
                    lines.Add(string.Join(",",
                        Csv(r.Value<string>("test_name")),
                        Csv(r.Value<string>("clash_name")),
                        Csv(r.Value<string>("status")),
                        r.Value<double>("distance").ToString("0.####", CultureInfo.InvariantCulture),
                        Csv(r.Value<string>("grid_location")),
                        Csv(r.Value<string>("item1")),
                        Csv(r.Value<string>("item2"))));
                }
                File.WriteAllLines(csvPath, lines, new UTF8Encoding(false));

                return new JObject
                {
                    ["operation"] = "export_csv",
                    ["rows_exported"] = rows.Count,
                    ["csv_path"] = csvPath
                };
            }

            return new JObject
            {
                ["operation"] = "results",
                ["count"] = rows.Count,
                ["clashes"] = rows
            };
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

        private static void CollectClashResults(string testName, SavedItem item, string statusFilter, int limit, JArray target)
        {
            if (target.Count >= limit) return;
            if (item is ClashResult cr)
            {
                string st = cr.Status.ToString();
                if (statusFilter != "all" && !string.Equals(st, statusFilter, StringComparison.OrdinalIgnoreCase))
                    return;

                Point3D c = cr.Center;
                string centerStr = c != null
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0.###},{1:0.###},{2:0.###}", c.X, c.Y, c.Z)
                    : string.Empty;

                target.Add(new JObject
                {
                    ["test_name"] = testName,
                    ["clash_name"] = cr.DisplayName ?? string.Empty,
                    ["status"] = st,
                    ["distance"] = Math.Round(cr.Distance, 4),
                    ["grid_location"] = centerStr,
                    ["item1"] = cr.CompositeItem1?.DisplayName ?? string.Empty,
                    ["item2"] = cr.CompositeItem2?.DisplayName ?? string.Empty
                });
            }
            else if (item is GroupItem grp)
            {
                foreach (SavedItem c in grp.Children)
                {
                    CollectClashResults(testName, c, statusFilter, limit, target);
                    if (target.Count >= limit) break;
                }
            }
        }

        private static JObject Viewpoints(JObject args)
        {
            Document doc = RequireDoc();
            string op = (args.Value<string>("operation") ?? "list").Trim().ToLowerInvariant();
            string name = (args.Value<string>("name") ?? string.Empty).Trim();
            int limit = Math.Max(1, Math.Min(1000, args.Value<int?>("limit") ?? 200));

            var list = new List<(string Path, SavedViewpoint Vp)>();
            CollectViewpoints(doc.SavedViewpoints?.RootItem, string.Empty, list);

            if (op == "activate")
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("name is required when operation='activate'.");

                var match = list.FirstOrDefault(x =>
                    string.Equals(x.Vp.DisplayName, name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(x.Path, name, StringComparison.OrdinalIgnoreCase));
                if (match.Vp == null)
                    throw new InvalidOperationException("Saved viewpoint not found: " + name);

                doc.SavedViewpoints.CurrentSavedViewpoint = match.Vp;
                return new JObject
                {
                    ["operation"] = "activate",
                    ["activated"] = match.Path
                };
            }

            var arr = new JArray();
            foreach (var entry in list)
            {
                if (arr.Count >= limit) break;
                if (!Matches(entry.Path, name)) continue;
                arr.Add(new JObject
                {
                    ["name"] = entry.Vp.DisplayName ?? string.Empty,
                    ["path"] = entry.Path
                });
            }
            return new JObject
            {
                ["operation"] = "list",
                ["count"] = arr.Count,
                ["viewpoints"] = arr
            };
        }

        private static void CollectViewpoints(GroupItem group, string prefix, List<(string Path, SavedViewpoint Vp)> acc)
        {
            if (group == null) return;
            foreach (SavedItem item in group.Children)
            {
                string path = string.IsNullOrEmpty(prefix) ? item.DisplayName : prefix + "/" + item.DisplayName;
                if (item is SavedViewpoint vp)
                    acc.Add((path, vp));
                else if (item is GroupItem sub)
                    CollectViewpoints(sub, path, acc);
            }
        }

        private static JObject SelectionSets(JObject args)
        {
            Document doc = RequireDoc();
            string op = (args.Value<string>("operation") ?? "list").Trim().ToLowerInvariant();
            string name = (args.Value<string>("name") ?? string.Empty).Trim();
            int limit = Math.Max(1, Math.Min(1000, args.Value<int?>("limit") ?? 200));

            var list = new List<(string Path, SelectionSet Set)>();
            CollectSelectionSets(doc.SelectionSets?.RootItem, string.Empty, list);

            if (op == "select")
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("name is required when operation='select'.");

                var match = list.FirstOrDefault(x =>
                    string.Equals(x.Set.DisplayName, name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(x.Path, name, StringComparison.OrdinalIgnoreCase));
                if (match.Set == null)
                    throw new InvalidOperationException("Selection/Search Set not found: " + name);

                ModelItemCollection items = match.Set.GetSelectedItems();
                doc.CurrentSelection.CopyFrom(items);
                return new JObject
                {
                    ["operation"] = "select",
                    ["name"] = match.Path,
                    ["selected_count"] = items.Count
                };
            }

            var arr = new JArray();
            foreach (var entry in list)
            {
                if (arr.Count >= limit) break;
                if (!Matches(entry.Path, name)) continue;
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

        private static void CollectSelectionSets(GroupItem group, string prefix, List<(string Path, SelectionSet Set)> acc)
        {
            if (group == null) return;
            foreach (SavedItem item in group.Children)
            {
                string path = string.IsNullOrEmpty(prefix) ? item.DisplayName : prefix + "/" + item.DisplayName;
                if (item is SelectionSet ss)
                    acc.Add((path, ss));
                else if (item is GroupItem sub)
                    CollectSelectionSets(sub, path, acc);
            }
        }

        private static readonly string[] ModelFileExtensions = new[]
        {
            ".nwc", ".nwd", ".nwf", ".rvt", ".dwg", ".dxf", ".ifc", ".dgn", ".fbx", ".obj", ".stp", ".step"
        };

        private static bool LooksLikeModelFileFilter(string filter)
        {
            if (string.IsNullOrWhiteSpace(filter)) return false;
            string trimmed = filter.Trim();
            foreach (string ext in ModelFileExtensions)
            {
                if (trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static List<ModelItem> FindModelRootMatches(Document doc, string nameFilter, int limit)
        {
            var roots = new List<ModelItem>();
            if (doc?.Models == null || limit <= 0) return roots;
            foreach (Model m in doc.Models)
            {
                if (roots.Count >= limit) break;
                ModelItem root = m.RootItem;
                if (root == null) continue;
                if (string.IsNullOrEmpty(nameFilter) ||
                    Matches(root.DisplayName, nameFilter) ||
                    Matches(m.FileName, nameFilter) ||
                    Matches(m.SourceFileName, nameFilter))
                {
                    roots.Add(root);
                }
            }
            return roots;
        }

        private static List<ModelItem> FindItemsFast(
            Document doc,
            string nameContains,
            string category,
            string property,
            string valueContains,
            int limit)
        {
            var results = new List<ModelItem>();
            var seen = new HashSet<ModelItem>();
            if (doc?.Models == null || limit <= 0) return results;

            bool hasPropFilter = !string.IsNullOrEmpty(category) ||
                                 !string.IsNullOrEmpty(property) ||
                                 !string.IsNullOrEmpty(valueContains);

            // Fast path 1: check Document.Models roots first (sub-millisecond).
            // If nameContains looks like a model filename (e.g. ends with .nwc) and matches model roots,
            // return those roots immediately without scanning descendants.
            if (!string.IsNullOrEmpty(nameContains))
            {
                var rootMatches = FindModelRootMatches(doc, nameContains, limit);
                foreach (ModelItem root in rootMatches)
                {
                    if (results.Count >= limit) break;
                    if (hasPropFilter && !ItemMatchesPropertyFilter(root, category, property, valueContains))
                        continue;
                    if (seen.Add(root))
                        results.Add(root);
                }

                if (results.Count >= limit || (LooksLikeModelFileFilter(nameContains) && results.Count > 0))
                    return results;
            }

            // Fast path 2: use Navisworks native Search API with FindIncremental (stops at limit).
            var search = new Search();
            search.Selection.SelectAll();
            search.Locations = SearchLocations.DescendantsAndSelf;

            bool addedNativeCondition = false;
            if (!string.IsNullOrEmpty(nameContains))
            {
                search.SearchConditions.Add(
                    SearchCondition.HasPropertyByName(PropertyCategoryNames.Item, DataPropertyNames.ItemName)
                        .DisplayStringContains(nameContains)
                        .IgnoreStringValueCase());
                addedNativeCondition = true;
            }

            bool usedExactPropCondition = false;
            if (!string.IsNullOrEmpty(category) && !string.IsNullOrEmpty(property))
            {
                search.SearchConditions.Add(
                    SearchCondition.HasPropertyByDisplayName(category, property));
                addedNativeCondition = true;
                usedExactPropCondition = true;
            }
            else if (!string.IsNullOrEmpty(category))
            {
                search.SearchConditions.Add(
                    SearchCondition.HasCategoryByDisplayName(category));
                addedNativeCondition = true;
                usedExactPropCondition = true;
            }

            if (addedNativeCondition)
            {
                try
                {
                    foreach (ModelItem mi in search.FindIncremental(doc, false))
                    {
                        if (results.Count >= limit) break;
                        if (mi == null || seen.Contains(mi)) continue;
                        if (!string.IsNullOrEmpty(nameContains) && !Matches(mi.DisplayName, nameContains)) continue;
                        if (hasPropFilter && !ItemMatchesPropertyFilter(mi, category, property, valueContains)) continue;
                        if (seen.Add(mi))
                            results.Add(mi);
                    }
                }
                catch
                {
                    // Fall through to bounded traversal if native Search fails on a custom condition.
                }

                // If native Search already found items, or we did not use an exact category/property name
                // that might have missed a substring match, we are done.
                if (results.Count > 0 || !usedExactPropCondition)
                    return results;
            }

            // Fallback (substring category/property filter that didn't match exact display names,
            // or completely unfiltered search): bounded traversal with safety cap.
            IEnumerable<ModelItem> fallbackSource;
            if (!string.IsNullOrEmpty(nameContains))
            {
                var nameSearch = new Search();
                nameSearch.Selection.SelectAll();
                nameSearch.Locations = SearchLocations.DescendantsAndSelf;
                nameSearch.SearchConditions.Add(
                    SearchCondition.HasPropertyByName(PropertyCategoryNames.Item, DataPropertyNames.ItemName)
                        .DisplayStringContains(nameContains)
                        .IgnoreStringValueCase());
                fallbackSource = nameSearch.FindIncremental(doc, false);
            }
            else
            {
                fallbackSource = doc.Models.CreateCollectionFromRootItems().DescendantsAndSelf;
            }

            foreach (ModelItem mi in fallbackSource)
            {
                if (results.Count >= limit) break;
                if (mi == null || seen.Contains(mi)) continue;
                if (!string.IsNullOrEmpty(nameContains) && !Matches(mi.DisplayName, nameContains)) continue;
                if (hasPropFilter && !ItemMatchesPropertyFilter(mi, category, property, valueContains)) continue;
                if (seen.Add(mi))
                    results.Add(mi);
            }

            return results;
        }

        private static bool ItemMatchesPropertyFilter(ModelItem mi, string category, string property, string valueContains)
        {
            try
            {
                foreach (PropertyCategory cat in mi.PropertyCategories)
                {
                    if (!string.IsNullOrEmpty(category) && !Matches(cat.DisplayName, category)) continue;
                    foreach (DataProperty p in cat.Properties)
                    {
                        try
                        {
                            if (!string.IsNullOrEmpty(property) && !Matches(p.DisplayName, property)) continue;
                            string val = FormatVariantData(p.Value);
                            if (!string.IsNullOrEmpty(valueContains) && !Matches(val, valueContains)) continue;
                            return true;
                        }
                        catch
                        {
                            // Skip individual unreadable property
                        }
                    }
                }
            }
            catch
            {
                // Skip unreadable category collection
            }
            return false;
        }

        private static string FormatVariantData(VariantData v)
        {
            if (v == null) return string.Empty;
            try
            {
                switch (v.DataType)
                {
                    case VariantDataType.None:
                        return string.Empty;
                    case VariantDataType.DisplayString:
                        return v.ToDisplayString() ?? string.Empty;
                    case VariantDataType.IdentifierString:
                        return v.ToIdentifierString() ?? string.Empty;
                    case VariantDataType.Boolean:
                        return v.ToBoolean() ? "true" : "false";
                    case VariantDataType.Int32:
                        return v.ToInt32().ToString(CultureInfo.InvariantCulture);
                    case VariantDataType.Double:
                        return v.ToDouble().ToString("G", CultureInfo.InvariantCulture);
                    case VariantDataType.DoubleLength:
                        return v.ToDoubleLength().ToString("G", CultureInfo.InvariantCulture);
                    case VariantDataType.DoubleAngle:
                        return v.ToDoubleAngle().ToString("G", CultureInfo.InvariantCulture);
                    case VariantDataType.DoubleArea:
                        return v.ToDoubleArea().ToString("G", CultureInfo.InvariantCulture);
                    case VariantDataType.DoubleVolume:
                        return v.ToDoubleVolume().ToString("G", CultureInfo.InvariantCulture);
                    case VariantDataType.DateTime:
                        return v.ToDateTime().ToString("o", CultureInfo.InvariantCulture);
                    case VariantDataType.NamedConstant:
                        NamedConstant nc = v.ToNamedConstant();
                        return nc?.DisplayName ?? nc?.Name ?? string.Empty;
                    case VariantDataType.Point3D:
                        Point3D p3 = v.ToPoint3D();
                        return p3 != null
                            ? string.Format(CultureInfo.InvariantCulture, "({0:G}, {1:G}, {2:G})", p3.X, p3.Y, p3.Z)
                            : string.Empty;
                    case VariantDataType.Point2D:
                        Point2D p2 = v.ToPoint2D();
                        return p2 != null
                            ? string.Format(CultureInfo.InvariantCulture, "({0:G}, {1:G})", p2.X, p2.Y)
                            : string.Empty;
                    default:
                        return v.ToString() ?? string.Empty;
                }
            }
            catch
            {
                try { return v.ToString() ?? string.Empty; }
                catch { return string.Empty; }
            }
        }

        private static JObject Properties(JObject args)
        {
            Document doc = RequireDoc();
            string nameFilter = (args.Value<string>("name_filter") ?? string.Empty).Trim();
            string catFilter = (args.Value<string>("category_filter") ?? string.Empty).Trim();
            string propFilter = (args.Value<string>("property_filter") ?? string.Empty).Trim();
            int limit = Math.Max(1, Math.Min(200, args.Value<int?>("limit") ?? 25));

            IEnumerable<ModelItem> source;
            if (!string.IsNullOrEmpty(nameFilter))
            {
                source = FindItemsFast(doc, nameFilter, catFilter, propFilter, string.Empty, limit);
            }
            else if (doc.CurrentSelection?.SelectedItems != null && doc.CurrentSelection.SelectedItems.Count > 0)
            {
                source = doc.CurrentSelection.SelectedItems.Cast<ModelItem>();
            }
            else
            {
                source = FindModelRootMatches(doc, string.Empty, limit);
            }

            var itemsArr = new JArray();
            foreach (ModelItem mi in source)
            {
                if (itemsArr.Count >= limit) break;
                var catsObj = new JObject();
                try
                {
                    foreach (PropertyCategory cat in mi.PropertyCategories)
                    {
                        if (!Matches(cat.DisplayName, catFilter)) continue;
                        var propsObj = new JObject();
                        foreach (DataProperty prop in cat.Properties)
                        {
                            try
                            {
                                if (!Matches(prop.DisplayName, propFilter)) continue;
                                string propKey = prop.DisplayName ?? prop.Name ?? string.Empty;
                                if (string.IsNullOrEmpty(propKey)) continue;
                                propsObj[propKey] = FormatVariantData(prop.Value);
                            }
                            catch (Exception ex)
                            {
                                string propKey = prop?.DisplayName ?? prop?.Name ?? "unknown";
                                propsObj[propKey] = "<error: " + ex.Message + ">";
                            }
                        }
                        if (propsObj.Count > 0)
                            catsObj[cat.DisplayName ?? cat.Name ?? ""] = propsObj;
                    }
                }
                catch
                {
                    // Continue with whatever categories were read for this item.
                }

                itemsArr.Add(new JObject
                {
                    ["display_name"] = mi.DisplayName ?? string.Empty,
                    ["class_display_name"] = mi.ClassDisplayName ?? string.Empty,
                    ["instance_guid"] = mi.InstanceGuid.ToString(),
                    ["categories"] = catsObj
                });
            }

            return new JObject
            {
                ["count"] = itemsArr.Count,
                ["items"] = itemsArr
            };
        }

        private static JObject Search(JObject args)
        {
            Document doc = RequireDoc();
            string nameContains = (args.Value<string>("name_contains") ?? string.Empty).Trim();
            string category = (args.Value<string>("category") ?? string.Empty).Trim();
            string property = (args.Value<string>("property") ?? string.Empty).Trim();
            string valueContains = (args.Value<string>("value_contains") ?? string.Empty).Trim();
            bool selectMatches = args.Value<bool?>("select_matches") == true;
            int limit = Math.Max(1, Math.Min(500, args.Value<int?>("limit") ?? 100));

            var hits = FindItemsFast(doc, nameContains, category, property, valueContains, limit);
            var matched = new ModelItemCollection();
            var rows = new JArray();

            foreach (ModelItem mi in hits)
            {
                matched.Add(mi);
                rows.Add(new JObject
                {
                    ["display_name"] = mi.DisplayName ?? string.Empty,
                    ["class_display_name"] = mi.ClassDisplayName ?? string.Empty,
                    ["instance_guid"] = mi.InstanceGuid.ToString(),
                    ["has_geometry"] = mi.HasGeometry
                });
            }

            if (selectMatches)
                doc.CurrentSelection.CopyFrom(matched);

            return new JObject
            {
                ["count"] = rows.Count,
                ["selected"] = selectMatches,
                ["items"] = rows
            };
        }

        private static Units ResolveTargetUnits(Document doc, string requested, out string outputUnitsName, out double scaleFactor)
        {
            Units docUnits = doc.Units;
            Units target = docUnits;
            string req = (requested ?? "document").Trim().ToLowerInvariant();
            switch (req)
            {
                case "meters":
                case "m":
                    target = Units.Meters;
                    break;
                case "millimeters":
                case "mm":
                    target = Units.Millimeters;
                    break;
                case "feet":
                case "ft":
                    target = Units.Feet;
                    break;
                default:
                    target = docUnits;
                    break;
            }
            outputUnitsName = target.ToString();
            scaleFactor = UnitConversion.ScaleFactor(docUnits, target);
            return target;
        }

        private static JObject SerializeBoundingBox(BoundingBox3D bb, double scale)
        {
            if (bb == null || bb.IsEmpty)
            {
                return new JObject { ["is_empty"] = true };
            }

            Point3D min = bb.Min;
            Point3D max = bb.Max;
            Point3D center = bb.Center;
            Vector3D size = bb.Size;

            return new JObject
            {
                ["is_empty"] = false,
                ["min"] = new JArray(Math.Round(min.X * scale, 4), Math.Round(min.Y * scale, 4), Math.Round(min.Z * scale, 4)),
                ["max"] = new JArray(Math.Round(max.X * scale, 4), Math.Round(max.Y * scale, 4), Math.Round(max.Z * scale, 4)),
                ["center"] = new JArray(Math.Round(center.X * scale, 4), Math.Round(center.Y * scale, 4), Math.Round(center.Z * scale, 4)),
                ["size"] = new JArray(Math.Round(size.X * scale, 4), Math.Round(size.Y * scale, 4), Math.Round(size.Z * scale, 4))
            };
        }

        private static JObject BoundingBox(JObject args)
        {
            Document doc = RequireDoc();
            string scope = (args.Value<string>("scope") ?? "auto").Trim().ToLowerInvariant();
            string nameFilter = (args.Value<string>("name_filter") ?? string.Empty).Trim();
            bool ignoreHidden = args.Value<bool?>("ignore_hidden") ?? true;
            string unitsReq = args.Value<string>("units") ?? "document";
            int limit = Math.Max(1, Math.Min(500, args.Value<int?>("limit") ?? 50));

            ResolveTargetUnits(doc, unitsReq, out string outputUnits, out double scale);
            double scaleToMeters = UnitConversion.ScaleFactor(doc.Units, Units.Meters);

            var entries = new JArray();
            double? ovMinX = null, ovMinY = null, ovMinZ = null;
            double? ovMaxX = null, ovMaxY = null, ovMaxZ = null;

            void Accumulate(BoundingBox3D bb)
            {
                if (bb == null || bb.IsEmpty) return;
                ovMinX = ovMinX.HasValue ? Math.Min(ovMinX.Value, bb.Min.X) : bb.Min.X;
                ovMinY = ovMinY.HasValue ? Math.Min(ovMinY.Value, bb.Min.Y) : bb.Min.Y;
                ovMinZ = ovMinZ.HasValue ? Math.Min(ovMinZ.Value, bb.Min.Z) : bb.Min.Z;
                ovMaxX = ovMaxX.HasValue ? Math.Max(ovMaxX.Value, bb.Max.X) : bb.Max.X;
                ovMaxY = ovMaxY.HasValue ? Math.Max(ovMaxY.Value, bb.Max.Y) : bb.Max.Y;
                ovMaxZ = ovMaxZ.HasValue ? Math.Max(ovMaxZ.Value, bb.Max.Z) : bb.Max.Z;
            }

            string effectiveScope = scope;
            if (effectiveScope == "auto")
            {
                if (!string.IsNullOrEmpty(nameFilter)) effectiveScope = "search";
                else if (doc.CurrentSelection?.SelectedItems != null && doc.CurrentSelection.SelectedItems.Count > 0) effectiveScope = "selection";
                else effectiveScope = "models";
            }

            if (effectiveScope == "models")
            {
                if (doc.Models != null)
                {
                    foreach (Model m in doc.Models)
                    {
                        if (entries.Count >= limit) break;
                        ModelItem root = m.RootItem;
                        if (root == null) continue;
                        if (!string.IsNullOrEmpty(nameFilter) &&
                            !Matches(root.DisplayName, nameFilter) &&
                            !Matches(m.FileName, nameFilter) &&
                            !Matches(m.SourceFileName, nameFilter))
                            continue;

                        try
                        {
                            BoundingBox3D bb = root.BoundingBox(ignoreHidden);
                            Accumulate(bb);
                            var row = SerializeBoundingBox(bb, scale);
                            row["display_name"] = root.DisplayName ?? string.Empty;
                            row["file_name"] = m.FileName ?? string.Empty;
                            row["source_file_name"] = m.SourceFileName ?? string.Empty;
                            row["model_units"] = m.Units.ToString();
                            entries.Add(row);
                        }
                        catch (Exception ex)
                        {
                            entries.Add(new JObject
                            {
                                ["display_name"] = root.DisplayName ?? string.Empty,
                                ["file_name"] = m.FileName ?? string.Empty,
                                ["is_empty"] = true,
                                ["error"] = ex.Message
                            });
                        }
                    }
                }
            }
            else
            {
                IEnumerable<ModelItem> items = effectiveScope == "selection" && doc.CurrentSelection?.SelectedItems != null
                    ? doc.CurrentSelection.SelectedItems.Cast<ModelItem>()
                    : FindItemsFast(doc, nameFilter, string.Empty, string.Empty, string.Empty, limit);

                foreach (ModelItem mi in items)
                {
                    if (entries.Count >= limit) break;
                    try
                    {
                        BoundingBox3D bb = mi.BoundingBox(ignoreHidden);
                        Accumulate(bb);
                        var row = SerializeBoundingBox(bb, scale);
                        row["display_name"] = mi.DisplayName ?? string.Empty;
                        row["class_display_name"] = mi.ClassDisplayName ?? string.Empty;
                        row["instance_guid"] = mi.InstanceGuid.ToString();
                        entries.Add(row);
                    }
                    catch (Exception ex)
                    {
                        entries.Add(new JObject
                        {
                            ["display_name"] = mi.DisplayName ?? string.Empty,
                            ["is_empty"] = true,
                            ["error"] = ex.Message
                        });
                    }
                }
            }

            JObject overall = ovMinX.HasValue
                ? new JObject
                {
                    ["is_empty"] = false,
                    ["min"] = new JArray(Math.Round(ovMinX.Value * scale, 4), Math.Round(ovMinY.Value * scale, 4), Math.Round(ovMinZ.Value * scale, 4)),
                    ["max"] = new JArray(Math.Round(ovMaxX.Value * scale, 4), Math.Round(ovMaxY.Value * scale, 4), Math.Round(ovMaxZ.Value * scale, 4)),
                    ["center"] = new JArray(
                        Math.Round(0.5 * (ovMinX.Value + ovMaxX.Value) * scale, 4),
                        Math.Round(0.5 * (ovMinY.Value + ovMaxY.Value) * scale, 4),
                        Math.Round(0.5 * (ovMinZ.Value + ovMaxZ.Value) * scale, 4)),
                    ["size"] = new JArray(
                        Math.Round((ovMaxX.Value - ovMinX.Value) * scale, 4),
                        Math.Round((ovMaxY.Value - ovMinY.Value) * scale, 4),
                        Math.Round((ovMaxZ.Value - ovMinZ.Value) * scale, 4))
                }
                : new JObject { ["is_empty"] = true };

            return new JObject
            {
                ["scope"] = effectiveScope,
                ["ignore_hidden"] = ignoreHidden,
                ["document_units"] = doc.Units.ToString(),
                ["output_units"] = outputUnits,
                ["scale_to_meters"] = Math.Round(scaleToMeters, 8),
                ["count"] = entries.Count,
                ["overall_bbox"] = overall,
                ["items"] = entries
            };
        }

        private static JObject ModelTransform(JObject args)
        {
            Document doc = RequireDoc();
            string nameFilter = (args.Value<string>("name_filter") ?? string.Empty).Trim();
            string unitsReq = args.Value<string>("units") ?? "document";

            ResolveTargetUnits(doc, unitsReq, out string outputUnits, out double scale);
            double scaleToMeters = UnitConversion.ScaleFactor(doc.Units, Units.Meters);

            var modelsArr = new JArray();
            if (doc.Models != null)
            {
                foreach (Model m in doc.Models)
                {
                    string rootName = m.RootItem?.DisplayName ?? string.Empty;
                    if (!string.IsNullOrEmpty(nameFilter) &&
                        !Matches(rootName, nameFilter) &&
                        !Matches(m.FileName, nameFilter) &&
                        !Matches(m.SourceFileName, nameFilter))
                        continue;

                    var entry = new JObject
                    {
                        ["file_name"] = m.FileName ?? string.Empty,
                        ["source_file_name"] = m.SourceFileName ?? string.Empty,
                        ["root_display_name"] = rootName,
                        ["model_units"] = m.Units.ToString(),
                        ["is_reflected"] = m.IsTransformReflected
                    };

                    try
                    {
                        Transform3D t = m.Transform;
                        entry["is_identity"] = t.IsIdentity();

                        Transform3DComponents comps = t.Factor();
                        Vector3D tr = comps.Translation;
                        Vector3D sc = comps.Scale;
                        Rotation3D rot = comps.Rotation;
                        EulerAngleResult euler = rot.ToEulerAngles();
                        AxisAndAngleResult aa = rot.ToAxisAndAngle();

                        const double RadToDeg = 180.0 / Math.PI;
                        entry["translation"] = new JArray(
                            Math.Round(tr.X * scale, 6),
                            Math.Round(tr.Y * scale, 6),
                            Math.Round(tr.Z * scale, 6));
                        entry["scale"] = new JArray(
                            Math.Round(sc.X, 6),
                            Math.Round(sc.Y, 6),
                            Math.Round(sc.Z, 6));
                        entry["rotation"] = new JObject
                        {
                            ["euler_deg"] = new JObject
                            {
                                ["x"] = Math.Round(euler.X * RadToDeg, 4),
                                ["y"] = Math.Round(euler.Y * RadToDeg, 4),
                                ["z"] = Math.Round(euler.Z * RadToDeg, 4)
                            },
                            ["axis_angle"] = new JObject
                            {
                                ["axis"] = new JArray(
                                    Math.Round(aa.Axis.X, 6),
                                    Math.Round(aa.Axis.Y, 6),
                                    Math.Round(aa.Axis.Z, 6)),
                                ["angle_deg"] = Math.Round(aa.Angle * RadToDeg, 4)
                            },
                            ["quaternion"] = new JArray(
                                Math.Round(rot.A, 6),
                                Math.Round(rot.B, 6),
                                Math.Round(rot.C, 6),
                                Math.Round(rot.D, 6))
                        };

                        if (m.HasUpVector)
                        {
                            UnitVector3D up = m.UpVector;
                            entry["up_vector"] = new JArray(Math.Round(up.X, 6), Math.Round(up.Y, 6), Math.Round(up.Z, 6));
                        }
                        if (m.HasNorthVector)
                        {
                            UnitVector3D north = m.NorthVector;
                            entry["north_vector"] = new JArray(Math.Round(north.X, 6), Math.Round(north.Y, 6), Math.Round(north.Z, 6));
                        }
                    }
                    catch (Exception ex)
                    {
                        entry["error"] = ex.Message;
                    }

                    modelsArr.Add(entry);
                }
            }

            return new JObject
            {
                ["document_units"] = doc.Units.ToString(),
                ["output_units"] = outputUnits,
                ["scale_to_meters"] = Math.Round(scaleToMeters, 8),
                ["model_count"] = modelsArr.Count,
                ["models"] = modelsArr
            };
        }

        private static List<ClashTest> EnumerateClashTests(DocumentClash clashDoc)
        {
            var result = new List<ClashTest>();
            if (clashDoc?.TestsData == null) return result;
            object testsData = clashDoc.TestsData;
            var testsProp = testsData.GetType().GetProperty("Tests")
                ?? testsData.GetType().GetProperty("TestsRoot");
            object raw = testsProp?.GetValue(testsData);
            if (raw is System.Collections.IEnumerable seq)
            {
                foreach (object item in seq)
                {
                    if (item is ClashTest ct) result.Add(ct);
                }
            }
            else if (raw is GroupItem grp)
            {
                foreach (SavedItem child in grp.Children)
                {
                    if (child is ClashTest ct) result.Add(ct);
                }
            }
            return result;
        }

        private static bool Matches(string text, string filter)
            => string.IsNullOrEmpty(filter) || (!string.IsNullOrEmpty(text) && text.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);

        private static string Csv(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            if (v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + v.Replace("\"", "\"\"") + "\"";
            return v;
        }

        private static string Sanitize(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "model";
            var sb = new StringBuilder();
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.ToString();
        }
    }
}
