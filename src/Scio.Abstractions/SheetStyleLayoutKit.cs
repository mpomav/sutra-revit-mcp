using System;
using System.Collections.Generic;
using System.Linq;

namespace Scio.Abstractions
{
    /// <summary>
    /// Axis-aligned 2D bounding box in millimeters on a Revit ViewSheet.
    /// Supports shifted titleblock origins (e.g. non-zero MinX/MinY).
    /// </summary>
    public sealed class SheetBoxMm
    {
        public double MinX { get; set; }
        public double MinY { get; set; }
        public double MaxX { get; set; }
        public double MaxY { get; set; }

        public double Width => Math.Max(0.0, MaxX - MinX);
        public double Height => Math.Max(0.0, MaxY - MinY);
        public double CenterX => (MinX + MaxX) * 0.5;
        public double CenterY => (MinY + MaxY) * 0.5;

        public static SheetBoxMm FromCenterSize(double centerX, double centerY, double width, double height)
        {
            double hw = Math.Max(0.0, width) * 0.5;
            double hh = Math.Max(0.0, height) * 0.5;
            return new SheetBoxMm
            {
                MinX = centerX - hw,
                MinY = centerY - hh,
                MaxX = centerX + hw,
                MaxY = centerY + hh
            };
        }
    }

    /// <summary>
    /// Titleblock-relative [0..1] slot definition for a viewport or schedule on a sheet.
    /// </summary>
    public sealed class NormalizedSheetSlot
    {
        public string Role { get; set; } = "main";
        public double RelCenterX { get; set; } = 0.5;
        public double RelCenterY { get; set; } = 0.55;
        public double RelWidth { get; set; } = 0.9;
        public double RelHeight { get; set; } = 0.8;
    }

