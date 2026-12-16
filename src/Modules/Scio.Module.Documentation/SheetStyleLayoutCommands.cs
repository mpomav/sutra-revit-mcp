using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Documentation
{
    internal static class SheetStyleRevitHelper
    {
        public static (FamilyInstance? Instance, SheetBoxMm? BoxMm, string FamilyName, string TypeName) InspectTitleblock(Document doc, ViewSheet sheet)
        {
            var tb = new FilteredElementCollector(doc, sheet.Id)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .FirstOrDefault();

            if (tb == null)
                return (null, null, string.Empty, string.Empty);

            string famName = tb.Symbol?.FamilyName ?? string.Empty;
            string typeName = tb.Symbol?.Name ?? tb.Name ?? string.Empty;
            var bb = tb.get_BoundingBox(sheet);
            if (bb == null)
                return (tb, null, famName, typeName);

            var box = new SheetBoxMm
            {
                MinX = Math.Round(UnitKit.FeetToMm(bb.Min.X), 2),
                MinY = Math.Round(UnitKit.FeetToMm(bb.Min.Y), 2),
                MaxX = Math.Round(UnitKit.FeetToMm(bb.Max.X), 2),
                MaxY = Math.Round(UnitKit.FeetToMm(bb.Max.Y), 2)
            };
            return (tb, box, famName, typeName);
        }

        public static List<string> ExtractEditableSheetParamNames(ViewSheet sheet)
        {
            var names = new List<string>();
            foreach (Parameter p in sheet.Parameters)
            {
                if (p == null || p.IsReadOnly || p.StorageType != StorageType.String) continue;
                string name = p.Definition?.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (string.Equals(name, "Sheet Number", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "Sheet Name", StringComparison.OrdinalIgnoreCase))
                    continue;
                string val = p.AsString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(val))
                    names.Add(name);
            }
            return names;
        }

        public static FamilySymbol? ResolveTitleblockSymbol(Document doc, string? filter)
        {
            var symbols = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .ToList();

            if (symbols.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(filter)) return symbols[0];

            string f = filter!.Trim();
            return symbols.FirstOrDefault(s =>
                       string.Equals($"{s.FamilyName}: {s.Name}", f, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(s.Name, f, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(s.FamilyName, f, StringComparison.OrdinalIgnoreCase))
                   ?? symbols.FirstOrDefault(s =>
                       s.Name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 ||
                       s.FamilyName.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public static View? ResolveViewTemplate(Document doc, string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string target = name!.Trim();
            var templates = new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .Where(v => v.IsTemplate)
                .ToList();

            return templates.FirstOrDefault(v => string.Equals(v.Name, target, StringComparison.OrdinalIgnoreCase))
                   ?? templates.FirstOrDefault(v => v.Name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public static ElementType? ResolveViewportType(Document doc, string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string target = name!.Trim();
            var types = new FilteredElementCollector(doc)
                .OfClass(typeof(ElementType))
                .Cast<ElementType>()
                .Where(t => string.Equals(t.FamilyName, "Viewport", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(t.FamilyName, "Ventana gráfica", StringComparison.OrdinalIgnoreCase))
                .ToList();

            return types.FirstOrDefault(t => string.Equals(t.Name, target, StringComparison.OrdinalIgnoreCase))
                   ?? types.FirstOrDefault(t => t.Name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public static double Median(IReadOnlyList<double> values, double fallback = 0.0)
        {
            if (values == null || values.Count == 0) return fallback;
            var sorted = values.OrderBy(v => v).ToList();
            int mid = sorted.Count / 2;
            return sorted.Count % 2 == 1
                ? sorted[mid]
                : (sorted[mid - 1] + sorted[mid]) * 0.5;
        }
    }

    [ScioTool("scio_extract_sheet_style", "documentation", "Extract a reusable sheet-style profile JSON from existing reference sheets (titleblock bbox, normalized viewport/schedule slots, view templates, viewport types, scales, and archetypes).", ReadOnly = true)]
    public sealed class ExtractSheetStyleCommand : IRevitCommand
    {
        [ScioParam("sheet_ids", "Optional list of specific ViewSheet IDs to sample. When omitted, samples sheets across detected archetypes.")]
        public List<long>? SheetIds { get; set; }

        [ScioParam("sheet_number_prefix", "Optional prefix filter for SheetNumber (e.g. 'ARQ-').")]
        public string SheetNumberPrefix { get; set; } = string.Empty;

        [ScioParam("max_sheets", "Maximum sheets to inspect (default 40, max 300).")]
        public int MaxSheets { get; set; } = 40;

        [ScioParam("include_per_sheet", "Include detailed per-sheet breakdown in output (default false to save tokens).")]
        public bool IncludePerSheet { get; set; } = false;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(ExtractSheetStyleCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            int maxSheets = Math.Max(1, Math.Min(300, request.Arguments.Value<int?>("max_sheets") ?? 40));
            string prefix = (request.Arguments.Value<string>("sheet_number_prefix") ?? string.Empty).Trim();
            bool includePerSheet = request.Arguments.Value<bool?>("include_per_sheet") ?? false;

            var sheets = new List<ViewSheet>();
            if (request.Arguments["sheet_ids"] is JArray idArr && idArr.Count > 0)
            {
                foreach (var tok in idArr)
                {
                    if (RevitElementKit.ResolveElement(doc, tok) is ViewSheet vs)
                        sheets.Add(vs);
                }
            }
            else
            {
                var allSheets = new FilteredElementCollector(doc)
                    .OfClass(typeof(ViewSheet))
                    .Cast<ViewSheet>()
                    .Where(s => !s.IsPlaceholder)
                    .Where(s => string.IsNullOrEmpty(prefix) || s.SheetNumber.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // Stratified sampling across sheet-type tokens so every archetype is represented
                var grouped = allSheets
                    .GroupBy(s => SheetStyleLayoutKit.ExtractSheetTypeToken(s.SheetNumber))
                    .OrderByDescending(g => g.Count())
                    .ToList();

                int perGroup = Math.Max(1, maxSheets / Math.Max(1, grouped.Count));
                foreach (var g in grouped)
                {
                    var arr = g.ToList();
                    int step = Math.Max(1, arr.Count / Math.Max(1, perGroup));
                    for (int i = 0; i < arr.Count && sheets.Count < maxSheets; i += step)
                    {
                        sheets.Add(arr[i]);
                    }
                }
            }

            if (sheets.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_sheets_found", "No matching ViewSheets found to extract a sheet style.");

            var tbCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var tbWidths = new List<double>();
            var tbHeights = new List<double>();
            var marginLefts = new List<double>();
            var marginRights = new List<double>();
            var marginTops = new List<double>();
            var marginBottoms = new List<double>();
            var customParamCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var archetypeBuckets = new Dictionary<string, List<JObject>>(StringComparer.OrdinalIgnoreCase);
            var perSheetArr = new JArray();

            foreach (var sheet in sheets)
            {
                var (_, tbBox, tbFam, tbType) = SheetStyleRevitHelper.InspectTitleblock(doc, sheet);
                string tbKey = string.IsNullOrWhiteSpace(tbFam) ? tbType : $"{tbFam}: {tbType}";
                if (!string.IsNullOrWhiteSpace(tbKey))
                    tbCounts[tbKey] = tbCounts.TryGetValue(tbKey, out int c) ? c + 1 : 1;

                if (tbBox != null && tbBox.Width > 10 && tbBox.Height > 10)
                {
                    tbWidths.Add(tbBox.Width);
                    tbHeights.Add(tbBox.Height);
                }

                foreach (string pName in SheetStyleRevitHelper.ExtractEditableSheetParamNames(sheet))
                    customParamCounts[pName] = customParamCounts.TryGetValue(pName, out int pc) ? pc + 1 : 1;

                var vpObjs = new List<JObject>();
                var vpAreas = new List<double>();
                foreach (var vpId in sheet.GetAllViewports())
                {
                    if (!(doc.GetElement(vpId) is Viewport vp)) continue;
                    var view = doc.GetElement(vp.ViewId) as View;
                    var c = vp.GetBoxCenter();
                    var o = vp.GetBoxOutline();
                    double cx = Math.Round(UnitKit.FeetToMm(c.X), 1);
                    double cy = Math.Round(UnitKit.FeetToMm(c.Y), 1);
                    double w = Math.Round(UnitKit.FeetToMm(o.MaximumPoint.X - o.MinimumPoint.X), 1);
                    double h = Math.Round(UnitKit.FeetToMm(o.MaximumPoint.Y - o.MinimumPoint.Y), 1);
                    vpAreas.Add(w * h);

                    string vtName = string.Empty;
                    if (view != null && view.ViewTemplateId != null && view.ViewTemplateId != ElementId.InvalidElementId)
                        vtName = doc.GetElement(view.ViewTemplateId)?.Name ?? string.Empty;

                    string vpTypeName = doc.GetElement(vp.GetTypeId())?.Name ?? string.Empty;
                    var vpObj = new JObject
                    {
                        ["view_type"] = view?.ViewType.ToString() ?? string.Empty,
                        ["scale"] = view?.Scale ?? 0,
                        ["view_template"] = vtName,
                        ["viewport_type"] = vpTypeName,
                        ["width_mm"] = w,
                        ["height_mm"] = h
                    };

                    if (tbBox != null && tbBox.Width > 10 && tbBox.Height > 10)
                    {
                        var norm = SheetStyleLayoutKit.ToNormalizedSlot(tbBox, cx, cy, w, h);
                        vpObj["rel_center"] = new JArray(norm.RelCenterX, norm.RelCenterY);
                        vpObj["rel_size"] = new JArray(norm.RelWidth, norm.RelHeight);

                        double minX = UnitKit.FeetToMm(o.MinimumPoint.X);
                        double maxX = UnitKit.FeetToMm(o.MaximumPoint.X);
                        double minY = UnitKit.FeetToMm(o.MinimumPoint.Y);
                        double maxY = UnitKit.FeetToMm(o.MaximumPoint.Y);

                        if (minX >= tbBox.MinX - 5 && maxX <= tbBox.MaxX + 5 && minY >= tbBox.MinY - 5 && maxY <= tbBox.MaxY + 5)
                        {
                            marginLefts.Add(Math.Max(0, minX - tbBox.MinX));
                            marginRights.Add(Math.Max(0, tbBox.MaxX - maxX));
                            marginBottoms.Add(Math.Max(0, minY - tbBox.MinY));
                            marginTops.Add(Math.Max(0, tbBox.MaxY - maxY));
                        }
                    }

                    vpObjs.Add(vpObj);
                }

                var schedInstances = new FilteredElementCollector(doc, sheet.Id)
                    .OfClass(typeof(ScheduleSheetInstance))
                    .Cast<ScheduleSheetInstance>()
                    .Where(s => !s.IsTitleblockRevisionSchedule)
                    .ToList();

                string composition = SheetStyleLayoutKit.ClassifyComposition(vpObjs.Count, schedInstances.Count, vpAreas);
                string token = SheetStyleLayoutKit.ExtractSheetTypeToken(sheet.SheetNumber);
                string archKey = $"{token}:{composition}";

                var sheetRecord = new JObject
                {
                    ["sheet_id"] = IdCompat.ToInt64(sheet.Id),
                    ["sheet_number"] = sheet.SheetNumber,
                    ["sheet_name"] = sheet.Name,
                    ["titleblock"] = tbKey,
                    ["titleblock_origin_mm"] = tbBox != null ? new JArray(tbBox.MinX, tbBox.MinY) : null,
                    ["titleblock_size_mm"] = tbBox != null ? new JArray(Math.Round(tbBox.Width, 1), Math.Round(tbBox.Height, 1)) : null,
                    ["composition"] = composition,
                    ["type_token"] = token,
                    ["viewport_count"] = vpObjs.Count,
                    ["schedule_count"] = schedInstances.Count,
                    ["viewports"] = new JArray(vpObjs)
                };

                if (!archetypeBuckets.TryGetValue(archKey, out var list))
                {
                    list = new List<JObject>();
                    archetypeBuckets[archKey] = list;
                }
                list.Add(sheetRecord);

                if (includePerSheet)
                    perSheetArr.Add(sheetRecord);
            }

            string dominantTb = tbCounts.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault() ?? string.Empty;
            double medW = Math.Round(SheetStyleRevitHelper.Median(tbWidths, 841.0), 1);
            double medH = Math.Round(SheetStyleRevitHelper.Median(tbHeights, 594.0), 1);

            // Use 15th percentile of observed margins so tight full-bleed views define the real usable envelope
            double Percentile(List<double> vals, double p, double fallback)
            {
                if (vals.Count == 0) return fallback;
                var s = vals.OrderBy(v => v).ToList();
                int idx = Math.Max(0, Math.Min(s.Count - 1, (int)Math.Floor(p * (s.Count - 1))));
                return Math.Round(s[idx], 1);
            }

            var archetypesObj = new JObject();
            foreach (var kv in archetypeBuckets.OrderByDescending(k => k.Value.Count))
            {
                var group = kv.Value;
                var allVps = group.SelectMany(s => (s["viewports"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>()).ToList();

                var topTemplates = allVps
                    .Select(v => v.Value<string>("view_template") ?? string.Empty)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .GroupBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count())
                    .Take(3)
                    .Select(g => g.Key)
                    .ToList();

                var topVpTypes = allVps
                    .Select(v => v.Value<string>("viewport_type") ?? string.Empty)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .GroupBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count())
                    .Take(2)
                    .Select(g => g.Key)
                    .ToList();

                var topScales = allVps
                    .Select(v => v.Value<int>("scale"))
                    .Where(sc => sc > 0)
                    .GroupBy(sc => sc)
                    .OrderByDescending(g => g.Count())
                    .Take(5)
                    .Select(g => g.Key)
                    .ToList();

                // Aggregate normalized slot positions by viewport index (sorted largest area first)
                int medianVpCount = (int)Math.Round(SheetStyleRevitHelper.Median(group.Select(s => (double)s.Value<int>("viewport_count")).ToList(), 0));
                var slots = new JArray();
                for (int slotIdx = 0; slotIdx < Math.Min(medianVpCount, 8); slotIdx++)
                {
                    var rxs = new List<double>();
                    var rys = new List<double>();
                    var rws = new List<double>();
                    var rhs = new List<double>();
                    foreach (var s in group)
                    {
                        var vps = (s["viewports"] as JArray)?.OfType<JObject>()
                            .OrderByDescending(v => v.Value<double>("width_mm") * v.Value<double>("height_mm"))
                            .ToList();
                        if (vps == null || slotIdx >= vps.Count) continue;
                        var rc = vps[slotIdx]["rel_center"] as JArray;
                        var rs = vps[slotIdx]["rel_size"] as JArray;
                        if (rc != null && rc.Count == 2 && rs != null && rs.Count == 2)
                        {
                            rxs.Add(rc[0].Value<double>());
                            rys.Add(rc[1].Value<double>());
                            rws.Add(rs[0].Value<double>());
                            rhs.Add(rs[1].Value<double>());
                        }
                    }

                    if (rxs.Count > 0)
                    {
                        slots.Add(new JObject
                        {
                            ["role"] = slotIdx == 0 ? "main" : (medianVpCount == 2 ? "keyplan" : $"slot_{slotIdx + 1}"),
                            ["rel_center"] = new JArray(
                                Math.Round(SheetStyleRevitHelper.Median(rxs, 0.5), 4),
                                Math.Round(SheetStyleRevitHelper.Median(rys, 0.55), 4)),
                            ["rel_size"] = new JArray(
                                Math.Round(SheetStyleRevitHelper.Median(rws, 0.85), 4),
                                Math.Round(SheetStyleRevitHelper.Median(rhs, 0.78), 4))
                        });
                    }
                }

                archetypesObj[kv.Key] = new JObject
                {
                    ["sample_count"] = group.Count,
                    ["type_token"] = group[0].Value<string>("type_token"),
                    ["composition"] = group[0].Value<string>("composition"),
                    ["median_viewports"] = medianVpCount,
                    ["dominant_view_templates"] = new JArray(topTemplates),
                    ["dominant_viewport_types"] = new JArray(topVpTypes),
                    ["common_scales"] = new JArray(topScales),
                    ["slots"] = slots,
                    ["example_sheets"] = new JArray(group.Take(3).Select(s => s.Value<string>("sheet_number")))
                };
            }

            var profile = new JObject
            {
                ["schema_version"] = "1.0",
                ["sampled_sheets"] = sheets.Count,
                ["titleblock"] = new JObject
                {
                    ["dominant"] = dominantTb,
                    ["median_size_mm"] = new JArray(medW, medH),
                    ["all_observed"] = new JObject(tbCounts.OrderByDescending(kv => kv.Value).Select(kv => new JProperty(kv.Key, kv.Value)))
                },
                ["usable_area_margins_mm"] = new JObject
                {
                    ["left"] = Percentile(marginLefts, 0.15, 12.0),
                    ["right"] = Percentile(marginRights, 0.15, 12.0),
                    ["top"] = Percentile(marginTops, 0.15, 12.0),
                    ["bottom_strip"] = Math.Max(35.0, Percentile(marginBottoms, 0.15, 50.0))
                },
                ["titleblock_parameters"] = new JArray(
                    customParamCounts.OrderByDescending(kv => kv.Value).Take(12).Select(kv => kv.Key)),
                ["archetypes"] = archetypesObj
            };

            var data = new JObject
            {
                ["sheet_style_profile"] = profile
            };
            if (includePerSheet)
                data["per_sheet"] = perSheetArr;

            return ToolResponse.Success(
                request.RequestId,
                data,
                $"Extracted sheet style profile from {sheets.Count} sheet(s) across {archetypeBuckets.Count} archetype(s).");
        }
    }

    [ScioTool("scio_auto_sheet_layout", "documentation", "Automatically create sheets and place views using a sheet_style_profile JSON with titleblock-relative coordinates, balanced multi-view grids, ViewTemplate/ViewportType assignment, dry_run preview, and post-commit overlap QA.", ReadOnly = false)]
    public sealed class AutoSheetLayoutCommand : IRevitCommand
    {
        [ScioParam("profile", "Optional sheet_style_profile JSON object (e.g. from scio_extract_sheet_style).")]
        public JObject? Profile { get; set; }

        [ScioParam("view_ids", "Explicit list of View IDs to place onto new sheets.")]
        public List<long>? ViewIds { get; set; }

        [ScioParam("use_unplaced_views", "When true and view_ids is empty, automatically selects unplaced model views matching optional filters (default false).")]
        public bool UseUnplacedViews { get; set; } = false;

        [ScioParam("view_type", "Optional ViewType filter when use_unplaced_views=true (e.g. FloorPlan, Section, Elevation, ThreeD, CeilingPlan).")]
        public string ViewTypeFilter { get; set; } = string.Empty;

        [ScioParam("name_contains", "Optional case-insensitive substring filter on view name when use_unplaced_views=true.")]
        public string NameContains { get; set; } = string.Empty;

        [ScioParam("max_views", "Maximum views to process in one call (default 10, max 50).")]
        public int MaxViews { get; set; } = 10;

        [ScioParam("archetype", "Archetype key from profile.archetypes, or layout mode: auto, single_centered, multi_grid (default auto).")]
        public string Archetype { get; set; } = "auto";

        [ScioParam("views_per_sheet", "Number of views per generated sheet (default 1; set e.g. 4 or 5 for multi_grid).")]
        public int ViewsPerSheet { get; set; } = 1;

        [ScioParam("sheet_number_pattern", "Sheet number template using {zone}, {type}, {seq} (default 'ARQ-{zone}-{type}-{seq}').")]
        public string SheetNumberPattern { get; set; } = "ARQ-{zone}-{type}-{seq}";

        [ScioParam("zone", "Zone/building code for {zone} placeholder (e.g. 'AD', 'HO', 'ZD').")]
        public string Zone { get; set; } = string.Empty;

        [ScioParam("type_code", "Sheet type code for {type} placeholder (e.g. 'PD', 'ED', 'CD', 'VI').")]
        public string TypeCode { get; set; } = "PD";

        [ScioParam("start_index", "Starting sequence number for {seq} (default 1).")]
        public int StartIndex { get; set; } = 1;

        [ScioParam("pad_width", "Zero-padding width for {seq} (default 0 = no padding).")]
        public int PadWidth { get; set; } = 0;

        [ScioParam("sheet_name_prefix", "Optional prefix for generated sheet names.")]
        public string SheetNamePrefix { get; set; } = string.Empty;

        [ScioParam("titleblock_name", "Optional TitleBlock Family/Type override (defaults to profile.titleblock.dominant).")]
        public string TitleblockName { get; set; } = string.Empty;

        [ScioParam("view_template_name", "Optional ViewTemplate name override (defaults to archetype dominant_view_templates[0]).")]
        public string ViewTemplateName { get; set; } = string.Empty;

        [ScioParam("viewport_type_name", "Optional ViewportType name override (defaults to archetype dominant_viewport_types[0]).")]
        public string ViewportTypeName { get; set; } = string.Empty;

        [ScioParam("scale", "Optional integer scale denominator to apply before placement (e.g. 50, 100, 200).")]
        public int? Scale { get; set; }

        [ScioParam("gap_mm", "Gap between viewports in mm for multi_grid layouts (default 15).")]
        public double GapMm { get; set; } = 15.0;

        [ScioParam("sheet_parameters", "Optional map of custom titleblock/sheet string parameters to populate on created sheets.")]
        public JObject? SheetParameters { get; set; }

        [ScioParam("dry_run", "Preview layout plan without modifying Revit (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(AutoSheetLayoutCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var args = request.Arguments;
            bool dryRun = request.DryRun ?? args.Value<bool?>("dry_run") ?? true;
            var profile = args["profile"] as JObject;

            int maxViews = Math.Max(1, Math.Min(50, args.Value<int?>("max_views") ?? 10));
            int viewsPerSheet = Math.Max(1, Math.Min(12, args.Value<int?>("views_per_sheet") ?? 1));
            double gapMm = Math.Max(2.0, args.Value<double?>("gap_mm") ?? 15.0);
            string archArg = (args.Value<string>("archetype") ?? "auto").Trim();

            // Resolve archetype defaults from profile
            JObject? archObj = null;
            if (profile?["archetypes"] is JObject archMap && !string.Equals(archArg, "auto", StringComparison.OrdinalIgnoreCase))
            {
                archObj = archMap[archArg] as JObject
                          ?? archMap.Properties().FirstOrDefault(p => p.Name.IndexOf(archArg, StringComparison.OrdinalIgnoreCase) >= 0)?.Value as JObject;
            }

            string tbName = (args.Value<string>("titleblock_name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(tbName))
                tbName = profile?["titleblock"]?.Value<string>("dominant") ?? string.Empty;

            string vtName = (args.Value<string>("view_template_name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(vtName))
                vtName = (archObj?["dominant_view_templates"] as JArray)?.FirstOrDefault()?.Value<string>() ?? string.Empty;

            string vpTypeName = (args.Value<string>("viewport_type_name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(vpTypeName))
                vpTypeName = (archObj?["dominant_viewport_types"] as JArray)?.FirstOrDefault()?.Value<string>() ?? string.Empty;

            int? targetScale = args.Value<int?>("scale");

            var margins = profile?["usable_area_margins_mm"] as JObject;
            double mLeft = margins?.Value<double?>("left") ?? 12.0;
            double mRight = margins?.Value<double?>("right") ?? 12.0;
            double mTop = margins?.Value<double?>("top") ?? 12.0;
            double mBottom = margins?.Value<double?>("bottom_strip") ?? 50.0;

            var tbSymbol = SheetStyleRevitHelper.ResolveTitleblockSymbol(doc, tbName);
            var viewTemplate = SheetStyleRevitHelper.ResolveViewTemplate(doc, vtName);
            var vpType = SheetStyleRevitHelper.ResolveViewportType(doc, vpTypeName);

            // Collect target views
            var targetViews = new List<View>();
            if (args["view_ids"] is JArray vidArr && vidArr.Count > 0)
            {
                foreach (var tok in vidArr)
                {
                    if (RevitElementKit.ResolveElement(doc, tok) is View v && !v.IsTemplate && !(v is ViewSheet))
                        targetViews.Add(v);
                }
            }
            else if (args.Value<bool?>("use_unplaced_views") ?? false)
            {
                string vtFilter = (args.Value<string>("view_type") ?? string.Empty).Trim();
                string nameContains = (args.Value<string>("name_contains") ?? string.Empty).Trim();

                var placedViewIds = new HashSet<long>(
                    new FilteredElementCollector(doc)
                        .OfClass(typeof(Viewport))
                        .Cast<Viewport>()
                        .Select(vp => IdCompat.ToInt64(vp.ViewId)));

                targetViews = new FilteredElementCollector(doc)
                    .OfClass(typeof(View))
                    .Cast<View>()
                    .Where(v => !v.IsTemplate && !(v is ViewSheet) && !(v is ViewSchedule))
                    .Where(v => v.ViewType == ViewType.FloorPlan || v.ViewType == ViewType.CeilingPlan ||
                                v.ViewType == ViewType.Section || v.ViewType == ViewType.Elevation ||
                                v.ViewType == ViewType.ThreeD || v.ViewType == ViewType.Detail ||
                                v.ViewType == ViewType.DraftingView)
                    .Where(v => !placedViewIds.Contains(IdCompat.ToInt64(v.Id)))
                    .Where(v => string.IsNullOrEmpty(vtFilter) || string.Equals(v.ViewType.ToString(), vtFilter, StringComparison.OrdinalIgnoreCase))
                    .Where(v => string.IsNullOrEmpty(nameContains) || v.Name.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(maxViews)
                    .ToList();
            }

            if (targetViews.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_target_views", "Provide 'view_ids' or set 'use_unplaced_views=true' with matching unplaced views.");

            // Existing sheet numbers to avoid collisions
            var existingNumbers = new HashSet<string>(
                new FilteredElementCollector(doc)
                    .OfClass(typeof(ViewSheet))
                    .Cast<ViewSheet>()
                    .Select(s => s.SheetNumber),
                StringComparer.OrdinalIgnoreCase);

            string pattern = args.Value<string>("sheet_number_pattern") ?? "ARQ-{zone}-{type}-{seq}";
            string zone = args.Value<string>("zone") ?? string.Empty;
            string typeCode = args.Value<string>("type_code") ?? (archObj?.Value<string>("type_token") ?? "PD");
            int seq = Math.Max(1, args.Value<int?>("start_index") ?? 1);
            int padWidth = Math.Max(0, args.Value<int?>("pad_width") ?? 0);
            string namePrefix = (args.Value<string>("sheet_name_prefix") ?? string.Empty).Trim();
            var sheetParams = args["sheet_parameters"] as JObject;

            // Nominal titleblock size for dry-run estimation
            var nomSize = profile?["titleblock"]?["median_size_mm"] as JArray;
            double nomW = nomSize != null && nomSize.Count >= 2 ? nomSize[0].Value<double>() : 841.0;
            double nomH = nomSize != null && nomSize.Count >= 2 ? nomSize[1].Value<double>() : 594.0;
            var nomTb = new SheetBoxMm { MinX = 0, MinY = 0, MaxX = nomW, MaxY = nomH };
            var nomUsable = SheetStyleLayoutKit.ComputeUsableArea(nomTb, mLeft, mRight, mTop, mBottom);

            // Partition views into sheets
            var sheetPlans = new List<(string Number, string Name, List<View> Views)>();
            for (int i = 0; i < targetViews.Count; i += viewsPerSheet)
            {
                var chunk = targetViews.Skip(i).Take(viewsPerSheet).ToList();
                string num;
                do
                {
                    num = SheetStyleLayoutKit.FormatSheetNumber(pattern, zone, typeCode, seq++, padWidth);
                } while (existingNumbers.Contains(num));
                existingNumbers.Add(num);

                string baseTitle = chunk.Count == 1 ? chunk[0].Name : $"{typeCode} ({chunk.Count} VISTAS)";
                string fullName = string.IsNullOrWhiteSpace(namePrefix) ? baseTitle : $"{namePrefix} - {baseTitle}";
                sheetPlans.Add((num, fullName, chunk));
            }

            // Normalized slot template if single-view or matching archetype slot count
            var profileSlots = (archObj?["slots"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();

            if (dryRun)
            {
                var previewSheets = new JArray();
                foreach (var sp in sheetPlans)
                {
                    var items = sp.Views.Select(v =>
                    {
                        var outline = v.Outline;
                        double wMm = outline != null ? Math.Max(60.0, UnitKit.FeetToMm(outline.Max.U - outline.Min.U)) : 250.0;
                        double hMm = outline != null ? Math.Max(60.0, UnitKit.FeetToMm(outline.Max.V - outline.Min.V)) : 180.0;
                        return (IdCompat.ToInt64(v.Id).ToString(), wMm, hMm);
                    }).ToList();

                    var placements = SheetStyleLayoutKit.PlanBalancedGrid(nomUsable, items, gapMm);
                    var rects = placements.Select(p =>
                    {
                        var b = SheetBoxMm.FromCenterSize(p.CenterXMm, p.CenterYMm, p.WidthMm, p.HeightMm);
                        return new Rect2D { Id = p.ItemId, MinX = b.MinX, MinY = b.MinY, MaxX = b.MaxX, MaxY = b.MaxY };
                    }).ToList();
                    var qa = SheetStyleLayoutKit.CheckLayoutQa(nomUsable, rects);

                    previewSheets.Add(new JObject
                    {
                        ["sheet_number"] = sp.Number,
                        ["sheet_name"] = sp.Name,
                        ["view_count"] = sp.Views.Count,
                        ["qa_passed"] = qa.Passed,
                        ["overlap_pairs"] = new JArray(qa.OverlapPairs),
                        ["out_of_bounds"] = new JArray(qa.OutOfBoundsIds),
                        ["views"] = new JArray(sp.Views.Select((v, idx) => new JObject
                        {
                            ["view_id"] = IdCompat.ToInt64(v.Id),
                            ["view_name"] = v.Name,
                            ["view_type"] = v.ViewType.ToString(),
                            ["current_scale"] = v.Scale,
                            ["planned_center_mm"] = new JArray(placements[idx].CenterXMm, placements[idx].CenterYMm),
                            ["estimated_size_mm"] = new JArray(placements[idx].WidthMm, placements[idx].HeightMm)
                        }))
                    });
                }

                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["dry_run"] = true,
                    ["sheets_planned"] = previewSheets.Count,
                    ["views_planned"] = targetViews.Count,
                    ["resolved_titleblock"] = tbSymbol != null ? $"{tbSymbol.FamilyName}: {tbSymbol.Name}" : "(none)",
                    ["resolved_view_template"] = viewTemplate?.Name ?? "(none)",
                    ["resolved_viewport_type"] = vpType?.Name ?? "(default)",
                    ["nominal_usable_area_mm"] = new JArray(nomUsable.MinX, nomUsable.MinY, nomUsable.MaxX, nomUsable.MaxY),
                    ["sheets"] = previewSheets
                }, $"Dry-run: planned {previewSheets.Count} sheet(s) for {targetViews.Count} view(s). Set dry_run=false to commit.");
            }

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Auto Sheet Layout ({sheetPlans.Count} sheet(s))",
                false,
                d =>
                {
                    var createdSheetIds = new List<long>();
                    var createdRecords = new JArray();

                    foreach (var sp in sheetPlans)
                    {
                        var sheet = ViewSheet.Create(d, tbSymbol?.Id ?? ElementId.InvalidElementId);
                        sheet.SheetNumber = sp.Number;
                        sheet.Name = sp.Name;

                        if (sheetParams != null)
                        {
                            foreach (var prop in sheetParams.Properties())
                            {
                                var p = sheet.LookupParameter(prop.Name);
                                if (p != null && !p.IsReadOnly && p.StorageType == StorageType.String)
                                    p.Set(prop.Value?.ToString() ?? string.Empty);
                            }
                        }

                        d.Regenerate();
                        var (_, realTbBox, _, _) = SheetStyleRevitHelper.InspectTitleblock(d, sheet);
                        var tbBox = realTbBox ?? nomTb;
                        var usable = SheetStyleLayoutKit.ComputeUsableArea(tbBox, mLeft, mRight, mTop, mBottom);

                        var placedVps = new List<(Viewport Vp, View View)>();
                        for (int idx = 0; idx < sp.Views.Count; idx++)
                        {
                            var v = sp.Views[idx];
                            if (viewTemplate != null && v.ViewTemplateId != viewTemplate.Id)
                            {
                                try { v.ViewTemplateId = viewTemplate.Id; } catch { /* template type mismatch */ }
                            }
                            if (targetScale.HasValue && targetScale.Value > 0 && v.Scale != targetScale.Value)
                            {
                                try { v.Scale = targetScale.Value; } catch { /* locked by template */ }
                            }

                            if (!Viewport.CanAddViewToSheet(d, sheet.Id, v.Id))
                                continue;

                            double initCx = usable.CenterX;
                            double initCy = usable.CenterY;
                            if (sp.Views.Count == profileSlots.Count && profileSlots[idx]["rel_center"] is JArray rc && rc.Count == 2)
                            {
                                var abs = SheetStyleLayoutKit.ToAbsoluteCenterMm(tbBox, rc[0].Value<double>(), rc[1].Value<double>());
                                initCx = abs.CenterXMm;
                                initCy = abs.CenterYMm;
                            }

                            var vp = Viewport.Create(d, sheet.Id, v.Id, new XYZ(UnitKit.MmToFeet(initCx), UnitKit.MmToFeet(initCy), 0));
                            if (vpType != null)
                            {
                                try { vp.ChangeTypeId(vpType.Id); } catch { /* unsupported type */ }
                            }
                            placedVps.Add((vp, v));
                        }

                        // Re-measure actual placed viewport outlines and balance grid if > 1 viewports
                        if (placedVps.Count > 1 && placedVps.Count != profileSlots.Count)
                        {
                            d.Regenerate();
                            var actualItems = placedVps.Select(pair =>
                            {
                                var o = pair.Vp.GetBoxOutline();
                                double w = Math.Max(10.0, UnitKit.FeetToMm(o.MaximumPoint.X - o.MinimumPoint.X));
                                double h = Math.Max(10.0, UnitKit.FeetToMm(o.MaximumPoint.Y - o.MinimumPoint.Y));
                                return (IdCompat.ToInt64(pair.Vp.Id).ToString(), w, h);
                            }).ToList();

                            var grid = SheetStyleLayoutKit.PlanBalancedGrid(usable, actualItems, gapMm);
                            for (int k = 0; k < placedVps.Count && k < grid.Count; k++)
                            {
                                placedVps[k].Vp.SetBoxCenter(new XYZ(
                                    UnitKit.MmToFeet(grid[k].CenterXMm),
                                    UnitKit.MmToFeet(grid[k].CenterYMm),
                                    0));
                            }
                        }

                        createdSheetIds.Add(IdCompat.ToInt64(sheet.Id));
                        createdRecords.Add(new JObject
                        {
                            ["sheet_id"] = IdCompat.ToInt64(sheet.Id),
                            ["sheet_number"] = sheet.SheetNumber,
                            ["sheet_name"] = sheet.Name,
                            ["placed_viewports"] = placedVps.Count
                        });
                    }

                    return new JObject
                    {
                        ["created_sheet_ids"] = new JArray(createdSheetIds),
                        ["sheets"] = createdRecords
                    };
                },
                (d, staged) =>
                {
                    var verifiedSheets = new JArray();
                    bool allQaPassed = true;

                    foreach (var idTok in (staged["created_sheet_ids"] as JArray) ?? new JArray())
                    {
                        if (!(d.GetElement(IdCompat.FromInt64(idTok.Value<long>())) is ViewSheet sheet)) continue;
                        var (_, realTbBox, _, _) = SheetStyleRevitHelper.InspectTitleblock(d, sheet);
                        var tbBox = realTbBox ?? nomTb;
                        var usable = SheetStyleLayoutKit.ComputeUsableArea(tbBox, mLeft, mRight, mTop, mBottom);

                        var rects = new List<Rect2D>();
                        var vpsArr = new JArray();
                        foreach (var vpId in sheet.GetAllViewports())
                        {
                            if (!(d.GetElement(vpId) is Viewport vp)) continue;
                            var o = vp.GetBoxOutline();
                            var c = vp.GetBoxCenter();
                            double minX = Math.Round(UnitKit.FeetToMm(o.MinimumPoint.X), 1);
                            double minY = Math.Round(UnitKit.FeetToMm(o.MinimumPoint.Y), 1);
                            double maxX = Math.Round(UnitKit.FeetToMm(o.MaximumPoint.X), 1);
                            double maxY = Math.Round(UnitKit.FeetToMm(o.MaximumPoint.Y), 1);
                            rects.Add(new Rect2D { Id = IdCompat.ToInt64(vp.Id).ToString(), MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY });
                            vpsArr.Add(new JObject
                            {
                                ["viewport_id"] = IdCompat.ToInt64(vp.Id),
                                ["view_id"] = IdCompat.ToInt64(vp.ViewId),
                                ["center_mm"] = new JArray(Math.Round(UnitKit.FeetToMm(c.X), 1), Math.Round(UnitKit.FeetToMm(c.Y), 1)),
                                ["size_mm"] = new JArray(Math.Round(maxX - minX, 1), Math.Round(maxY - minY, 1))
                            });
                        }

                        var qa = SheetStyleLayoutKit.CheckLayoutQa(usable, rects);
                        if (!qa.Passed) allQaPassed = false;

                        verifiedSheets.Add(new JObject
                        {
                            ["sheet_id"] = IdCompat.ToInt64(sheet.Id),
                            ["sheet_number"] = sheet.SheetNumber,
                            ["sheet_name"] = sheet.Name,
                            ["qa_passed"] = qa.Passed,
                            ["overlap_pairs"] = new JArray(qa.OverlapPairs),
                            ["out_of_bounds"] = new JArray(qa.OutOfBoundsIds),
                            ["viewports"] = vpsArr
                        });
                    }

                    return new JObject
                    {
                        ["all_qa_passed"] = allQaPassed,
                        ["created_count"] = verifiedSheets.Count,
                        ["sheets"] = verifiedSheets
                    };
                },
                $"Created {sheetPlans.Count} sheet(s) with automatic titleblock-relative layout.");
        }
    }
}
