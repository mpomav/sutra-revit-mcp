using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.CoreRead
{
    /*
     *    "Antes de mover un solo elemento, pasa lista al modelo en una pasada." — Marco
     */
    [ScioTool("scio_model_census", "core", "Single-pass compact census of the active Revit model: element counts by category, family, and type, level summary, and MEP linear lengths (Conduits, Cable Trays, Pipes, Ducts) by type (T38).", ReadOnly = true)]
    public sealed class ModelCensusCommand : IRevitCommand
    {
        [ScioParam("category", "Optional category name substring filter (e.g. 'Electrical', 'Conduit', 'Pipe').")]
        public string CategoryFilter { get; set; } = string.Empty;

        [ScioParam("include_types", "When true (default), includes per-(family, type) breakdown inside each category.")]
        public bool IncludeTypes { get; set; } = true;

        [ScioParam("include_levels", "When true (default), includes level list with elevations in meters.")]
        public bool IncludeLevels { get; set; } = true;

        [ScioParam("include_mep_lengths", "When true (default), includes dedicated MEP linear length rollup in meters (Conduits, Cable Trays, Pipes, Ducts) by type.")]
        public bool IncludeMepLengths { get; set; } = true;

        [ScioParam("max_types_per_category", "Maximum family/type rows per category (default 50).")]
        public int MaxTypesPerCategory { get; set; } = 50;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(ModelCensusCommand));

        private static readonly HashSet<BuiltInCategory> MepLinearCategories = new HashSet<BuiltInCategory>
        {
            BuiltInCategory.OST_Conduit,
            BuiltInCategory.OST_ConduitRun,
            BuiltInCategory.OST_CableTray,
            BuiltInCategory.OST_PipeCurves,
            BuiltInCategory.OST_DuctCurves,
            BuiltInCategory.OST_FlexPipeCurves,
            BuiltInCategory.OST_FlexDuctCurves,
            BuiltInCategory.OST_Wire
        };

        private sealed class TypeBucket
        {
            public string Family { get; set; } = string.Empty;
            public string Type { get; set; } = string.Empty;
            public int Count { get; set; }
            public double LengthFt { get; set; }
        }

        private sealed class CatBucket
        {
            public string Category { get; set; } = string.Empty;
            public bool IsMepLinear { get; set; }
            public int Count { get; set; }
            public double LengthFt { get; set; }
            public Dictionary<string, TypeBucket> Types { get; } = new Dictionary<string, TypeBucket>(StringComparer.OrdinalIgnoreCase);
        }

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            string catFilter = (request.Arguments.Value<string>("category") ?? string.Empty).Trim();
            bool includeTypes = request.Arguments.Value<bool?>("include_types") ?? true;
            bool includeLevels = request.Arguments.Value<bool?>("include_levels") ?? true;
            bool includeMepLengths = request.Arguments.Value<bool?>("include_mep_lengths") ?? true;
            int maxTypes = Math.Max(1, Math.Min(500, request.Arguments.Value<int?>("max_types_per_category") ?? 50));

            var typeCache = new Dictionary<long, (string fam, string type)>();
            var categories = new Dictionary<string, CatBucket>(StringComparer.OrdinalIgnoreCase);
            int totalElements = 0;

            var collector = new FilteredElementCollector(doc).WhereElementIsNotElementType();
            foreach (Element el in collector)
            {
                Category? cat = el.Category;
                if (cat == null || cat.CategoryType != CategoryType.Model)
                    continue;
                if (el is ElementType || el is View || el is Level || el is RevitLinkInstance)
                    continue;

                string catName = cat.Name ?? string.Empty;
                if (string.IsNullOrEmpty(catName))
                    continue;
                if (!string.IsNullOrEmpty(catFilter) && catName.IndexOf(catFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                totalElements++;

                BuiltInCategory bic = (BuiltInCategory)IdCompat.ToInt64(cat.Id);
                bool isMepLinear = MepLinearCategories.Contains(bic);

                if (!categories.TryGetValue(catName, out var catBucket))
                {
                    catBucket = new CatBucket { Category = catName, IsMepLinear = isMepLinear };
                    categories[catName] = catBucket;
                }
                catBucket.Count++;

                double lenFt = 0.0;
                if (isMepLinear || includeMepLengths)
                {
                    if (isMepLinear)
                    {
                        lenFt = ReadLinearLengthFeet(el);
                        catBucket.LengthFt += lenFt;
                    }
                }

                if (includeTypes || (includeMepLengths && isMepLinear))
                {
                    var (famName, typeName) = ResolveFamilyAndType(doc, el, typeCache);
                    string key = famName + "\u001f" + typeName;
                    if (!catBucket.Types.TryGetValue(key, out var tb))
                    {
                        tb = new TypeBucket { Family = famName, Type = typeName };
                        catBucket.Types[key] = tb;
                    }
                    tb.Count++;
                    tb.LengthFt += lenFt;
                }
            }

            var catArr = new JArray();
            var mepArr = new JArray();

            foreach (var cb in categories.Values.OrderByDescending(c => c.Count).ThenBy(c => c.Category, StringComparer.OrdinalIgnoreCase))
            {
                var cObj = new JObject
                {
                    ["category"] = cb.Category,
                    ["count"] = cb.Count
                };
                if (cb.IsMepLinear && cb.LengthFt > 0.0)
                    cObj["length_m"] = Math.Round(UnitKit.FeetToMm(cb.LengthFt) / 1000.0, 2);

                if (includeTypes && cb.Types.Count > 0)
                {
                    var tArr = new JArray();
                    foreach (var tb in cb.Types.Values.OrderByDescending(t => t.Count).ThenBy(t => t.Family).ThenBy(t => t.Type).Take(maxTypes))
                    {
                        var tObj = new JObject
                        {
                            ["family"] = tb.Family,
                            ["type"] = tb.Type,
                            ["count"] = tb.Count
                        };
                        if (cb.IsMepLinear && tb.LengthFt > 0.0)
                            tObj["length_m"] = Math.Round(UnitKit.FeetToMm(tb.LengthFt) / 1000.0, 2);
                        tArr.Add(tObj);
                    }
                    cObj["types"] = tArr;
                    if (cb.Types.Count > maxTypes)
                        cObj["types_truncated"] = cb.Types.Count - maxTypes;
                }

                catArr.Add(cObj);

                if (includeMepLengths && cb.IsMepLinear)
                {
                    var mepTypes = new JArray();
                    foreach (var tb in cb.Types.Values.OrderByDescending(t => t.LengthFt).ThenByDescending(t => t.Count))
                    {
                        mepTypes.Add(new JObject
                        {
                            ["family"] = tb.Family,
                            ["type"] = tb.Type,
                            ["count"] = tb.Count,
                            ["length_m"] = Math.Round(UnitKit.FeetToMm(tb.LengthFt) / 1000.0, 2)
                        });
                    }
                    mepArr.Add(new JObject
                    {
                        ["category"] = cb.Category,
                        ["count"] = cb.Count,
                        ["total_length_m"] = Math.Round(UnitKit.FeetToMm(cb.LengthFt) / 1000.0, 2),
                        ["by_type"] = mepTypes
                    });
                }
            }

            var payload = new JObject
            {
                ["document"] = doc.Title ?? string.Empty,
                ["total_model_elements"] = totalElements,
                ["category_count"] = catArr.Count,
                ["categories"] = catArr
            };

            if (includeMepLengths)
                payload["mep_lengths"] = mepArr;

            if (includeLevels)
            {
                var lvls = new FilteredElementCollector(doc)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .OrderBy(l => l.Elevation)
                    .Select(l => new JObject
                    {
                        ["id"] = IdCompat.ToInt64(l.Id),
                        ["name"] = l.Name ?? string.Empty,
                        ["elevation_m"] = Math.Round(UnitKit.FeetToMm(l.Elevation) / 1000.0, 3)
                    });
                payload["levels"] = new JArray(lvls);
            }

            return ToolResponse.Success(request.RequestId, payload,
                $"Model census: {totalElements} model element(s) across {catArr.Count} categor(ies).");
        }

        private static (string fam, string type) ResolveFamilyAndType(Document doc, Element el, Dictionary<long, (string fam, string type)> cache)
        {
            long typeId = IdCompat.ToInt64(el.GetTypeId());
            if (typeId > 0)
            {
                if (cache.TryGetValue(typeId, out var hit))
                    return hit;

                if (doc.GetElement(el.GetTypeId()) is ElementType et)
                {
                    var val = (et.FamilyName ?? string.Empty, et.Name ?? string.Empty);
                    cache[typeId] = val;
                    return val;
                }
            }
            return (string.Empty, el.Name ?? string.Empty);
        }

        private static double ReadLinearLengthFeet(Element el)
        {
            var lp = el.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH);
            if (lp != null && lp.StorageType == StorageType.Double)
            {
                double v = lp.AsDouble();
                if (v > 0.0) return v;
            }
            if (el.Location is LocationCurve lc && lc.Curve != null)
            {
                try { return lc.Curve.Length; } catch { }
            }
            return 0.0;
        }
    }
}
