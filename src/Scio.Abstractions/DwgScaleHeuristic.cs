using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Scio.Abstractions
{
    /// <summary>
    /// T12: Detects mismatches between a DWG's declared INSUNITS (often "Millimeters" or "Undefined")
    /// and its actual drawing scale (often meters), recommending adaptive rounding precision so
    /// coordinates in meters are never truncated to 0.1 unit (= 10 cm!).
    /// </summary>
    public static class DwgScaleHeuristic
    {
        public sealed class Analysis
        {
            public string DeclaredUnits { get; set; } = string.Empty;
            public string? SuspectedUnits { get; set; }
            public int RecommendedDecimals { get; set; } = 1;
            public double MedianTextHeight { get; set; }
            public double MedianLineLength { get; set; }
            public string? Warning { get; set; }
        }

        public static Analysis Analyze(
            string declaredUnits,
            bool hasUnitsOverride,
            IReadOnlyList<double> rawTextHeights,
            IReadOnlyList<double> rawLineLengths)
        {
            double medText = Median(rawTextHeights);
            double medLine = Median(rawLineLengths);

            var result = new Analysis
            {
                DeclaredUnits = declaredUnits ?? string.Empty,
                MedianTextHeight = Math.Round(medText, 4),
                MedianLineLength = Math.Round(medLine, 4),
                RecommendedDecimals = 1
            };

            if (hasUnitsOverride)
                return result;

            string decl = (declaredUnits ?? string.Empty).Trim().ToLowerInvariant();
            bool declaredMmOrUndef = decl == "millimeters" || decl == "mm" || decl == "undefined" || decl == "unitless" || decl == string.Empty;
            if (!declaredMmOrUndef)
                return result;

            bool looksLikeMeters =
                (medText >= 0.015 && medText <= 5.0) ||
                (medText <= 0.0 && medLine >= 0.05 && medLine <= 40.0);

            bool looksLikeCm =
                !looksLikeMeters &&
                (medText > 5.0 && medText <= 45.0);

            if (looksLikeMeters)
            {
                result.SuspectedUnits = "m";
                result.RecommendedDecimals = 4;
                result.Warning = string.Format(
                    CultureInfo.InvariantCulture,
                    "DWG declares '{0}' but geometry looks drawn in meters (median text height={1:0.###}, median line={2:0.###}). Pass units_override:'m' for true mm coordinates; using 4-decimal rounding to avoid 10 cm truncation.",
                    declaredUnits, medText, medLine);
            }
            else if (looksLikeCm)
            {
                result.SuspectedUnits = "cm";
                result.RecommendedDecimals = 2;
                result.Warning = string.Format(
                    CultureInfo.InvariantCulture,
                    "DWG declares '{0}' but geometry looks drawn in centimeters (median text height={1:0.##}, median line={2:0.##}). Pass units_override:'cm' for true mm coordinates; using 2-decimal rounding.",
                    declaredUnits, medText, medLine);
            }

            return result;
        }

        private static double Median(IReadOnlyList<double>? values)
        {
            if (values == null || values.Count == 0) return 0.0;
            var pos = values.Where(v => v > 1e-6 && !double.IsNaN(v) && !double.IsInfinity(v)).OrderBy(v => v).ToList();
            if (pos.Count == 0) return 0.0;
            int mid = pos.Count / 2;
            return (pos.Count % 2 == 1) ? pos[mid] : 0.5 * (pos[mid - 1] + pos[mid]);
        }
    }
}