    /// <summary>
    /// Planned placement in absolute sheet millimeters for one item (viewport or schedule).
    /// </summary>
    public sealed class PlannedSheetPlacement
    {
        public string ItemId { get; set; } = string.Empty;
        public double CenterXMm { get; set; }
        public double CenterYMm { get; set; }
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }
        public int Row { get; set; }
        public int Column { get; set; }
    }

    public sealed class SheetLayoutQaReport
    {
        public bool Passed => OverlapPairs.Count == 0 && OutOfBoundsIds.Count == 0;
        public List<string> OverlapPairs { get; set; } = new List<string>();
        public List<string> OutOfBoundsIds { get; set; } = new List<string>();
    }

    /// <summary>
    /// Pure, deterministic math helpers for extracting sheet-layout styles from reference
    /// sheets and computing titleblock-relative automatic sheet layouts.
    /// </summary>
    public static class SheetStyleLayoutKit
    {
        /// <summary>
        /// Converts an absolute sheet item (center + size in mm) into normalized [0..1]
        /// coordinates relative to the sheet's actual TitleBlock bounding box.
        /// </summary>
        public static NormalizedSheetSlot ToNormalizedSlot(
            SheetBoxMm titleblock,
            double centerXMm,
            double centerYMm,
            double widthMm,
            double heightMm,
            string role = "main")
        {
            if (titleblock == null || titleblock.Width <= 1e-6 || titleblock.Height <= 1e-6)
                throw new ArgumentException("Titleblock must have positive width and height.", nameof(titleblock));

            return new NormalizedSheetSlot
            {
                Role = string.IsNullOrWhiteSpace(role) ? "main" : role,
                RelCenterX = Math.Round((centerXMm - titleblock.MinX) / titleblock.Width, 4),
                RelCenterY = Math.Round((centerYMm - titleblock.MinY) / titleblock.Height, 4),
                RelWidth = Math.Round(Math.Max(0.0, widthMm) / titleblock.Width, 4),
                RelHeight = Math.Round(Math.Max(0.0, heightMm) / titleblock.Height, 4)
            };
        }

        /// <summary>
        /// Maps a normalized [0..1] titleblock-relative center back into absolute sheet mm.
        /// </summary>
        public static (double CenterXMm, double CenterYMm) ToAbsoluteCenterMm(
            SheetBoxMm titleblock,
            double relCenterX,
            double relCenterY)
        {
            if (titleblock == null || titleblock.Width <= 1e-6 || titleblock.Height <= 1e-6)
                throw new ArgumentException("Titleblock must have positive width and height.", nameof(titleblock));

            return (
                Math.Round(titleblock.MinX + relCenterX * titleblock.Width, 2),
                Math.Round(titleblock.MinY + relCenterY * titleblock.Height, 2)
            );
        }

        /// <summary>
        /// Computes the usable drawing area inside a titleblock given margins and a bottom
        /// (or right) titleblock strip reservation in mm.
        /// </summary>
        public static SheetBoxMm ComputeUsableArea(
            SheetBoxMm titleblock,
            double marginLeftMm = 12.0,
            double marginRightMm = 12.0,
            double marginTopMm = 12.0,
            double bottomStripMm = 50.0,
            double rightStripMm = 0.0)
        {
            if (titleblock == null) throw new ArgumentNullException(nameof(titleblock));

            double minX = titleblock.MinX + Math.Max(0.0, marginLeftMm);
            double maxX = titleblock.MaxX - Math.Max(0.0, marginRightMm) - Math.Max(0.0, rightStripMm);
            double minY = titleblock.MinY + Math.Max(0.0, bottomStripMm);
            double maxY = titleblock.MaxY - Math.Max(0.0, marginTopMm);

            if (maxX <= minX)
            {
                minX = titleblock.MinX;
                maxX = titleblock.MaxX;
            }
            if (maxY <= minY)
            {
                minY = titleblock.MinY;
                maxY = titleblock.MaxY;
            }

            return new SheetBoxMm { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY };
        }

        /// <summary>
        /// Classifies a sheet's composition archetype from its viewport and schedule counts.
        /// </summary>
        public static string ClassifyComposition(int viewportCount, int scheduleCount, IReadOnlyList<double>? viewportAreas = null)
        {
            if (viewportCount == 0 && scheduleCount == 0) return "empty";
            if (viewportCount == 0 && scheduleCount > 0) return "schedule_only";
            if (viewportCount == 1) return "single_centered";

            if (viewportCount == 2 && viewportAreas != null && viewportAreas.Count == 2)
            {
                double big = Math.Max(viewportAreas[0], viewportAreas[1]);
                double small = Math.Min(viewportAreas[0], viewportAreas[1]);
                if (big > 1e-6 && (small / big) <= 0.35)
                    return "main_plus_keyplan";
            }

            return "multi_grid";
        }

        /// <summary>
        /// Extracts an optional sheet-type token from structured sheet numbers such as
        /// "ARQ-HO-PD-9" -> "PD" or "ARQ-RM-3D" -> "3D". Returns "GENERAL" if not structured.
        /// </summary>
        public static string ExtractSheetTypeToken(string? sheetNumber)
        {
            if (string.IsNullOrWhiteSpace(sheetNumber)) return "GENERAL";
            var parts = sheetNumber!.Trim().Split(new[] { '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3)
            {
                string tok = parts[2].Trim().ToUpperInvariant();
                if (!int.TryParse(tok, out _))
                    return tok;
            }
            if (parts.Length >= 2)
            {
                string tok = parts[1].Trim().ToUpperInvariant();
                if (!int.TryParse(tok, out _))
                    return tok;
            }
            return "GENERAL";
        }

        /// <summary>
        /// Plans a balanced, centered multi-row grid inside <paramref name="usableArea"/>.
        /// Top rows are filled first; the final row is horizontally centered (e.g. 5 items -> 3 over 2).
        /// </summary>
        public static List<PlannedSheetPlacement> PlanBalancedGrid(
            SheetBoxMm usableArea,
            IReadOnlyList<(string Id, double WidthMm, double HeightMm)> items,
            double gapMm = 15.0,
            int? maxColumns = null)
        {
            if (usableArea == null) throw new ArgumentNullException(nameof(usableArea));
            var result = new List<PlannedSheetPlacement>();
            if (items == null || items.Count == 0) return result;

            int n = items.Count;
            if (n == 1)
            {
                result.Add(new PlannedSheetPlacement
                {
                    ItemId = items[0].Id,
                    CenterXMm = Math.Round(usableArea.CenterX, 2),
                    CenterYMm = Math.Round(usableArea.CenterY, 2),
                    WidthMm = Math.Round(items[0].WidthMm, 2),
                    HeightMm = Math.Round(items[0].HeightMm, 2),
                    Row = 0,
                    Column = 0
                });
                return result;
            }

            // Pick balanced columns: ceil(sqrt(n)) biased horizontally for landscape sheets.
            int cols = maxColumns.HasValue && maxColumns.Value > 0
                ? Math.Min(maxColumns.Value, n)
                : (int)Math.Ceiling(Math.Sqrt(n * (usableArea.Width / Math.Max(usableArea.Height, 1.0))));
            cols = Math.Max(1, Math.Min(cols, n));
            int rows = (int)Math.Ceiling((double)n / cols);

            // Distribute items across rows (top rows get ceil, last row gets remainder)
            var rowBuckets = new List<List<(string Id, double WidthMm, double HeightMm)>>();
            int cursor = 0;
            for (int r = 0; r < rows; r++)
            {
                int remaining = n - cursor;
                int remainingRows = rows - r;
                int take = (int)Math.Ceiling((double)remaining / remainingRows);
                var bucket = new List<(string Id, double WidthMm, double HeightMm)>(take);
                for (int c = 0; c < take && cursor < n; c++)
                    bucket.Add(items[cursor++]);
                rowBuckets.Add(bucket);
            }

            double safeGap = Math.Max(0.0, gapMm);
            var rowHeights = rowBuckets.Select(b => b.Max(x => Math.Max(1.0, x.HeightMm))).ToList();
            double totalHeight = rowHeights.Sum() + safeGap * Math.Max(0, rows - 1);

            // Center vertically inside usableArea (top row has largest Y in Revit sheet coords)
            double topY = usableArea.CenterY + totalHeight * 0.5;
            if (topY > usableArea.MaxY) topY = usableArea.MaxY;

            double currentTopY = topY;
            for (int r = 0; r < rowBuckets.Count; r++)
            {
                var bucket = rowBuckets[r];
                double rh = rowHeights[r];
                double rowCenterY = currentTopY - rh * 0.5;

                double rowWidth = bucket.Sum(x => Math.Max(1.0, x.WidthMm)) + safeGap * Math.Max(0, bucket.Count - 1);
                double startX = usableArea.CenterX - rowWidth * 0.5;
                if (startX < usableArea.MinX) startX = usableArea.MinX;

                double currentX = startX;
                for (int c = 0; c < bucket.Count; c++)
                {
                    var it = bucket[c];
                    double w = Math.Max(1.0, it.WidthMm);
                    double h = Math.Max(1.0, it.HeightMm);
                    result.Add(new PlannedSheetPlacement
                    {
                        ItemId = it.Id,
                        CenterXMm = Math.Round(currentX + w * 0.5, 2),
                        CenterYMm = Math.Round(rowCenterY, 2),
                        WidthMm = Math.Round(w, 2),
                        HeightMm = Math.Round(h, 2),
                        Row = r,
                        Column = c
                    });
                    currentX += w + safeGap;
                }

                currentTopY -= (rh + safeGap);
            }

            return result;
        }

        /// <summary>
        /// Selects the largest readable standard scale (smallest denominator) from
        /// <paramref name="allowedScales"/> that fits the model extent into the target slot.
        /// Returns (scale, fits).
        /// </summary>
        public static (int Scale, bool Fits) ChooseBestScale(
            double modelWidthMm,
            double modelHeightMm,
            double slotWidthMm,
            double slotHeightMm,
            IReadOnlyList<int>? allowedScales = null)
        {
            var scales = (allowedScales != null && allowedScales.Count > 0
                    ? allowedScales.Where(s => s > 0).Distinct().OrderBy(s => s).ToList()
                    : new List<int> { 10, 20, 25, 50, 75, 100, 125, 150, 200, 250, 500, 1000 });

            if (slotWidthMm <= 1e-6 || slotHeightMm <= 1e-6)
                return (scales[scales.Count - 1], false);

            foreach (int sc in scales)
            {
                double paperW = modelWidthMm / sc;
                double paperH = modelHeightMm / sc;
                if (paperW <= slotWidthMm && paperH <= slotHeightMm)
                    return (sc, true);
            }

            return (scales[scales.Count - 1], false);
        }

        /// <summary>
        /// Formats a sheet number from a template pattern such as "ARQ-{zone}-{type}-{seq}".
        /// </summary>
        public static string FormatSheetNumber(
            string pattern,
            string? zone,
            string? typeCode,
            int sequence,
            int padWidth = 0)
        {
            string tpl = string.IsNullOrWhiteSpace(pattern) ? "A-{seq}" : pattern.Trim();
            string seqText = padWidth > 1 ? sequence.ToString().PadLeft(padWidth, '0') : sequence.ToString();

            string result = tpl
                .Replace("{zone}", (zone ?? string.Empty).Trim())
                .Replace("{type}", (typeCode ?? string.Empty).Trim())
                .Replace("{seq}", seqText);

            // Clean up accidental double hyphens when optional placeholders are empty
            while (result.IndexOf("--", StringComparison.Ordinal) >= 0)
                result = result.Replace("--", "-");

            return result.Trim('-');
        }

        /// <summary>
        /// Verifies that placed rectangles do not overlap each other and stay within the usable area.
        /// </summary>
        public static SheetLayoutQaReport CheckLayoutQa(
            SheetBoxMm usableArea,
            IReadOnlyList<Rect2D> placedRects,
            double overlapMarginMm = 1.0,
            double boundsToleranceMm = 2.0)
        {
            var report = new SheetLayoutQaReport();
            if (placedRects == null || placedRects.Count == 0) return report;

            for (int i = 0; i < placedRects.Count; i++)
            {
                var r = placedRects[i];
                if (usableArea != null)
                {
                    if (r.MinX < usableArea.MinX - boundsToleranceMm ||
                        r.MaxX > usableArea.MaxX + boundsToleranceMm ||
                        r.MinY < usableArea.MinY - boundsToleranceMm ||
                        r.MaxY > usableArea.MaxY + boundsToleranceMm)
                    {
                        report.OutOfBoundsIds.Add(r.Id);
                    }
                }

                for (int j = i + 1; j < placedRects.Count; j++)
                {
                    if (r.Overlaps(placedRects[j], overlapMarginMm))
                        report.OverlapPairs.Add($"{r.Id}<->{placedRects[j].Id}");
                }
            }

            return report;
        }
    }
}
