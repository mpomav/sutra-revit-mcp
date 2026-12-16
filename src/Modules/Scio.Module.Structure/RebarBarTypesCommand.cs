using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Structure
{
    [ScioTool("scio_rebar_bar_types", "structure", "Inspect RebarBarType nominal vs model diameters or synchronize BarModelDiameter = BarNominalDiameter across matching bar types (T49).", ReadOnly = false)]
    public sealed class RebarBarTypesCommand : IRevitCommand
    {
        [ScioParam("action", "Operation: 'inspect' (default, read-only) or 'sync_model_to_nominal' (sets BarModelDiameter = BarNominalDiameter).", EnumValues = new[] { "inspect", "sync_model_to_nominal" })]
        public string Action { get; set; } = "inspect";

        [ScioParam("name_filter", "Optional substring filter on RebarBarType name (e.g. 'PERU_ASTM').")]
        public string NameFilter { get; set; } = string.Empty;

        [ScioParam("tolerance_mm", "Tolerance in mm to consider nominal and model diameters mismatched (default 0.1 mm).")]
        public double ToleranceMm { get; set; } = 0.1;

        [ScioParam("dry_run", "When true (default for sync_model_to_nominal), previews changes without committing.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(RebarBarTypesCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            Document doc = context.RequireActiveDocument(request.TargetDocument);
            string action = (request.Arguments.Value<string>("action") ?? "inspect").Trim().ToLowerInvariant();
            string nameFilter = (request.Arguments.Value<string>("name_filter") ?? string.Empty).Trim();
            double tolMm = Math.Max(0.01, request.Arguments.Value<double?>("tolerance_mm") ?? 0.1);
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            var allTypes = new FilteredElementCollector(doc)
                .OfClass(typeof(RebarBarType))
                .Cast<RebarBarType>()
                .Where(bt => string.IsNullOrEmpty(nameFilter) || (bt.Name ?? string.Empty).IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(bt => bt.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (action == "inspect")
            {
                var rows = new JArray();
                int mismatched = 0;
                foreach (var bt in allTypes)
                {
                    double nomMm = Math.Round(UnitKit.FeetToMm(bt.BarNominalDiameter), 2);
                    double modMm = Math.Round(UnitKit.FeetToMm(bt.BarModelDiameter), 2);
                    bool mis = Math.Abs(nomMm - modMm) > tolMm;
                    if (mis) mismatched++;
                    rows.Add(new JObject
                    {
                        ["id"] = IdCompat.ToInt64(bt.Id),
                        ["name"] = bt.Name ?? string.Empty,
                        ["nominal_diameter_mm"] = nomMm,
                        ["model_diameter_mm"] = modMm,
                        ["mismatch"] = mis
                    });
                }

                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["total_bar_types"] = allTypes.Count,
                    ["mismatched_count"] = mismatched,
                    ["bar_types"] = rows
                }, $"Inspected {allTypes.Count} RebarBarType(s); {mismatched} with model != nominal diameter.");
            }

            if (action != "sync_model_to_nominal")
                return ToolResponse.Refusal(request.RequestId, "invalid_action", $"Unsupported action '{action}'. Use 'inspect' or 'sync_model_to_nominal'.");

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                "Sync RebarBarType Model Diameter to Nominal",
                dryRun,
                d =>
                {
                    var updated = new JArray();
                    var errors = new JArray();
                    int unchanged = 0;

                    foreach (var bt in allTypes)
                    {
                        double nomFt = bt.BarNominalDiameter;
                        double modFt = bt.BarModelDiameter;
                        double nomMm = Math.Round(UnitKit.FeetToMm(nomFt), 2);
                        double modMm = Math.Round(UnitKit.FeetToMm(modFt), 2);

                        if (nomFt <= 1e-6 || Math.Abs(nomMm - modMm) <= tolMm)
                        {
                            unchanged++;
                            continue;
                        }

                        try
                        {
                            bt.BarModelDiameter = nomFt;
                            updated.Add(new JObject
                            {
                                ["id"] = IdCompat.ToInt64(bt.Id),
                                ["name"] = bt.Name ?? string.Empty,
                                ["model_before_mm"] = modMm,
                                ["model_after_mm"] = Math.Round(UnitKit.FeetToMm(bt.BarModelDiameter), 2),
                                ["nominal_mm"] = nomMm
                            });
                        }
                        catch (Exception ex)
                        {
                            errors.Add(new JObject
                            {
                                ["id"] = IdCompat.ToInt64(bt.Id),
                                ["name"] = bt.Name ?? string.Empty,
                                ["error"] = ex.Message
                            });
                        }
                    }

                    return new JObject
                    {
                        ["total_bar_types"] = allTypes.Count,
                        ["updated_count"] = updated.Count,
                        ["unchanged_count"] = unchanged,
                        ["error_count"] = errors.Count,
                        ["updated"] = updated,
                        ["errors"] = errors
                    };
                },
                (d, staged) => staged,
                $"Synchronized RebarBarType model diameters to nominal diameters.");
        }
    }
}
