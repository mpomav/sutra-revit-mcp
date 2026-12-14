using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Scio.Abstractions
{
    /// <summary>
    /// Pairs parallel 2D CAD line segments into beam spans (centerline axis, width, length, angle)
    /// and associates the nearest text label to each span.
    /// </summary>
    public static class CadBeamPairingKit
    {
        public sealed class LineSeg2D
        {
            public double X1 { get; set; }
            public double Y1 { get; set; }
            public double X2 { get; set; }
            public double Y2 { get; set; }
            public string Layer { get; set; } = string.Empty;
        }

        public sealed class TextLabel2D
        {
            public double X { get; set; }
            public double Y { get; set; }
            public string Text { get; set; } = string.Empty;
            public string Layer { get; set; } = string.Empty;
        }

        public sealed class BeamSpan
        {
            public double StartX { get; set; }
            public double StartY { get; set; }
            public double EndX { get; set; }
            public double EndY { get; set; }
            public double WidthMm { get; set; }
            public double LengthMm { get; set; }
            public double AngleDeg { get; set; }
            public string Layer { get; set; } = string.Empty;
            public string Label { get; set; } = string.Empty;
            public double LabelDistanceMm { get; set; } = -1.0;
        }

        public sealed class PairingOptions
        {
            public double MinWidthMm { get; set; } = 120.0;
            public double MaxWidthMm { get; set; } = 1000.0;
            public List<double>? TargetWidthsMm { get; set; }
            public double WidthToleranceMm { get; set; } = 25.0;
            public double MinLengthMm { get; set; } = 300.0;
            public double MinOverlapMm { get; set; } = 300.0;
            public double AngleToleranceDeg { get; set; } = 3.0;
            public double LabelSearchRadiusMm { get; set; } = 1500.0;
            public string? LabelRegex { get; set; }
            public bool MergeCollinear { get; set; } = true;
            public double MergeGapMm { get; set; } = 600.0;
            public double AxisAlignmentTolMm { get; set; } = 80.0;
            public bool PropagateLabels { get; set; } = true;
        }

        private sealed class PreparedSeg
        {
            public int Index;
            public double X1, Y1, X2, Y2;
            public double Ux, Uy; // unit direction with angle in [0, pi)
            public double Nx, Ny; // unit normal (-Uy, Ux)
            public double AngleRad;
            public double Length;
            public double T0, T1; // projection onto U
            public double D;      // signed perpendicular offset (projection onto N)
            public string Layer = string.Empty;
        }

        public static List<BeamSpan> ExtractBeams(
            IReadOnlyList<LineSeg2D> rawLines,
            IReadOnlyList<TextLabel2D>? rawLabels,
            PairingOptions? options = null)
        {
            options = options ?? new PairingOptions();
            double angleTolRad = options.AngleToleranceDeg * Math.PI / 180.0;

            var segs = new List<PreparedSeg>(rawLines.Count);
            for (int i = 0; i < rawLines.Count; i++)
            {
                var l = rawLines[i];
                double dx = l.X2 - l.X1;
                double dy = l.Y2 - l.Y1;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < options.MinLengthMm) continue;

                double ux = dx / len;
                double uy = dy / len;
                // Normalize direction to [0, pi)
                if (uy < -1e-9 || (Math.Abs(uy) <= 1e-9 && ux < 0))
                {
                    ux = -ux;
                    uy = -uy;
                }
                double angle = Math.Atan2(uy, ux);
                if (angle < 0) angle += Math.PI;
                double nx = -uy;
                double ny = ux;

                double p1 = l.X1 * ux + l.Y1 * uy;
                double p2 = l.X2 * ux + l.Y2 * uy;
                double d = l.X1 * nx + l.Y1 * ny;

                segs.Add(new PreparedSeg
                {
                    Index = segs.Count,
                    X1 = l.X1,
                    Y1 = l.Y1,
                    X2 = l.X2,
                    Y2 = l.Y2,
                    Ux = ux,
                    Uy = uy,
                    Nx = nx,
                    Ny = ny,
                    AngleRad = angle,
                    Length = len,
                    T0 = Math.Min(p1, p2),
                    T1 = Math.Max(p1, p2),
                    D = d,
                    Layer = l.Layer ?? string.Empty
                });
            }

            // Sort by angle so parallel candidates are adjacent (also handle wrap-around near 0 / pi)
            segs.Sort((a, b) => a.AngleRad.CompareTo(b.AngleRad));

            var candidates = new List<(int A, int B, double Width, double Overlap, double Score, double TStart, double TEnd)>();
            int n = segs.Count;

            for (int i = 0; i < n; i++)
            {
                var sa = segs[i];
                for (int j = i + 1; j < n; j++)
                {
                    var sb = segs[j];
                    double dAng = sb.AngleRad - sa.AngleRad;
                    if (dAng > angleTolRad)
                    {
                        // Check wrap-around only if sa is near 0 and sb is near pi
                        if (sa.AngleRad <= angleTolRad && (Math.PI - sb.AngleRad) <= angleTolRad)
                        {
                            // valid wrap-around
                        }
                        else if (sa.AngleRad > angleTolRad)
                        {
                            break;
                        }
                        else
                        {
                            continue;
                        }
                    }

                    // Project sb onto sa's basis (sa.U, sa.N) for consistent geometry
                    double bT1 = sb.X1 * sa.Ux + sb.Y1 * sa.Uy;
                    double bT2 = sb.X2 * sa.Ux + sb.Y2 * sa.Uy;
                    double bMinT = Math.Min(bT1, bT2);
                    double bMaxT = Math.Max(bT1, bT2);

                    double ovStart = Math.Max(sa.T0, bMinT);
                    double ovEnd = Math.Min(sa.T1, bMaxT);
                    double overlap = ovEnd - ovStart;
                    if (overlap < options.MinOverlapMm) continue;

                    double bD1 = sb.X1 * sa.Nx + sb.Y1 * sa.Ny;
                    double bD2 = sb.X2 * sa.Nx + sb.Y2 * sa.Ny;
                    double bDMid = 0.5 * (bD1 + bD2);
                    double width = Math.Abs(bDMid - sa.D);

                    if (width < options.MinWidthMm || width > options.MaxWidthMm) continue;
                    if (options.TargetWidthsMm != null && options.TargetWidthsMm.Count > 0)
                    {
                        double snapped = -1;
                        foreach (double tw in options.TargetWidthsMm)
                        {
                            if (Math.Abs(width - tw) <= options.WidthToleranceMm)
                            {
                                snapped = tw;
                                break;
                            }
                        }
                        if (snapped < 0) continue;
                        width = snapped;
                    }

                    // Prefer narrower valid beam width with high longitudinal overlap ratio
                    double maxLen = Math.Max(sa.Length, sb.Length);
                    double overlapRatio = overlap / Math.Max(1.0, maxLen);
                    double score = width - overlapRatio * 200.0;
                    candidates.Add((i, j, width, overlap, score, ovStart, ovEnd));
                }
            }

            // Greedy 1-to-1 matching by best score
            candidates.Sort((x, y) => x.Score.CompareTo(y.Score));
            var used = new bool[n];
            var spans = new List<BeamSpan>();

            Regex? labelRx = null;
            if (!string.IsNullOrWhiteSpace(options.LabelRegex))
                labelRx = new Regex(options.LabelRegex!, RegexOptions.IgnoreCase | RegexOptions.Compiled);

            var labels = (rawLabels ?? Array.Empty<TextLabel2D>())
                .Where(l => !string.IsNullOrWhiteSpace(l.Text) && (labelRx == null || labelRx.IsMatch(l.Text)))
                .ToList();

            foreach (var c in candidates)
            {
                if (used[c.A] || used[c.B]) continue;
                used[c.A] = true;
                used[c.B] = true;

                var sa = segs[c.A];
                var sb = segs[c.B];

                double bDMid = 0.5 * ((sb.X1 * sa.Nx + sb.Y1 * sa.Ny) + (sb.X2 * sa.Nx + sb.Y2 * sa.Ny));
                double midD = 0.5 * (sa.D + bDMid);

                double sx = c.TStart * sa.Ux + midD * sa.Nx;
                double sy = c.TStart * sa.Uy + midD * sa.Ny;
                double ex = c.TEnd * sa.Ux + midD * sa.Nx;
                double ey = c.TEnd * sa.Uy + midD * sa.Ny;

                string bestLabel = string.Empty;
                double bestDist = double.PositiveInfinity;

                if (labels.Count > 0)
                {
                    foreach (var lbl in labels)
                    {
                        double dist = PointToSegmentDistance(lbl.X, lbl.Y, sx, sy, ex, ey);
                        if (dist <= options.LabelSearchRadiusMm && dist < bestDist)
                        {
                            bestDist = dist;
                            bestLabel = lbl.Text.Trim();
                        }
                    }
                }

                spans.Add(new BeamSpan
                {
                    StartX = Math.Round(sx, 1),
                    StartY = Math.Round(sy, 1),
                    EndX = Math.Round(ex, 1),
                    EndY = Math.Round(ey, 1),
                    WidthMm = Math.Round(c.Width, 1),
                    LengthMm = Math.Round(c.Overlap, 1),
                    AngleDeg = Math.Round(sa.AngleRad * 180.0 / Math.PI, 1),
                    Layer = sa.Layer,
                    Label = bestLabel,
                    LabelDistanceMm = double.IsInfinity(bestDist) ? -1.0 : Math.Round(bestDist, 1)
                });
            }

            if (options.MergeCollinear && spans.Count > 1)
                spans = MergeCollinearSpans(spans, options.AngleToleranceDeg, options.AxisAlignmentTolMm, options.MergeGapMm, options.WidthToleranceMm);

            if (options.PropagateLabels && spans.Count > 1)
                PropagateAxisLabels(spans, options.AngleToleranceDeg, options.AxisAlignmentTolMm);

            return spans;
        }

        private static List<BeamSpan> MergeCollinearSpans(
            List<BeamSpan> input,
            double angleTolDeg,
            double axisTolMm,
            double maxGapMm,
            double widthTolMm)
        {
            var merged = new List<BeamSpan>();
            var consumed = new bool[input.Count];

            for (int i = 0; i < input.Count; i++)
            {
                if (consumed[i]) continue;
                consumed[i] = true;
                var cur = input[i];

                double angRad = cur.AngleDeg * Math.PI / 180.0;
                double ux = Math.Cos(angRad), uy = Math.Sin(angRad);
                double nx = -uy, ny = ux;
                double baseD = cur.StartX * nx + cur.StartY * ny;
                double tMin = Math.Min(cur.StartX * ux + cur.StartY * uy, cur.EndX * ux + cur.EndY * uy);
                double tMax = Math.Max(cur.StartX * ux + cur.StartY * uy, cur.EndX * ux + cur.EndY * uy);
                string label = cur.Label;
                double labelDist = cur.LabelDistanceMm;

                bool changed = true;
                while (changed)
                {
                    changed = false;
                    for (int j = i + 1; j < input.Count; j++)
                    {
                        if (consumed[j]) continue;
                        var cand = input[j];
                        double dAng = Math.Abs(cand.AngleDeg - cur.AngleDeg);
                        if (dAng > 90.0) dAng = 180.0 - dAng;
                        if (dAng > angleTolDeg) continue;
                        if (Math.Abs(cand.WidthMm - cur.WidthMm) > widthTolMm) continue;

                        double cD = 0.5 * ((cand.StartX * nx + cand.StartY * ny) + (cand.EndX * nx + cand.EndY * ny));
                        if (Math.Abs(cD - baseD) > axisTolMm) continue;

                        double cT1 = cand.StartX * ux + cand.StartY * uy;
                        double cT2 = cand.EndX * ux + cand.EndY * uy;
                        double cMin = Math.Min(cT1, cT2);
                        double cMax = Math.Max(cT1, cT2);

                        // Check if overlapping or separated by <= maxGapMm
                        if (cMin <= tMax + maxGapMm && cMax >= tMin - maxGapMm)
                        {
                            // Don't merge if both have distinct non-empty labels
                            if (!string.IsNullOrEmpty(label) && !string.IsNullOrEmpty(cand.Label) &&
                                !string.Equals(label, cand.Label, StringComparison.OrdinalIgnoreCase))
                                continue;

                            tMin = Math.Min(tMin, cMin);
                            tMax = Math.Max(tMax, cMax);
                            if (string.IsNullOrEmpty(label) && !string.IsNullOrEmpty(cand.Label))
                            {
                                label = cand.Label;
                                labelDist = cand.LabelDistanceMm;
                            }
                            consumed[j] = true;
                            changed = true;
                        }
                    }
                }

                double sx = tMin * ux + baseD * nx;
                double sy = tMin * uy + baseD * ny;
                double ex = tMax * ux + baseD * nx;
                double ey = tMax * uy + baseD * ny;

                merged.Add(new BeamSpan
                {
                    StartX = Math.Round(sx, 1),
                    StartY = Math.Round(sy, 1),
                    EndX = Math.Round(ex, 1),
                    EndY = Math.Round(ey, 1),
                    WidthMm = cur.WidthMm,
                    LengthMm = Math.Round(tMax - tMin, 1),
                    AngleDeg = cur.AngleDeg,
                    Layer = cur.Layer,
                    Label = label,
                    LabelDistanceMm = labelDist
                });
            }
            return merged;
        }

        private static void PropagateAxisLabels(List<BeamSpan> spans, double angleTolDeg, double axisTolMm)
        {
            foreach (var s in spans)
            {
                if (!string.IsNullOrEmpty(s.Label)) continue;
                double angRad = s.AngleDeg * Math.PI / 180.0;
                double ux = Math.Cos(angRad), uy = Math.Sin(angRad);
                double nx = -uy, ny = ux;
                double sD = s.StartX * nx + s.StartY * ny;
                double sMidT = 0.5 * ((s.StartX * ux + s.StartY * uy) + (s.EndX * ux + s.EndY * uy));

                string bestLbl = string.Empty;
                double bestAxisGap = double.PositiveInfinity;

                foreach (var other in spans)
                {
                    if (ReferenceEquals(s, other) || string.IsNullOrEmpty(other.Label)) continue;
                    double dAng = Math.Abs(other.AngleDeg - s.AngleDeg);
                    if (dAng > 90.0) dAng = 180.0 - dAng;
                    if (dAng > angleTolDeg) continue;

                    double oD = 0.5 * ((other.StartX * nx + other.StartY * ny) + (other.EndX * nx + other.EndY * ny));
                    if (Math.Abs(oD - sD) > axisTolMm) continue;

                    double oMidT = 0.5 * ((other.StartX * ux + other.StartY * uy) + (other.EndX * ux + other.EndY * uy));
                    double gap = Math.Abs(oMidT - sMidT);
                    if (gap < bestAxisGap)
                    {
                        bestAxisGap = gap;
                        bestLbl = other.Label;
                    }
                }

                if (!string.IsNullOrEmpty(bestLbl))
                    s.Label = bestLbl;
            }
        }

        private static double PointToSegmentDistance(double px, double py, double x1, double y1, double x2, double y2)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;
            double lenSq = dx * dx + dy * dy;
            if (lenSq < 1e-9)
                return Math.Sqrt((px - x1) * (px - x1) + (py - y1) * (py - y1));

            double t = ((px - x1) * dx + (py - y1) * dy) / lenSq;
            if (t < 0.0) t = 0.0;
            else if (t > 1.0) t = 1.0;

            double projX = x1 + t * dx;
            double projY = y1 + t * dy;
            return Math.Sqrt((px - projX) * (px - projX) + (py - projY) * (py - projY));
        }
    }
}
