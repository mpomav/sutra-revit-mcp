using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Modeling
{
    /*
     *         |
     *         v  rayo vertical sobre TOP-002 (ReferenceIntersector)
     *    ____/_\____  <- poste solar plantado en la cota exacta del terreno
     */
    [ScioTool("scio_place_on_surface", "modeling", "Batch-place FamilyInstances at (x_mm, y_mm) projecting Z onto linked or host Topography/Toposolid/Floor surfaces via vertical raycast (ReferenceIntersector), with fallback_z_mm, base-bbox anchoring, rotation_deg, and mark (T62).", ReadOnly = false)]
    public sealed class PlaceOnSurfaceCommand : IRevitCommand
    {
        [ScioParam("items", "Array of placement specs: [{ x_mm, y_mm, family?, type?, type_id?, rotation_deg?, z_offset_mm?, mark?, comments?, parameters? }].", Required = true)]
        public JArray Items { get; set; } = new JArray();

        [ScioParam("family", "Default family name when omitted per item.")]
        public string FamilyName { get; set; } = string.Empty;

        [ScioParam("type", "Default type name when omitted per item.")]
        public string TypeName { get; set; } = string.Empty;

        [ScioParam("level", "Reference level name (defaults to lowest level in document).")]
        public string LevelName { get; set; } = string.Empty;

        [ScioParam("link_name", "Optional linked Revit model name/substring containing terrain/floors (e.g. 'TOP-002'). Omit to raycast host + all loaded links.")]
        public string LinkName { get; set; } = string.Empty;

        [ScioParam("ray_start_z_mm", "Vertical ray origin elevation in mm (default 500000 mm = 500 m).")]
        public double RayStartZMm { get; set; } = 500000.0;

        [ScioParam("fallback_z_mm", "Fallback absolute Z elevation in mm when the vertical ray hits no surface (default 0).")]
        public double FallbackZMm { get; set; } = 0.0;

        [ScioParam("anchor_base", "When true (default), compensates family origin so bbox_bottom rests on the hit surface elevation.")]
        public bool AnchorBase { get; set; } = true;

        [ScioParam("compact", "When true, returns flat created_ids and summary counts to save tokens on large batches (default false).")]
        public bool Compact { get; set; } = false;

        [ScioParam("dry_run", "If true (default), previews raycast hits and placements and rolls back.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(PlaceOnSurfaceCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            Document doc = context.RequireActiveDocument(request.TargetDocument);
            var items = request.Arguments["items"] as JArray;
            if (items == null || items.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "missing_items", "Provide a non-empty 'items' array.");

            string defFam = (request.Arguments.Value<string>("family") ?? string.Empty).Trim();
            string defType = (request.Arguments.Value<string>("type") ?? string.Empty).Trim();
            string lvlArg = (request.Arguments.Value<string>("level") ?? string.Empty).Trim();
            string linkName = (request.Arguments.Value<string>("link_name") ?? string.Empty).Trim();
            double rayStartZFt = UnitKit.MmToFeet(request.Arguments.Value<double?>("ray_start_z_mm") ?? 500000.0);
            double fallbackZFt = UnitKit.MmToFeet(request.Arguments.Value<double?>("fallback_z_mm") ?? 0.0);
            bool anchorBase = request.Arguments.Value<bool?>("anchor_base") ?? true;
            bool compact = request.Arguments.Value<bool?>("compact") ?? false;
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            Level lvl = !string.IsNullOrEmpty(lvlArg)
                ? ModelingGeometryKit.ResolveLevel(doc, lvlArg, null)
                : new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).First();

            View3D? view3d = new FilteredElementCollector(doc)
                .OfClass(typeof(View3D))
                .Cast<View3D>()
                .FirstOrDefault(v => !v.IsTemplate && !v.IsPerspective);
            if (view3d == null)
                return ToolResponse.Refusal(request.RequestId, "no_3d_view", "A non-template orthographic 3D view is required for surface raycasting (ReferenceIntersector).");

            // Build ReferenceIntersector targeting Topography, Toposolid, and Floors (including Revit links)
            var cats = new List<BuiltInCategory>
            {
                BuiltInCategory.OST_Topography,
                BuiltInCategory.OST_Floors,
                BuiltInCategory.OST_Site,
                BuiltInCategory.OST_Roads
            };
#if REVIT2024 || REVIT2025 || REVIT2026 || REVIT2027
            cats.Add(BuiltInCategory.OST_Toposolid);
#endif
            var catFilter = new ElementMulticategoryFilter(cats);
            var intersector = new ReferenceIntersector(catFilter, FindReferenceTarget.Face, view3d)
            {
                FindReferencesInRevitLinks = true
            };

            // Optional link filter set
            HashSet<long>? allowedLinkIds = null;
            if (!string.IsNullOrEmpty(linkName))
            {
                allowedLinkIds = new HashSet<long>();
                foreach (var li in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
                {
                    string lTitle = li.GetLinkDocument()?.Title ?? string.Empty;
                    if ((li.Name ?? string.Empty).IndexOf(linkName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        lTitle.IndexOf(linkName, StringComparison.OrdinalIgnoreCase) >= 0)
                        allowedLinkIds.Add(IdCompat.ToInt64(li.Id));
                }
            }

            var allSymbols = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Place {items.Count} Element(s) on Surface",
                dryRun,
                d =>
                {
                    var created = new JArray();
                    var createdIds = new JArray();
                    var errors = new JArray();
                    var symBaseOffsetCache = new Dictionary<long, double>();
                    int hitCount = 0, fallbackCount = 0;

                    foreach (var spec in items.OfType<JObject>())
                    {
                        try
                        {
                            double xMm = spec.Value<double>("x_mm");
                            double yMm = spec.Value<double>("y_mm");
                            double xFt = UnitKit.MmToFeet(xMm);
                            double yFt = UnitKit.MmToFeet(yMm);
                            double zOffFt = UnitKit.MmToFeet(spec.Value<double?>("z_offset_mm") ?? 0.0);

                            // Vertical downward raycast
                            XYZ rayOrigin = new XYZ(xFt, yFt, rayStartZFt);
                            var hits = intersector.Find(rayOrigin, new XYZ(0, 0, -1));
                            ReferenceWithContext? bestHit = null;
                            if (hits != null && hits.Count > 0)
                            {
                                foreach (var h in hits.OrderBy(r => r.Proximity))
                                {
                                    var rf = h.GetReference();
                                    if (rf == null) continue;
                                    if (allowedLinkIds != null && allowedLinkIds.Count > 0)
                                    {
                                        long hitElId = IdCompat.ToInt64(rf.ElementId);
                                        if (!allowedLinkIds.Contains(hitElId)) continue;
                                    }
                                    bestHit = h;
                                    break;
                                }
                            }

                            bool hitSurface = bestHit != null;
                            double surfaceZFt = hitSurface ? bestHit!.GetReference().GlobalPoint.Z : fallbackZFt;
                            if (hitSurface) hitCount++; else fallbackCount++;

                            double targetZFt = surfaceZFt + zOffFt;

                            string fam = (spec.Value<string>("family") ?? defFam).Trim();
                            string typ = (spec.Value<string>("type") ?? defType).Trim();
                            long? tid = spec.Value<long?>("type_id");
                            FamilySymbol? sym = (tid.HasValue && tid.Value > 0 ? d.GetElement(IdCompat.FromInt64(tid.Value)) as FamilySymbol : null)
                                ?? allSymbols.FirstOrDefault(s =>
                                    (string.IsNullOrEmpty(fam) || string.Equals(s.FamilyName, fam, StringComparison.OrdinalIgnoreCase)) &&
                                    (string.IsNullOrEmpty(typ) || string.Equals(s.Name, typ, StringComparison.OrdinalIgnoreCase)));
                            if (sym == null) throw new InvalidOperationException($"FamilySymbol '{fam}:{typ}' not found.");
                            if (!sym.IsActive) sym.Activate();

                            long symId = IdCompat.ToInt64(sym.Id);
                            double compFt = 0.0;
                            bool hasCached = anchorBase && symBaseOffsetCache.TryGetValue(symId, out compFt);
                            double placeAbsZ = targetZFt + (hasCached ? compFt : 0.0);
                            double relZ = placeAbsZ - lvl.Elevation;

                            bool zRelApi = sym.Family != null && sym.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBased;
                            var fi = d.Create.NewFamilyInstance(new XYZ(xFt, yFt, zRelApi ? relZ : placeAbsZ), sym, lvl, StructuralType.NonStructural);

                            var ep = fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                                ?? fi.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM);
                            if (ep != null && !ep.IsReadOnly)
                                try { ep.Set(relZ); } catch { }

                            if (anchorBase && !hasCached)
                            {
                                try { d.Regenerate(); } catch { }
                                var bb = fi.get_BoundingBox(null);
                                if (bb != null)
                                {
                                    compFt = targetZFt - bb.Min.Z;
                                    symBaseOffsetCache[symId] = compFt;
                                    if (Math.Abs(compFt) > UnitKit.MmToFeet(1.0))
                                    {
                                        if (ep != null && !ep.IsReadOnly) try { ep.Set(relZ + compFt); } catch { }
                                        else try { ElementTransformUtils.MoveElement(d, fi.Id, new XYZ(0, 0, compFt)); } catch { }
                                    }
                                }
                            }

                            double? rotDeg = spec.Value<double?>("rotation_deg");
                            if (rotDeg.HasValue && Math.Abs(rotDeg.Value) > 1e-6)
                            {
                                var axis = Line.CreateBound(new XYZ(xFt, yFt, targetZFt), new XYZ(xFt, yFt, targetZFt + 1.0));
                                ElementTransformUtils.RotateElement(d, fi.Id, axis, rotDeg.Value * Math.PI / 180.0);
                            }

                            string? mark = spec.Value<string>("mark");
                            if (!string.IsNullOrEmpty(mark))
                            {
                                var pm = fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
                                if (pm != null && !pm.IsReadOnly) pm.Set(mark);
                            }
                            string? comm = spec.Value<string>("comments");
                            if (!string.IsNullOrEmpty(comm))
                            {
                                var pc = fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                                if (pc != null && !pc.IsReadOnly) pc.Set(comm);
                            }

                            long elId = IdCompat.ToInt64(fi.Id);
                            createdIds.Add(elId);
                            if (!compact)
                            {
                                created.Add(new JObject
                                {
                                    ["id"] = elId,
                                    ["x_mm"] = Math.Round(xMm, 1),
                                    ["y_mm"] = Math.Round(yMm, 1),
                                    ["z_surface_mm"] = Math.Round(UnitKit.FeetToMm(surfaceZFt), 1),
                                    ["hit_surface"] = hitSurface,
                                    ["mark"] = mark ?? string.Empty
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add(new JObject { ["error"] = ex.Message });
                        }
                    }

                    var payload = new JObject
                    {
                        ["placed_count"] = createdIds.Count,
                        ["surface_hit_count"] = hitCount,
                        ["fallback_count"] = fallbackCount,
                        ["error_count"] = errors.Count
                    };
                    if (compact) payload["created_ids"] = createdIds;
                    else payload["created"] = created;
                    if (errors.Count > 0) payload["errors"] = new JArray(errors.Take(30));
                    return payload;
                },
                (d, staged) => staged,
                $"Placed elements on surface from {items.Count} spec(s).");
        }
    }
}
