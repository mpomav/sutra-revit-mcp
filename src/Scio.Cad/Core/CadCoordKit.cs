using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace Scio.Cad.Core
{
    /// <summary>
    /// Shared coordinate, unit-override, bounding-box, origin-shift, text-cleaning, and segment-intersection
    /// helpers for AutoCAD / Civil 3D read commands (scio_cad_texts, scio_cad_entities).
    /// All coordinates use 64-bit IEEE double (never int32) so UTM coordinates (~9.4e9 mm) never saturate.
    /// </summary>
    internal static class CadCoordKit
    {
        private static readonly Regex StackedFractionRx = new Regex(@"\\S([^;]*);", RegexOptions.Compiled);
        private static readonly Regex UnicodeEscapeRx = new Regex(@"\\U\+([0-9A-Fa-f]{4})", RegexOptions.Compiled);
        private static readonly Regex MTextCodeRx = new Regex(@"\\(?:[A-Za-z][^;]*;|[{}~\\])|[{}]", RegexOptions.Compiled);

        public static string CleanAutoCadText(string raw, string lineBreakReplacement)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw
                .Replace("%%c", "Ø").Replace("%%C", "Ø")
                .Replace("%%d", "°").Replace("%%D", "°")
                .Replace("%%p", "±").Replace("%%P", "±");
            s = UnicodeEscapeRx.Replace(s, m => ((char)int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
            s = StackedFractionRx.Replace(s, m => m.Groups[1].Value.Replace("^", "/").Replace("#", "/"));
            s = s.Replace("\\P", lineBreakReplacement)
                 .Replace("\\~", " ")
                 .Replace("\r\n", lineBreakReplacement)
                 .Replace("\n", lineBreakReplacement)
                 .Replace("\r", lineBreakReplacement);
            s = MTextCodeRx.Replace(s, string.Empty);
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            return s.Trim();
        }

        public static double RoundMm(double valueMm) => Math.Round(valueMm, 1);

        public static double RoundCoord(double value, int decimals) => Math.Round(value, decimals < 0 ? 1 : (decimals > 6 ? 6 : decimals));

        internal sealed class ScaleSanity
        {
            public string SuspectedUnits;
            public int RecommendedDecimals = 1;
            public string Warning;
            public double MedianTextHeight;
            public double MedianLineLength;
        }

        /// <summary>
        /// T12: Samples ModelSpace text heights & line lengths to detect when a DWG declares Millimeters
        /// (or Undefined) but is actually drawn in meters/cm. Returns adaptive rounding decimals so
        /// meter-scale coordinates are never rounded to 0.1 (= 10 cm).
        /// </summary>
        public static ScaleSanity DetectScaleSanity(Transaction tr, Database db, string unitsOverride)
        {
            var res = new ScaleSanity { RecommendedDecimals = 1 };
            if (!string.IsNullOrWhiteSpace(unitsOverride)) return res;
            if (db.Insunits != UnitsValue.Millimeters && db.Insunits != UnitsValue.Undefined) return res;

            var textHeights = new System.Collections.Generic.List<double>(256);
            var lineLengths = new System.Collections.Generic.List<double>(256);
            try
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                int scanned = 0;
                foreach (ObjectId eid in ms)
                {
                    if (++scanned > 2000 || (textHeights.Count >= 200 && lineLengths.Count >= 200)) break;
                    Entity ent = tr.GetObject(eid, OpenMode.ForRead) as Entity;
                    if (ent == null || ent.IsErased) continue;
                    if (ent is DBText dt && dt.Height > 1e-6 && textHeights.Count < 200)
                        textHeights.Add(dt.Height);
                    else if (ent is MText mt && mt.TextHeight > 1e-6 && textHeights.Count < 200)
                        textHeights.Add(mt.TextHeight);
                    else if (ent is Line ln && ln.Length > 1e-6 && lineLengths.Count < 200)
                        lineLengths.Add(ln.Length);
                }
            }
            catch { }

            double medText = ComputeMedian(textHeights);
            double medLine = ComputeMedian(lineLengths);
            res.MedianTextHeight = Math.Round(medText, 4);
            res.MedianLineLength = Math.Round(medLine, 4);

            bool looksLikeMeters = (medText >= 0.015 && medText <= 5.0) || (medText <= 0.0 && medLine >= 0.05 && medLine <= 40.0);
            bool looksLikeCm = !looksLikeMeters && (medText > 5.0 && medText <= 45.0);

            if (looksLikeMeters)
            {
                res.SuspectedUnits = "m";
                res.RecommendedDecimals = 4;
                res.Warning = string.Format(
                    CultureInfo.InvariantCulture,
                    "DWG declares '{0}' but geometry appears drawn in meters (median text height={1:0.###}, median line={2:0.###}). Pass units_override:'m' for true mm coordinates; using 4-decimal precision to avoid 10 cm rounding loss.",
                    db.Insunits.ToString(), medText, medLine);
            }
            else if (looksLikeCm)
            {
                res.SuspectedUnits = "cm";
                res.RecommendedDecimals = 2;
                res.Warning = string.Format(
                    CultureInfo.InvariantCulture,
                    "DWG declares '{0}' but geometry appears drawn in centimeters (median text height={1:0.##}, median line={2:0.##}). Pass units_override:'cm' for true mm coordinates; using 2-decimal precision.",
                    db.Insunits.ToString(), medText, medLine);
            }
            return res;
        }

        private static double ComputeMedian(System.Collections.Generic.List<double> list)
        {
            if (list == null || list.Count == 0) return 0.0;
            list.Sort();
            int mid = list.Count / 2;
            return (list.Count % 2 == 1) ? list[mid] : 0.5 * (list[mid - 1] + list[mid]);
        }

        public static double ResolveScaleToMm(UnitsValue units, string unitsOverride, out string normalizedOverride)
        {
            normalizedOverride = null;
            if (!string.IsNullOrWhiteSpace(unitsOverride))
            {
                string key = unitsOverride.Trim().ToLowerInvariant();
                switch (key)
                {
                    case "m":
                    case "meter":
                    case "meters":
                        normalizedOverride = "m";
                        return 1000.0;
                    case "cm":
                    case "centimeter":
                    case "centimeters":
                        normalizedOverride = "cm";
                        return 10.0;
                    case "mm":
                    case "millimeter":
                    case "millimeters":
                        normalizedOverride = "mm";
                        return 1.0;
                    default:
                        throw new ArgumentException($"Unsupported units_override '{unitsOverride}'. Expected 'm', 'cm', or 'mm'.");
                }
            }

            switch (units)
            {
                case UnitsValue.Meters: return 1000.0;
                case UnitsValue.Centimeters: return 10.0;
                case UnitsValue.Decimeters: return 100.0;
                case UnitsValue.Millimeters: return 1.0;
                case UnitsValue.Feet: return 304.8;
                case UnitsValue.Inches: return 25.4;
                default: return 1.0;
            }
        }

        /// <summary>
        /// Resolves the output coordinate origin in mm.
        /// Priority: explicit origin_mm -> lower-left corner of bbox_mm (when bbox is provided) -> [0, 0].
        /// </summary>
        public static void ResolveOriginMm(
            JObject args,
            bool hasBbox,
            double minXMm,
            double minYMm,
            out double originXMm,
            out double originYMm,
            out bool hasExplicitOrAutoOrigin)
        {
            if (args["origin_mm"] is JArray orig && orig.Count >= 2)
            {
                originXMm = (double)orig[0];
                originYMm = (double)orig[1];
                hasExplicitOrAutoOrigin = true;
                return;
            }

            if (hasBbox)
            {
                originXMm = minXMm;
                originYMm = minYMm;
                hasExplicitOrAutoOrigin = true;
                return;
            }

            originXMm = 0.0;
            originYMm = 0.0;
            hasExplicitOrAutoOrigin = false;
        }

        /// <summary>
        /// Computes [x1, y1, x2, y2] in output mm (shifted by origin_mm) for an entity's GeometricExtents.
        /// Falls back to a degenerate box at the fallback point if GeometricExtents is unavailable.
        /// </summary>
        public static JArray TryGetExtentsMm(
            Entity ent,
            Matrix3d xf,
            double scaleToMm,
            double originXMm,
            double originYMm,
            double fallbackXMm,
            double fallbackYMm)
        {
            try
            {
                Extents3d ext = ent.GeometricExtents;
                Point3d min = ext.MinPoint;
                Point3d max = ext.MaxPoint;

                double exMinX, exMinY, exMaxX, exMaxY;
                if (xf == Matrix3d.Identity)
                {
                    exMinX = min.X;
                    exMinY = min.Y;
                    exMaxX = max.X;
                    exMaxY = max.Y;
                }
                else
                {
                    Point3d c0 = new Point3d(min.X, min.Y, min.Z).TransformBy(xf);
                    Point3d c1 = new Point3d(max.X, min.Y, min.Z).TransformBy(xf);
                    Point3d c2 = new Point3d(min.X, max.Y, min.Z).TransformBy(xf);
                    Point3d c3 = new Point3d(max.X, max.Y, min.Z).TransformBy(xf);

                    exMinX = Math.Min(Math.Min(c0.X, c1.X), Math.Min(c2.X, c3.X));
                    exMaxX = Math.Max(Math.Max(c0.X, c1.X), Math.Max(c2.X, c3.X));
                    exMinY = Math.Min(Math.Min(c0.Y, c1.Y), Math.Min(c2.Y, c3.Y));
                    exMaxY = Math.Max(Math.Max(c0.Y, c1.Y), Math.Max(c2.Y, c3.Y));
                }

                return new JArray(
                    RoundMm(exMinX * scaleToMm - originXMm),
                    RoundMm(exMinY * scaleToMm - originYMm),
                    RoundMm(exMaxX * scaleToMm - originXMm),
                    RoundMm(exMaxY * scaleToMm - originYMm));
            }
            catch
            {
                double fx = RoundMm(fallbackXMm - originXMm);
                double fy = RoundMm(fallbackYMm - originYMm);
                return new JArray(fx, fy, fx, fy);
            }
        }

        /// <summary>
        /// Exact 2D segment vs axis-aligned bounding box intersection (Liang-Barsky).
        /// </summary>
        public static bool SegmentIntersectsBbox(
            double x1, double y1, double x2, double y2,
            double minX, double minY, double maxX, double maxY)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;
            double t0 = 0.0;
            double t1 = 1.0;

            double[] p = { -dx, dx, -dy, dy };
            double[] q = { x1 - minX, maxX - x1, y1 - minY, maxY - y1 };

            for (int i = 0; i < 4; i++)
            {
                if (Math.Abs(p[i]) < 1e-12)
                {
                    if (q[i] < 0.0) return false;
                }
                else
                {
                    double t = q[i] / p[i];
                    if (p[i] < 0.0)
                    {
                        if (t > t1) return false;
                        if (t > t0) t0 = t;
                    }
                    else
                    {
                        if (t < t0) return false;
                        if (t < t1) t1 = t;
                    }
                }
            }

            return t0 <= t1;
        }
    }
}
