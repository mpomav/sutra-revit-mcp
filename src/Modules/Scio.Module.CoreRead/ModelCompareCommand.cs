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
     *    "Antes de copiar acero de EST-001 a EST-002, compara ambos modelos en una pasada." — Marco
     */
    [ScioTool("scio_model_compare", "core", "Compare two open Revit documents (doc_a vs doc_b) by category: compares counts, ElementIds (common / only_a / only_b), type changes, and centroid/bbox shifts beyond tolerance_mm (T61).", ReadOnly = true)]
    public sealed class ModelCompareCommand : IRevitCommand
    {
        [ScioParam("doc_a", "Title or substring of first open Revit document (defaults to active document).")]
        public string DocA { get; set; } = string.Empty;

        [ScioParam("doc_b", "Title or substring of second open Revit document to compare against.", Required = true)]
        public string DocB { get; set; } = string.Empty;

        [ScioParam("categories", "Optional array of category names to compare (e.g. ['Structural Columns','Structural Framing','Structural Foundations','Walls','Floors']). Omit to compare all model categories.")]
        public JArray? Categories { get; set; }

        [ScioParam("tolerance_mm", "Centroid/bbox shift tolerance in mm to flag an element as moved (default 10 mm).")]
        public double ToleranceMm { get; set; } = 10.0;

        [ScioParam("max_samples", "Maximum sample ElementIds per diff bucket per category (default 25).")]
        public int MaxSamples { get; set; } = 25;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(ModelCompareCommand));

        private sealed class ElemSnap
        {
            public long Id;
            public string TypeName = string.Empty;
            public double CxMm, CyMm, CzMm;
            public bool HasBb;
        }

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var app = context.UiApplication?.Application
                ?? throw new InvalidOperationException("Revit Application is not available.");

            string docAName = (request.Arguments.Value<string>("doc_a") ?? string.Empty).Trim();
            string docBName = (request.Arguments.Value<string>("doc_b") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(docBName))
                return ToolResponse.Refusal(request.RequestId, "missing_doc_b", "Provide 'doc_b' (open Revit document title or substring).");

            Document? dA = string.IsNullOrEmpty(docAName)
                ? context.ActiveDocument
                : ResolveOpenDocument(app, docAName);
            Document? dB = ResolveOpenDocument(app, docBName);

            if (dA == null) return ToolResponse.Refusal(request.RequestId, "doc_a_not_found", $"Open document '{docAName}' not found.");
            if (dB == null) return ToolResponse.Refusal(request.RequestId, "doc_b_not_found", $"Open document '{docBName}' not found.");

            double tolMm = Math.Max(0.5, request.Arguments.Value<double?>("tolerance_mm") ?? 10.0);
            int maxSamples = Math.Max(1, Math.Min(200, request.Arguments.Value<int?>("max_samples") ?? 25));

            var catFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (request.Arguments["categories"] is JArray cArr)
            {
                foreach (var t in cArr)
                {
                    string s = (t?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(s)) catFilter.Add(s);
                }
            }

            var mapA = SnapshotByCategory(dA, catFilter);
            var mapB = SnapshotByCategory(dB, catFilter);

            var allCats = new HashSet<string>(mapA.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var k in mapB.Keys) allCats.Add(k);

            var catSummaries = new JArray();
            int totalOnlyA = 0, totalOnlyB = 0, totalTypeChanged = 0, totalMoved = 0;

            foreach (string cat in allCats.OrderBy(c => c, StringComparer.OrdinalIgnoreCase))
            {
                mapA.TryGetValue(cat, out var aDict);
                mapB.TryGetValue(cat, out var bDict);
                aDict ??= new Dictionary<long, ElemSnap>();
                bDict ??= new Dictionary<long, ElemSnap>();

                int common = 0, onlyA = 0, onlyB = 0, typeChanged = 0, moved = 0;
                var onlyASamples = new JArray();
                var onlyBSamples = new JArray();
                var typeSamples = new JArray();
                var movedSamples = new JArray();

                foreach (var kv in aDict)
                {
                    if (!bDict.TryGetValue(kv.Key, out var b))
                    {
                        onlyA++;
                        if (onlyASamples.Count < maxSamples) onlyASamples.Add(kv.Key);
                        continue;
                    }
                    common++;
                    var a = kv.Value;
                    if (!string.Equals(a.TypeName, b.TypeName, StringComparison.OrdinalIgnoreCase))
                    {
                        typeChanged++;
                        if (typeSamples.Count < maxSamples)
                            typeSamples.Add(new JObject { ["id"] = kv.Key, ["type_a"] = a.TypeName, ["type_b"] = b.TypeName });
                    }
                    if (a.HasBb && b.HasBb)
                    {
                        double dx = b.CxMm - a.CxMm, dy = b.CyMm - a.CyMm, dz = b.CzMm - a.CzMm;
                        double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        if (dist > tolMm)
                        {
                            moved++;
                            if (movedSamples.Count < maxSamples)
                                movedSamples.Add(new JObject { ["id"] = kv.Key, ["dist_mm"] = Math.Round(dist, 1), ["dz_mm"] = Math.Round(dz, 1) });
                        }
                    }
                }

                foreach (var kv in bDict)
                {
                    if (!aDict.ContainsKey(kv.Key))
                    {
                        onlyB++;
                        if (onlyBSamples.Count < maxSamples) onlyBSamples.Add(kv.Key);
                    }
                }

                totalOnlyA += onlyA;
                totalOnlyB += onlyB;
                totalTypeChanged += typeChanged;
                totalMoved += moved;

                var cObj = new JObject
                {
                    ["category"] = cat,
                    ["count_a"] = aDict.Count,
                    ["count_b"] = bDict.Count,
                    ["common"] = common,
                    ["only_a"] = onlyA,
                    ["only_b"] = onlyB,
                    ["type_changed"] = typeChanged,
                    ["moved"] = moved
                };
                if (onlyASamples.Count > 0) cObj["only_a_sample"] = onlyASamples;
                if (onlyBSamples.Count > 0) cObj["only_b_sample"] = onlyBSamples;
                if (typeSamples.Count > 0) cObj["type_changed_sample"] = typeSamples;
                if (movedSamples.Count > 0) cObj["moved_sample"] = movedSamples;
                catSummaries.Add(cObj);
            }

            return ToolResponse.Success(request.RequestId, new JObject
            {
                ["doc_a"] = dA.Title ?? string.Empty,
                ["doc_b"] = dB.Title ?? string.Empty,
                ["tolerance_mm"] = tolMm,
                ["category_count"] = catSummaries.Count,
                ["totals"] = new JObject
                {
                    ["only_a"] = totalOnlyA,
                    ["only_b"] = totalOnlyB,
                    ["type_changed"] = totalTypeChanged,
                    ["moved"] = totalMoved
                },
                ["categories"] = catSummaries
            }, $"Compared '{dA.Title}' vs '{dB.Title}' across {catSummaries.Count} categor(ies): only_a={totalOnlyA}, only_b={totalOnlyB}, type_changed={totalTypeChanged}, moved={totalMoved}.");
        }

        private static Document? ResolveOpenDocument(Autodesk.Revit.ApplicationServices.Application app, string name)
        {
            Document? partial = null;
            foreach (Document d in app.Documents)
            {
                if (d == null || !d.IsValidObject || d.IsFamilyDocument || d.IsLinked) continue;
                if (string.Equals(d.Title, name, StringComparison.OrdinalIgnoreCase)) return d;
                if (partial == null && (d.Title ?? string.Empty).IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                    partial = d;
            }
            return partial;
        }

        private static Dictionary<string, Dictionary<long, ElemSnap>> SnapshotByCategory(Document doc, HashSet<string> catFilter)
        {
            var result = new Dictionary<string, Dictionary<long, ElemSnap>>(StringComparer.OrdinalIgnoreCase);
            var typeNames = new Dictionary<long, string>();

            foreach (Element el in new FilteredElementCollector(doc).WhereElementIsNotElementType())
            {
                Category? cat = el.Category;
                if (cat == null || cat.CategoryType != CategoryType.Model) continue;
                if (el is ElementType || el is View || el is Level || el is RevitLinkInstance) continue;

                string catName = cat.Name ?? string.Empty;
                if (string.IsNullOrEmpty(catName)) continue;
                if (catFilter.Count > 0 && !catFilter.Contains(catName) &&
                    !catFilter.Any(f => catName.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;

                long id = IdCompat.ToInt64(el.Id);
                long tid = IdCompat.ToInt64(el.GetTypeId());
                string tName = el.Name ?? string.Empty;
                if (tid > 0)
                {
                    if (!typeNames.TryGetValue(tid, out var cached))
                    {
                        var et = doc.GetElement(el.GetTypeId()) as ElementType;
                        cached = et != null ? $"{et.FamilyName}: {et.Name}" : tName;
                        typeNames[tid] = cached;
                    }
                    tName = cached;
                }

                var snap = new ElemSnap { Id = id, TypeName = tName };
                try
                {
                    var bb = el.get_BoundingBox(null);
                    if (bb != null)
                    {
                        snap.HasBb = true;
                        snap.CxMm = UnitKit.FeetToMm(0.5 * (bb.Min.X + bb.Max.X));
                        snap.CyMm = UnitKit.FeetToMm(0.5 * (bb.Min.Y + bb.Max.Y));
                        snap.CzMm = UnitKit.FeetToMm(0.5 * (bb.Min.Z + bb.Max.Z));
                    }
                }
                catch { }

                if (!result.TryGetValue(catName, out var dict))
                    result[catName] = dict = new Dictionary<long, ElemSnap>();
                dict[id] = snap;
            }

            return result;
        }
    }
}
