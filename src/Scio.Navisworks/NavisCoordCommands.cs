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
    /*
     *    "Un ciclo semanal de coordinacion que tomaba 10 horas ahora corre en una receta." — SCIO DC
     */
    /// <summary>
    /// P1 Navisworks coordination tools:
    /// - T71: navis_sets (rule-based Search Sets)
    /// - T72: navis_appearance (color & transparency overrides by rule/parameter)
    /// - T73: navis_qa (empty models, out-of-bounds, missing required props, cross-model duplicates)
    /// - T74: navis_viewpoints_batch (create viewpoints from bboxes/models + batch PNG export)
    /// - T75: navis_clash_matrix (create & run Clash Detective tests from discipline x tolerance matrix)
    /// - T76: navis_clash_triage (group, assign, filter false positives, diff vs previous run)
    /// </summary>
    internal static class NavisCoordCommands
    {
        // --- T71: scio_navis_sets ---
        public static JObject Sets(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            var rules = args["rules"] as JArray ?? new JArray();
            bool byModel = (bool?)args["by_model"] ?? false;

            var created = new JArray();
            var updated = new JArray();
            var errors = new JArray();

            if (byModel)
            {
                for (int i = 0; i < doc.Models.Count; i++)
                {
                    string fn = Path.GetFileNameWithoutExtension(doc.Models[i].FileName ?? $"Model_{i + 1}");
                    var s = new Search();
                    s.Selection.SelectAll();
                    s.SearchConditions.Add(SearchCondition.HasPropertyByDisplayName("Item", "Source File").DisplayStringContains(fn));
                    UpsertSearchSet(doc, fn, s, created, updated);
                }
            }

            foreach (var r in rules.OfType<JObject>())
            {
                string name = ((string)r["name"] ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(name)) continue;
                try
                {
                    var s = BuildSearchFromRule(r);
                    UpsertSearchSet(doc, name, s, created, updated);
                }
                catch (Exception ex)
                {
                    errors.Add(new JObject { ["name"] = name, ["error"] = ex.Message });
                }
            }

            return new JObject
            {
                ["created_count"] = created.Count,
                ["updated_count"] = updated.Count,
                ["error_count"] = errors.Count,
                ["created"] = created,
                ["updated"] = updated,
                ["errors"] = errors
            };
        }

        private static void UpsertSearchSet(Document doc, string name, Search search, JArray created, JArray updated)
        {
            var newSet = new SelectionSet(search) { DisplayName = name };
            var root = doc.SelectionSets.RootItem;
            int existingIdx = -1;
            for (int i = 0; i < root.Children.Count; i++)
            {
                if (string.Equals(root.Children[i].DisplayName, name, StringComparison.OrdinalIgnoreCase))
                {
                    existingIdx = i;
                    break;
                }
            }
            if (existingIdx >= 0)
            {
                doc.SelectionSets.ReplaceWithCopy(root, existingIdx, newSet);
                updated.Add(name);
            }
            else
            {
                doc.SelectionSets.AddCopy(newSet);
                created.Add(name);
            }
        }

        private static Search BuildSearchFromRule(JObject r)
        {
            var s = new Search();
            s.Selection.SelectAll();

            string propCat = ((string)r["property_category"] ?? "Item").Trim();
            string propName = ((string)r["property_name"] ?? "Name").Trim();
            string val = ((string)r["value"] ?? string.Empty).Trim();
            string match = ((string)r["match"] ?? "contains").Trim().ToLowerInvariant();
            string modelContains = ((string)r["model_contains"] ?? string.Empty).Trim();

            if (!string.IsNullOrEmpty(modelContains))
            {
                s.SearchConditions.Add(SearchCondition.HasPropertyByDisplayName("Item", "Source File")
                    .DisplayStringContains(modelContains));
            }

            if (!string.IsNullOrEmpty(val))
            {
                var cond = SearchCondition.HasPropertyByDisplayName(propCat, propName);
                s.SearchConditions.Add(match == "equals"
                    ? cond.EqualValue(VariantData.FromDisplayString(val))
                    : cond.DisplayStringContains(val));
            }
            return s;
        }

        // --- T72: scio_navis_appearance ---
        public static JObject Appearance(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            bool reset = (bool?)args["reset"] ?? false;
            if (reset)
                doc.Models.ResetAllPermanentMaterials();

            var rules = args["rules"] as JArray ?? new JArray();
            var applied = new JArray();
            var errors = new JArray();

            foreach (var r in rules.OfType<JObject>())
            {
                string label = ((string)r["name"] ?? (string)r["set_name"] ?? (string)r["value"] ?? "rule").Trim();
                try
                {
                    ModelItemCollection items = ResolveItemsForRule(doc, r);
                    if (items.Count == 0)
                    {
                        applied.Add(new JObject { ["rule"] = label, ["matched"] = 0 });
                        continue;
                    }

                    string hex = ((string)r["color_hex"] ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(hex) && TryParseHexColor(hex, out var col))
                        doc.Models.OverridePermanentColor(items, col);

                    double? transp = (double?)r["transparency"];
                    if (transp.HasValue)
                        doc.Models.OverridePermanentTransparency(items, Math.Max(0.0, Math.Min(1.0, transp.Value)));

                    applied.Add(new JObject
                    {
                        ["rule"] = label,
                        ["matched"] = items.Count,
                        ["color_hex"] = hex,
                        ["transparency"] = transp
                    });
                }
                catch (Exception ex)
                {
                    errors.Add(new JObject { ["rule"] = label, ["error"] = ex.Message });
                }
            }

            return new JObject
            {
                ["reset"] = reset,
                ["rules_applied"] = applied.Count,
                ["error_count"] = errors.Count,
                ["applied"] = applied,
                ["errors"] = errors
            };
        }

        private static ModelItemCollection ResolveItemsForRule(Document doc, JObject r)
        {
            string setName = ((string)r["set_name"] ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(setName))
            {
                var foundSet = FindSelectionSetByName(doc.SelectionSets.RootItem, setName);
                if (foundSet != null)
                {
                    if (foundSet.HasSearch) return foundSet.Search.FindAll(doc, false);
                    if (foundSet.HasExplicitModelItems) return foundSet.ExplicitModelItems;
                }
            }

            var s = BuildSearchFromRule(r);
            return s.FindAll(doc, false);
        }

        private static SelectionSet FindSelectionSetByName(GroupItem group, string name)
        {
            foreach (SavedItem item in group.Children)
            {
                if (item is SelectionSet ss && string.Equals(ss.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                    return ss;
                if (item is GroupItem g)
                {
                    var inner = FindSelectionSetByName(g, name);
                    if (inner != null) return inner;
                }
            }
            return null;
        }

        private static bool TryParseHexColor(string hex, out Autodesk.Navisworks.Api.Color color)
        {
            color = Autodesk.Navisworks.Api.Color.Red;
            string h = hex.TrimStart('#');
            if (h.Length != 6) return false;
            if (!int.TryParse(h.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r)) return false;
            if (!int.TryParse(h.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g)) return false;
            if (!int.TryParse(h.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b)) return false;
            color = Autodesk.Navisworks.Api.Color.FromByteRGB((byte)r, (byte)g, (byte)b);
            return true;
        }

        // --- T73: scio_navis_qa ---
        public static JObject QaAudit(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            double toMeters = GetScaleToMeters(doc.Units);
            double dupTolM = Math.Max(0.002, (double?)args["duplicate_tol_m"] ?? 0.01);
            // T84: max_items=0 scans all items; otherwise report partial=true and coverage_pct
            int rawMax = (int?)args["max_items"] ?? 20000;
            int maxItemsScan = rawMax <= 0 ? int.MaxValue : Math.Max(500, rawMax);
            int totalGeomItems = 0;

            bool hasProjBb = false;
            double pMinX = 0, pMinY = 0, pMinZ = 0, pMaxX = 0, pMaxY = 0, pMaxZ = 0;
            if (args["project_bbox_m"] is JArray bbArr && bbArr.Count >= 6)
            {
                hasProjBb = true;
                pMinX = Math.Min((double)bbArr[0], (double)bbArr[3]); pMaxX = Math.Max((double)bbArr[0], (double)bbArr[3]);
                pMinY = Math.Min((double)bbArr[1], (double)bbArr[4]); pMaxY = Math.Max((double)bbArr[1], (double)bbArr[4]);
                pMinZ = Math.Min((double)bbArr[2], (double)bbArr[5]); pMaxZ = Math.Max((double)bbArr[2], (double)bbArr[5]);
            }

            var reqProps = new List<(string Cat, string Name)>();
            if (args["required_properties"] is JArray rpArr)
            {
                foreach (var r in rpArr.OfType<JObject>())
                {
                    string c = ((string)r["category"] ?? "Element").Trim();
                    string n = ((string)r["name"] ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(n)) reqProps.Add((c, n));
                }
            }

            var emptyModels = new JArray();
            var outOfBounds = new JArray();
            var missingPropCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var crossModelDups = new JArray();
            int scanned = 0, oobCount = 0, dupCount = 0;

            var grid = new Dictionary<(int, int, int), List<(string Model, string Name, double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)>>();
            double cellM = Math.Max(0.5, dupTolM * 50.0);

            for (int mi = 0; mi < doc.Models.Count; mi++)
            {
                Model m = doc.Models[mi];
                string mName = Path.GetFileName(m.FileName ?? $"Model_{mi + 1}");
                var allLeaves = m.RootItem != null ? m.RootItem.DescendantsAndSelf.Where(x => x.HasGeometry).ToList() : new List<ModelItem>();
                totalGeomItems += allLeaves.Count;
                var leaves = allLeaves;
                if (leaves.Count == 0)
                {
                    emptyModels.Add(mName);
                    continue;
                }

                foreach (var item in leaves)
                {
                    NavisCancellation.ThrowIfCancelled();
                    if (scanned >= maxItemsScan) break;
                    scanned++;

                    var bb = item.BoundingBox();
                    if (bb != null && !bb.IsEmpty)
                    {
                        double x0 = bb.Min.X * toMeters, y0 = bb.Min.Y * toMeters, z0 = bb.Min.Z * toMeters;
                        double x1 = bb.Max.X * toMeters, y1 = bb.Max.Y * toMeters, z1 = bb.Max.Z * toMeters;

                        if (hasProjBb && (x1 < pMinX || x0 > pMaxX || y1 < pMinY || y0 > pMaxY || z1 < pMinZ || z0 > pMaxZ))
                        {
                            oobCount++;
                            if (outOfBounds.Count < 30)
                                outOfBounds.Add(new JObject { ["model"] = mName, ["item"] = item.DisplayName ?? string.Empty, ["cx_m"] = Math.Round(0.5 * (x0 + x1), 2), ["cy_m"] = Math.Round(0.5 * (y0 + y1), 2), ["cz_m"] = Math.Round(0.5 * (z0 + z1), 2) });
                        }

                        // Cross-model geometric duplicate check
                        var key = ((int)Math.Floor(0.5 * (x0 + x1) / cellM), (int)Math.Floor(0.5 * (y0 + y1) / cellM), (int)Math.Floor(0.5 * (z0 + z1) / cellM));
                        if (!grid.TryGetValue(key, out var bucket))
                            grid[key] = bucket = new List<(string, string, double, double, double, double, double, double)>();

                        foreach (var prev in bucket)
                        {
                            if (!string.Equals(prev.Model, mName, StringComparison.OrdinalIgnoreCase) &&
                                Math.Abs(prev.MinX - x0) <= dupTolM && Math.Abs(prev.MinY - y0) <= dupTolM && Math.Abs(prev.MinZ - z0) <= dupTolM &&
                                Math.Abs(prev.MaxX - x1) <= dupTolM && Math.Abs(prev.MaxY - y1) <= dupTolM && Math.Abs(prev.MaxZ - z1) <= dupTolM)
                            {
                                dupCount++;
                                if (crossModelDups.Count < 50)
                                    crossModelDups.Add(new JObject { ["model_a"] = prev.Model, ["model_b"] = mName, ["item"] = item.DisplayName ?? string.Empty });
                                break;
                            }
                        }
                        bucket.Add((mName, item.DisplayName ?? string.Empty, x0, y0, z0, x1, y1, z1));
                    }

                    foreach (var (cat, pname) in reqProps)
                    {
                        var prop = item.PropertyCategories.FindPropertyByDisplayName(cat, pname);
                        bool empty = prop == null || string.IsNullOrWhiteSpace(prop.Value?.ToDisplayString());
                        if (empty)
                        {
                            string k = $"{cat}.{pname}";
                            missingPropCounts[k] = missingPropCounts.TryGetValue(k, out int c) ? c + 1 : 1;
                        }
                    }
                }
            }

            double coveragePct = totalGeomItems > 0 ? Math.Round(100.0 * scanned / totalGeomItems, 1) : 100.0;
            return new JObject
            {
                ["model_count"] = doc.Models.Count,
                ["total_geometry_items"] = totalGeomItems,
                ["items_scanned"] = scanned,
                ["partial"] = scanned < totalGeomItems,
                ["coverage_pct"] = coveragePct,
                ["empty_models"] = emptyModels,
                ["out_of_bounds_count"] = oobCount,
                ["out_of_bounds_sample"] = outOfBounds,
                ["cross_model_duplicates_count"] = dupCount,
                ["cross_model_duplicates_sample"] = crossModelDups,
                ["missing_required_properties"] = JObject.FromObject(missingPropCounts)
            };
        }

        // --- T74: scio_navis_viewpoints batch create + PNG export ---
        public static JObject ViewpointsBatch(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            double fromMeters = 1.0 / GetScaleToMeters(doc.Units);
            bool byModel = (bool?)args["by_model"] ?? false;
            bool exportPng = (bool?)args["export_png"] ?? false;
            int width = Math.Max(320, Math.Min(3840, (int?)args["width"] ?? 1280));
            int height = Math.Max(240, Math.Min(2160, (int?)args["height"] ?? 720));
            string outDir = ((string)args["output_dir"] ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scio", "salidas", "navis_views")).Trim();
            if (exportPng) Directory.CreateDirectory(outDir);

            var specs = new List<(string Name, BoundingBox3D Box)>();
            if (byModel)
            {
                for (int i = 0; i < doc.Models.Count; i++)
                {
                    var bb = doc.Models[i].RootItem?.BoundingBox();
                    if (bb != null && !bb.IsEmpty)
                        specs.Add((Path.GetFileNameWithoutExtension(doc.Models[i].FileName ?? $"Model_{i + 1}"), bb));
                }
            }
            if (args["boxes"] is JArray bArr)
            {
                foreach (var b in bArr.OfType<JObject>())
                {
                    string name = ((string)b["name"] ?? "View").Trim();
                    var minA = b["bbox_min_m"] as JArray;
                    var maxA = b["bbox_max_m"] as JArray;
                    if (minA != null && maxA != null && minA.Count >= 3 && maxA.Count >= 3)
                    {
                        var bb = new BoundingBox3D(
                            new Point3D((double)minA[0] * fromMeters, (double)minA[1] * fromMeters, (double)minA[2] * fromMeters),
                            new Point3D((double)maxA[0] * fromMeters, (double)maxA[1] * fromMeters, (double)maxA[2] * fromMeters));
                        specs.Add((name, bb));
                    }
                }
            }

            var created = new JArray();
            var exported = new JArray();

            foreach (var (name, bb) in specs)
            {
                Point3D center = bb.Center;
                double diag = Math.Max(1.0, bb.Size.Length);
                Point3D eye = new Point3D(center.X + diag * 0.8, center.Y - diag * 0.8, center.Z + diag * 0.6);

                var vp = doc.CurrentViewpoint.CreateCopy();
                vp.Position = eye;
                vp.PointAt(center);
                doc.CurrentViewpoint.CopyFrom(vp);

                var saved = new SavedViewpoint(vp) { DisplayName = name };
                doc.SavedViewpoints.AddCopy(saved);
                created.Add(name);

                if (exportPng)
                {
                    string safe = Sanitize(name) + ".png";
                    string pngPath = Path.Combine(outDir, safe);
                    try
                    {
                        using (Bitmap bmp = doc.ActiveView.GenerateImage(ImageGenerationStyle.Scene, width, height, false))
                        {
                            bmp.Save(pngPath, ImageFormat.Png);
                        }
                        exported.Add(pngPath);
                    }
                    catch { }
                }
            }

            return new JObject
            {
                ["created_count"] = created.Count,
                ["exported_png_count"] = exported.Count,
                ["output_dir"] = exportPng ? outDir : string.Empty,
                ["created"] = created,
                ["exported_pngs"] = exported
            };
        }

        // --- T75: scio_navis_clash_matrix ---
        public static JObject ClashMatrix(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            DocumentClash clashDoc = doc.GetClash();
            if (clashDoc == null)
                throw new InvalidOperationException("Clash Detective API is not available (requires Navisworks Manage).");

            var matrix = args["matrix"] as JArray;
            if (matrix == null || matrix.Count == 0)
                throw new ArgumentException("Provide a non-empty 'matrix' array: [{ name?, set_a, set_b, tolerance_mm?, clash_type? }].");

            bool runTests = (bool?)args["run"] ?? true;
            double fromMeters = 1.0 / GetScaleToMeters(doc.Units);
            var summary = new JArray();
            var errors = new JArray();

            foreach (var row in matrix.OfType<JObject>())
            {
                NavisCancellation.ThrowIfCancelled();
                string setA = ((string)row["set_a"] ?? string.Empty).Trim();
                string setB = ((string)row["set_b"] ?? string.Empty).Trim();
                string testName = ((string)row["name"] ?? $"{setA} vs {setB}").Trim();
                double tolMm = Math.Max(0.0, (double?)row["tolerance_mm"] ?? 10.0);
                string cType = ((string)row["clash_type"] ?? "hard").Trim().ToLowerInvariant();

                try
                {
                    var itemsA = ResolveSetOrModelItems(doc, setA);
                    var itemsB = ResolveSetOrModelItems(doc, setB);
                    if (itemsA.Count == 0 || itemsB.Count == 0)
                    {
                        errors.Add(new JObject { ["test"] = testName, ["error"] = $"Empty selection (A={itemsA.Count}, B={itemsB.Count})." });
                        continue;
                    }

                    var test = new ClashTest
                    {
                        DisplayName = testName,
                        TestType = cType == "clearance" ? ClashTestType.Clearance : (cType == "duplicate" ? ClashTestType.Duplicate : ClashTestType.Hard),
                        Tolerance = (tolMm / 1000.0) * fromMeters
                    };
                    test.SelectionA.Selection.CopyFrom(itemsA);
                    test.SelectionB.Selection.CopyFrom(itemsB);

                    // Multi-year compat (Navisworks 2025, 2026, 2027)
                    AddOrReplaceClashTestCompat(clashDoc, testName, test);

                    ClashTest liveTest = NavisClashCommands.EnumerateClashTests(clashDoc)
                        .First(t => string.Equals(t.DisplayName, testName, StringComparison.OrdinalIgnoreCase));

                    if (runTests)
                        clashDoc.TestsData.TestsRunTest(liveTest);

                    int total = 0, newC = 0, activeC = 0, resolvedC = 0;
                    foreach (var cr in liveTest.Children.OfType<ClashResult>())
                    {
                        total++;
                        if (cr.Status == ClashResultStatus.New) newC++;
                        else if (cr.Status == ClashResultStatus.Active) activeC++;
                        else if (cr.Status == ClashResultStatus.Resolved) resolvedC++;
                    }

                    summary.Add(new JObject
                    {
                        ["test"] = testName,
                        ["set_a"] = setA,
                        ["set_b"] = setB,
                        ["tolerance_mm"] = tolMm,
                        ["total"] = total,
                        ["new"] = newC,
                        ["active"] = activeC,
                        ["resolved"] = resolvedC
                    });
                }
                catch (Exception ex)
                {
                    errors.Add(new JObject { ["test"] = testName, ["error"] = ex.Message });
                }
            }

            return new JObject
            {
                ["tests_processed"] = summary.Count,
                ["error_count"] = errors.Count,
                ["summary"] = summary,
                ["errors"] = errors
            };
        }

        // --- T76: scio_navis_clash_triage ---
        public static JObject ClashTriage(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            DocumentClash clashDoc = doc.GetClash();
            if (clashDoc == null)
                throw new InvalidOperationException("Clash Detective API is not available.");

            string testFilter = ((string)args["test_name"] ?? string.Empty).Trim();
            var testNamesSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (args["test_names"] is JArray tnArr)
                foreach (var tn in tnArr) { string s = (tn?.ToString() ?? string.Empty).Trim(); if (!string.IsNullOrEmpty(s)) testNamesSet.Add(s); }
            bool ignoreSameModel = (bool?)args["ignore_same_model"] ?? true;
            var assignees = args["assignees_by_discipline"] as JObject ?? new JObject();
            double toMeters = GetScaleToMeters(doc.Units);

            var rows = new List<JObject>();
            var byTest = new JObject();
            int totalRaw = 0, filteredFalsePos = 0;

            foreach (ClashTest t in NavisClashCommands.EnumerateClashTests(clashDoc))
            {
                if (testNamesSet.Count > 0 && !testNamesSet.Contains(t.DisplayName ?? string.Empty))
                    continue;
                if (testNamesSet.Count == 0 && !string.IsNullOrEmpty(testFilter) && t.DisplayName.IndexOf(testFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                int tValid = 0, tNew = 0, tActive = 0, tResolved = 0;
                foreach (ClashResult cr in t.Children.OfType<ClashResult>())
                {
                    NavisCancellation.ThrowIfCancelled();
                    totalRaw++;
                    string modelA = cr.CompositeItem1?.AncestorsAndSelf.LastOrDefault(x => x.Model != null)?.DisplayName ?? string.Empty;
                    string modelB = cr.CompositeItem2?.AncestorsAndSelf.LastOrDefault(x => x.Model != null)?.DisplayName ?? string.Empty;

                    if (ignoreSameModel && !string.IsNullOrEmpty(modelA) && string.Equals(modelA, modelB, StringComparison.OrdinalIgnoreCase))
                    {
                        filteredFalsePos++;
                        continue;
                    }

                    tValid++;
                    if (cr.Status == ClashResultStatus.New) tNew++;
                    else if (cr.Status == ClashResultStatus.Active) tActive++;
                    else if (cr.Status == ClashResultStatus.Resolved) tResolved++;

                    string assignee = cr.AssignedTo?.ToString() ?? string.Empty;
                    if (string.IsNullOrEmpty(assignee))
                    {
                        foreach (var prop in assignees.Properties())
                        {
                            if (t.DisplayName.IndexOf(prop.Name, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                modelA.IndexOf(prop.Name, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                assignee = prop.Value?.ToString() ?? string.Empty;
                                break;
                            }
                        }
                    }

                    var pt = cr.Center;
                    rows.Add(new JObject
                    {
                        ["test"] = t.DisplayName,
                        ["clash"] = cr.DisplayName ?? string.Empty,
                        ["status"] = cr.Status.ToString(),
                        ["distance_mm"] = Math.Round(cr.Distance * toMeters * 1000.0, 1),
                        ["model_a"] = modelA,
                        ["model_b"] = modelB,
                        ["item_a"] = cr.CompositeItem1?.DisplayName ?? string.Empty,
                        ["item_b"] = cr.CompositeItem2?.DisplayName ?? string.Empty,
                        ["assignee"] = assignee,
                        ["x_m"] = Math.Round(pt.X * toMeters, 2),
                        ["y_m"] = Math.Round(pt.Y * toMeters, 2),
                        ["z_m"] = Math.Round(pt.Z * toMeters, 2)
                    });
                }

                byTest[t.DisplayName] = new JObject
                {
                    ["valid"] = tValid,
                    ["new"] = tNew,
                    ["active"] = tActive,
                    ["resolved"] = tResolved
                };
            }

            string outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scio", "salidas", "navis_triage");
            Directory.CreateDirectory(outDir);
            // T86: Include test name + millisecond timestamp so rapid sequential runs never overwrite each other
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            string tag = !string.IsNullOrEmpty(testFilter) ? Sanitize(testFilter) : (testNamesSet.Count == 1 ? Sanitize(testNamesSet.First()) : "all");
            string csvPath = Path.Combine(outDir, $"clash_triage_{tag}_{stamp}.csv");
            var sb = new StringBuilder();
            sb.AppendLine("test,clash,status,distance_mm,model_a,model_b,item_a,item_b,assignee,x_m,y_m,z_m");
            foreach (var r in rows)
            {
                sb.AppendLine(string.Join(",",
                    Csv((string)r["test"]), Csv((string)r["clash"]), Csv((string)r["status"]),
                    ((double)r["distance_mm"]).ToString("0.#", CultureInfo.InvariantCulture),
                    Csv((string)r["model_a"]), Csv((string)r["model_b"]),
                    Csv((string)r["item_a"]), Csv((string)r["item_b"]),
                    Csv((string)r["assignee"]),
                    ((double)r["x_m"]).ToString("0.##", CultureInfo.InvariantCulture),
                    ((double)r["y_m"]).ToString("0.##", CultureInfo.InvariantCulture),
                    ((double)r["z_m"]).ToString("0.##", CultureInfo.InvariantCulture)));
            }
            File.WriteAllText(csvPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            return new JObject
            {
                ["total_raw"] = totalRaw,
                ["filtered_false_positives"] = filteredFalsePos,
                ["valid_clashes"] = rows.Count,
                ["by_test"] = byTest,
                ["csv_path"] = csvPath,
                ["top_clashes"] = new JArray(rows.Take(40))
            };
        }

        private static void AddOrReplaceClashTestCompat(DocumentClash clashDoc, string testName, ClashTest test)
        {
            var td = clashDoc.TestsData;
            var tdType = td.GetType();
            var existing = NavisClashCommands.EnumerateClashTests(clashDoc);
            int idx = existing.FindIndex(t => string.Equals(t.DisplayName, testName, StringComparison.OrdinalIgnoreCase));

            // 2025/2026 overloads: TestsReplaceWithCopy(int, SavedItem) & TestsAddCopy(SavedItem)
            if (idx >= 0)
            {
                var mRep2 = tdType.GetMethod("TestsReplaceWithCopy", new[] { typeof(int), typeof(SavedItem) });
                if (mRep2 != null) { mRep2.Invoke(td, new object[] { idx, test }); return; }
                var mRep3 = tdType.GetMethod("TestsReplaceWithCopy", new[] { typeof(GroupItem), typeof(int), typeof(SavedItem) });
                var root = tdType.GetProperty("TestsRoot")?.GetValue(td) as GroupItem;
                if (mRep3 != null && root != null) { mRep3.Invoke(td, new object[] { root, idx, test }); return; }
            }
            var mAdd1 = tdType.GetMethod("TestsAddCopy", new[] { typeof(SavedItem) });
            if (mAdd1 != null) { mAdd1.Invoke(td, new object[] { test }); return; }
            var mAdd2 = tdType.GetMethod("TestsAddCopy", new[] { typeof(GroupItem), typeof(SavedItem) });
            var rootAdd = tdType.GetProperty("TestsRoot")?.GetValue(td) as GroupItem;
            if (mAdd2 != null && rootAdd != null) { mAdd2.Invoke(td, new object[] { rootAdd, test }); return; }
            throw new MissingMethodException("Could not invoke DocumentClashTests.TestsAddCopy on this Navisworks version.");
        }

        private static ModelItemCollection ResolveSetOrModelItems(Document doc, string name)
        {
            var ss = FindSelectionSetByName(doc.SelectionSets.RootItem, name);
            if (ss != null)
            {
                if (ss.HasSearch) return ss.Search.FindAll(doc, false);
                if (ss.HasExplicitModelItems) return ss.ExplicitModelItems;
            }
            var s = new Search();
            s.Selection.SelectAll();
            s.SearchConditions.Add(SearchCondition.HasPropertyByDisplayName("Item", "Source File").DisplayStringContains(name));
            return s.FindAll(doc, false);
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

        private static string Sanitize(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s.Trim();
        }

        private static string Csv(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            if (v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0) return "\"" + v.Replace("\"", "\"\"") + "\"";
            return v;
        }
    }
}
