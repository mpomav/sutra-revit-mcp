using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace Scio.Revit.Sdk
{
    /// <summary>
    /// Clean-room Revit API helpers for element lookup, parameter I/O, category resolution, and serialization.
    /// </summary>
    public static class RevitElementKit
    {
        public static Element? ResolveElement(Document doc, long id)
        {
            if (doc == null || id <= 0) return null;
            return doc.GetElement(IdCompat.FromInt64(id));
        }

        public static Element? ResolveElement(Document doc, JToken? idOrUniqueId)
        {
            if (doc == null || idOrUniqueId == null || idOrUniqueId.Type == JTokenType.Null)
                return null;

            if (idOrUniqueId.Type == JTokenType.Integer)
                return ResolveElement(doc, idOrUniqueId.Value<long>());

            string s = idOrUniqueId.ToString().Trim();
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                return ResolveElement(doc, parsed);

            return doc.GetElement(s);
        }

        public static List<Element> ResolveElements(Document doc, JArray? ids)
        {
            var result = new List<Element>();
            if (doc == null || ids == null) return result;
            foreach (var tok in ids)
            {
                var el = ResolveElement(doc, tok);
                if (el != null) result.Add(el);
            }
            return result;
        }

        public static BuiltInCategory? ResolveBuiltInCategory(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string raw = name!.Trim();

            if (Enum.TryParse<BuiltInCategory>(raw, true, out var exact))
                return exact;

            if (!raw.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse<BuiltInCategory>("OST_" + raw, true, out var prefixed))
                return prefixed;

            string norm = NormalizeKey(raw);
            foreach (var alias in CategoryAliases)
            {
                if (string.Equals(alias.Key, norm, StringComparison.Ordinal))
                    return alias.Value;
            }

            foreach (BuiltInCategory bic in Enum.GetValues(typeof(BuiltInCategory)))
            {
                string n = bic.ToString();
                if (n.StartsWith("OST_", StringComparison.Ordinal) &&
                    string.Equals(NormalizeKey(n.Substring(4)), norm, StringComparison.Ordinal))
                    return bic;
            }

            return null;
        }

        public static Category? ResolveDocumentCategory(Document doc, string? name)
        {
            if (doc == null || string.IsNullOrWhiteSpace(name)) return null;
            var bic = ResolveBuiltInCategory(name);
            if (bic.HasValue)
            {
                try { return Category.GetCategory(doc, bic.Value); }
                catch { /* fall through to display name match */ }
            }

            string norm = NormalizeKey(name!);
            foreach (Category cat in doc.Settings.Categories)
            {
                if (cat != null && string.Equals(NormalizeKey(cat.Name), norm, StringComparison.Ordinal))
                    return cat;
            }
            return null;
        }

        public static Parameter? FindParameter(Element element, string paramName, bool includeType = false)
        {
            if (element == null || string.IsNullOrWhiteSpace(paramName)) return null;

            Parameter? p = element.LookupParameter(paramName);
            if (p != null) return p;

            foreach (Parameter candidate in element.Parameters)
            {
                if (candidate?.Definition != null &&
                    string.Equals(candidate.Definition.Name, paramName, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }

            if (Enum.TryParse<BuiltInParameter>(paramName, true, out var bip))
            {
                p = element.get_Parameter(bip);
                if (p != null) return p;
            }

            if (includeType && element.Document != null)
            {
                ElementId typeId = element.GetTypeId();
                if (typeId != null && typeId != ElementId.InvalidElementId)
                {
                    Element? typeEl = element.Document.GetElement(typeId);
                    if (typeEl != null)
                        return FindParameter(typeEl, paramName, includeType: false);
                }
            }

            return null;
        }

        public static JToken ReadParameterToken(Parameter p)
        {
            if (p == null || !p.HasValue) return JValue.CreateNull();
            switch (p.StorageType)
            {
                case StorageType.String:
                    return p.AsString() ?? string.Empty;
                case StorageType.Integer:
                    return p.AsInteger();
                case StorageType.Double:
                    return Math.Round(p.AsDouble(), 6);
                case StorageType.ElementId:
                    return IdCompat.ToInt64(p.AsElementId());
                default:
                    return p.AsValueString() ?? string.Empty;
            }
        }

        public static string ReadParameterDisplay(Parameter? p)
        {
            if (p == null || !p.HasValue) return string.Empty;
            string? vs = p.AsValueString();
            if (!string.IsNullOrEmpty(vs)) return vs!;
            switch (p.StorageType)
            {
                case StorageType.String: return p.AsString() ?? string.Empty;
                case StorageType.Integer: return p.AsInteger().ToString(CultureInfo.InvariantCulture);
                case StorageType.Double: return p.AsDouble().ToString("G6", CultureInfo.InvariantCulture);
                case StorageType.ElementId: return IdCompat.ToInt64(p.AsElementId()).ToString(CultureInfo.InvariantCulture);
                default: return string.Empty;
            }
        }

        public static bool TrySetParameter(Parameter p, JToken? value, out string error, string? doubleUnit = null)
        {
            error = string.Empty;
            if (p == null) { error = "Parameter not found."; return false; }
            if (p.IsReadOnly) { error = $"Parameter '{p.Definition?.Name}' is read-only."; return false; }
            if (value == null || value.Type == JTokenType.Null)
            {
                if (p.StorageType == StorageType.String)
                {
                    p.Set(string.Empty);
                    return true;
                }
                error = $"Cannot assign null to {p.StorageType} parameter '{p.Definition?.Name}'.";
                return false;
            }

            try
            {
                switch (p.StorageType)
                {
                    case StorageType.String:
                        return p.Set(value.Type == JTokenType.String ? value.Value<string>() ?? string.Empty : value.ToString());

                    case StorageType.Integer:
                        if (value.Type == JTokenType.Boolean)
                            return p.Set(value.Value<bool>() ? 1 : 0);
                        if (int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                            return p.Set(iv);
                        if (IsYesNoParameter(p) && Scio.Abstractions.YesNoValueParser.TryParse(value.ToString(), out int yesNoVal))
                            return p.Set(yesNoVal);
                        error = IsYesNoParameter(p)
                            ? $"Value '{value}' is not a valid Yes/No value (use 1/0, true/false, Yes/No, or Sí/No)."
                            : $"Value '{value}' is not a valid integer.";
                        return false;

                    case StorageType.Double:
                        if (!double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                        {
                            if (p.SetValueString(value.ToString()))
                                return true;
                            error = $"Value '{value}' is not a valid number.";
                            return false;
                        }
                        double internalVal = ConvertDoubleToInternal(p, dv, doubleUnit);
                        return p.Set(internalVal);

                    case StorageType.ElementId:
                        if (long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long eid))
                            return p.Set(IdCompat.FromInt64(eid));
                        error = $"Value '{value}' is not a valid ElementId.";
                        return false;

                    default:
                        error = $"Unsupported parameter storage type: {p.StorageType}.";
                        return false;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool IsYesNoParameter(Parameter p)
        {
            try
            {
                return p.Definition?.GetDataType() == SpecTypeId.Boolean.YesNo;
            }
            catch
            {
                return false;
            }
        }

        private static double ConvertDoubleToInternal(Parameter p, double value, string? unit)
        {
            if (string.IsNullOrWhiteSpace(unit)) return value;
            string u = unit!.Trim().ToLowerInvariant();
            if (u == "auto" || u == "metric")
            {
                try
                {
                    ForgeTypeId dt = p.Definition.GetDataType();
                    if (dt == SpecTypeId.Length) return UnitKit.MmToFeet(value);
                    if (dt == SpecTypeId.Angle) return UnitKit.DegToRad(value);
                    if (dt == SpecTypeId.Area) return UnitKit.SqMToSqFeet(value);
                    if (dt == SpecTypeId.Volume) return UnitKit.CuMToCuFeet(value);
                }
                catch { }
                return value;
            }
            switch (u)
            {
                case "mm": return UnitKit.MmToFeet(value);
                case "cm": return UnitKit.MmToFeet(value * 10.0);
                case "m": return UnitKit.MmToFeet(value * 1000.0);
                case "ft":
                case "feet":
                case "internal": return value;
                case "in":
                case "inch": return value / 12.0;
                case "deg":
                case "degrees": return UnitKit.DegToRad(value);
                case "m2":
                case "sqm": return UnitKit.SqMToSqFeet(value);
                case "m3":
                case "cum": return UnitKit.CuMToCuFeet(value);
                default: return value;
            }
        }

        public static JObject SummarizeElement(Element el, bool includeParams = false, bool includeBbox = false, bool includeLocation = false)
        {
            var obj = new JObject
            {
                ["id"] = IdCompat.ToInt64(el.Id),
                ["unique_id"] = el.UniqueId,
                ["name"] = el.Name ?? string.Empty,
                ["category"] = el.Category?.Name ?? string.Empty
            };

            ElementId typeId = el.GetTypeId();
            if (typeId != null && typeId != ElementId.InvalidElementId)
            {
                obj["type_id"] = IdCompat.ToInt64(typeId);
                if (el.Document?.GetElement(typeId) is ElementType et)
                {
                    obj["family"] = et.FamilyName ?? string.Empty;
                    obj["type"] = et.Name ?? string.Empty;
                }
            }

            if (el.LevelId != null && el.LevelId != ElementId.InvalidElementId && el.Document != null)
            {
                if (el.Document.GetElement(el.LevelId) is Level lvl)
                    obj["level"] = lvl.Name;
            }

            if (includeBbox)
            {
                var bbox = SerializeBoundingBoxMm(el.get_BoundingBox(null));
                if (bbox != null) obj["bbox_mm"] = bbox;
            }

            if (includeLocation)
            {
                var loc = SerializeLocationMm(el);
                if (loc != null) obj["location"] = loc;
            }

            if (includeParams)
            {
                var pObj = new JObject();
                foreach (Parameter p in el.Parameters)
                {
                    if (p?.Definition == null || !p.HasValue) continue;
                    string pName = p.Definition.Name;
                    if (!pObj.ContainsKey(pName))
                        pObj[pName] = ReadParameterDisplay(p);
                }
                obj["parameters"] = pObj;
            }

            return obj;
        }

        public static JObject? SerializeBoundingBoxMm(BoundingBoxXYZ? bb, Transform? transform = null)
        {
            if (bb == null) return null;
            XYZ minPt = bb.Min;
            XYZ maxPt = bb.Max;
            if (transform != null && !transform.IsIdentity)
            {
                var corners = new[]
                {
                    transform.OfPoint(new XYZ(bb.Min.X, bb.Min.Y, bb.Min.Z)),
                    transform.OfPoint(new XYZ(bb.Max.X, bb.Min.Y, bb.Min.Z)),
                    transform.OfPoint(new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z)),
                    transform.OfPoint(new XYZ(bb.Max.X, bb.Max.Y, bb.Min.Z)),
                    transform.OfPoint(new XYZ(bb.Min.X, bb.Min.Y, bb.Max.Z)),
                    transform.OfPoint(new XYZ(bb.Max.X, bb.Min.Y, bb.Max.Z)),
                    transform.OfPoint(new XYZ(bb.Min.X, bb.Max.Y, bb.Max.Z)),
                    transform.OfPoint(new XYZ(bb.Max.X, bb.Max.Y, bb.Max.Z))
                };
                minPt = new XYZ(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Min(c => c.Z));
                maxPt = new XYZ(corners.Max(c => c.X), corners.Max(c => c.Y), corners.Max(c => c.Z));
            }
            return new JObject
            {
                ["min"] = new JArray(
                    Math.Round(UnitKit.FeetToMm(minPt.X), 1),
                    Math.Round(UnitKit.FeetToMm(minPt.Y), 1),
                    Math.Round(UnitKit.FeetToMm(minPt.Z), 1)),
                ["max"] = new JArray(
                    Math.Round(UnitKit.FeetToMm(maxPt.X), 1),
                    Math.Round(UnitKit.FeetToMm(maxPt.Y), 1),
                    Math.Round(UnitKit.FeetToMm(maxPt.Z), 1))
            };
        }

        public static JObject? SerializeLocationMm(Element el, Transform? transform = null)
        {
            if (el?.Location == null) return null;
            bool applyXf = transform != null && !transform.IsIdentity;

            if (el.Location is LocationCurve lc && lc.Curve != null)
            {
                XYZ p0 = applyXf ? transform!.OfPoint(lc.Curve.GetEndPoint(0)) : lc.Curve.GetEndPoint(0);
                XYZ p1 = applyXf ? transform!.OfPoint(lc.Curve.GetEndPoint(1)) : lc.Curve.GetEndPoint(1);
                double dx = UnitKit.FeetToMm(p1.X - p0.X);
                double dy = UnitKit.FeetToMm(p1.Y - p0.Y);
                double dz = UnitKit.FeetToMm(p1.Z - p0.Z);
                double chordMm = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                double angleDeg = Math.Round(Math.Atan2(dy, dx) * 180.0 / Math.PI, 2);
                return new JObject
                {
                    ["kind"] = "curve",
                    ["start_mm"] = new JArray(Math.Round(UnitKit.FeetToMm(p0.X), 1), Math.Round(UnitKit.FeetToMm(p0.Y), 1), Math.Round(UnitKit.FeetToMm(p0.Z), 1)),
                    ["end_mm"] = new JArray(Math.Round(UnitKit.FeetToMm(p1.X), 1), Math.Round(UnitKit.FeetToMm(p1.Y), 1), Math.Round(UnitKit.FeetToMm(p1.Z), 1)),
                    ["length_mm"] = Math.Round(UnitKit.FeetToMm(lc.Curve.Length), 1),
                    ["chord_mm"] = Math.Round(chordMm, 1),
                    ["angle_deg"] = angleDeg
                };
            }

            if (el.Location is LocationPoint lp)
            {
                XYZ pt = applyXf ? transform!.OfPoint(lp.Point) : lp.Point;
                return new JObject
                {
                    ["kind"] = "point",
                    ["point_mm"] = new JArray(Math.Round(UnitKit.FeetToMm(pt.X), 1), Math.Round(UnitKit.FeetToMm(pt.Y), 1), Math.Round(UnitKit.FeetToMm(pt.Z), 1)),
                    ["rotation_deg"] = Math.Round(lp.Rotation * 180.0 / Math.PI, 2)
                };
            }

            return null;
        }

        private static string NormalizeKey(string s)
        {
            return new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        }

        private static readonly Dictionary<string, BuiltInCategory> CategoryAliases =
            new Dictionary<string, BuiltInCategory>(StringComparer.Ordinal)
            {
                ["wall"] = BuiltInCategory.OST_Walls,
                ["walls"] = BuiltInCategory.OST_Walls,
                ["muros"] = BuiltInCategory.OST_Walls,
                ["door"] = BuiltInCategory.OST_Doors,
                ["doors"] = BuiltInCategory.OST_Doors,
                ["puertas"] = BuiltInCategory.OST_Doors,
                ["window"] = BuiltInCategory.OST_Windows,
                ["windows"] = BuiltInCategory.OST_Windows,
                ["ventanas"] = BuiltInCategory.OST_Windows,
                ["floor"] = BuiltInCategory.OST_Floors,
                ["floors"] = BuiltInCategory.OST_Floors,
                ["suelos"] = BuiltInCategory.OST_Floors,
                ["stair"] = BuiltInCategory.OST_Stairs,
                ["stairs"] = BuiltInCategory.OST_Stairs,
                ["escalera"] = BuiltInCategory.OST_Stairs,
                ["escaleras"] = BuiltInCategory.OST_Stairs,
                ["roof"] = BuiltInCategory.OST_Roofs,
                ["roofs"] = BuiltInCategory.OST_Roofs,
                ["ceiling"] = BuiltInCategory.OST_Ceilings,
                ["ceilings"] = BuiltInCategory.OST_Ceilings,
                ["column"] = BuiltInCategory.OST_StructuralColumns,
                ["columns"] = BuiltInCategory.OST_StructuralColumns,
                ["structuralcolumns"] = BuiltInCategory.OST_StructuralColumns,
                ["beam"] = BuiltInCategory.OST_StructuralFraming,
                ["beams"] = BuiltInCategory.OST_StructuralFraming,
                ["framing"] = BuiltInCategory.OST_StructuralFraming,
                ["structuralframing"] = BuiltInCategory.OST_StructuralFraming,
                ["foundation"] = BuiltInCategory.OST_StructuralFoundation,
                ["foundations"] = BuiltInCategory.OST_StructuralFoundation,
                ["rebar"] = BuiltInCategory.OST_Rebar,
                ["room"] = BuiltInCategory.OST_Rooms,
                ["rooms"] = BuiltInCategory.OST_Rooms,
                ["habitaciones"] = BuiltInCategory.OST_Rooms,
                ["level"] = BuiltInCategory.OST_Levels,
                ["levels"] = BuiltInCategory.OST_Levels,
                ["grid"] = BuiltInCategory.OST_Grids,
                ["grids"] = BuiltInCategory.OST_Grids,
                ["view"] = BuiltInCategory.OST_Views,
                ["views"] = BuiltInCategory.OST_Views,
                ["sheet"] = BuiltInCategory.OST_Sheets,
                ["sheets"] = BuiltInCategory.OST_Sheets,
                ["pipe"] = BuiltInCategory.OST_PipeCurves,
                ["pipes"] = BuiltInCategory.OST_PipeCurves,
                ["duct"] = BuiltInCategory.OST_DuctCurves,
                ["ducts"] = BuiltInCategory.OST_DuctCurves,
                ["cabletray"] = BuiltInCategory.OST_CableTray,
                ["conduit"] = BuiltInCategory.OST_Conduit,
                ["furniture"] = BuiltInCategory.OST_Furniture,
                ["genericmodel"] = BuiltInCategory.OST_GenericModel,
                ["genericmodels"] = BuiltInCategory.OST_GenericModel,
                ["stair"] = BuiltInCategory.OST_Stairs,
                ["stairs"] = BuiltInCategory.OST_Stairs,
                ["railing"] = BuiltInCategory.OST_StairsRailing,
                ["railings"] = BuiltInCategory.OST_StairsRailing
            };
    }
}
