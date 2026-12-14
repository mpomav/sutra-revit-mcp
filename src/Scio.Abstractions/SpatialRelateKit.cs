using System;
using System.Collections.Generic;
using System.Linq;

namespace Scio.Abstractions
{
    /// <summary>
    /// High-speed sweep-and-prune 3D bounding-box spatial relation engine (mm coordinates).
    /// Supports intersects, rests_on (supports), pierces (passes_through), contains, and within_distance.
    /// </summary>
    public static class SpatialRelateKit
    {
        public sealed class SpatialBox
        {
            public long Id { get; set; }
            public string Name { get; set; } = string.Empty;
            public string Category { get; set; } = string.Empty;
            public double MinX { get; set; }
            public double MinY { get; set; }
            public double MinZ { get; set; }
            public double MaxX { get; set; }
            public double MaxY { get; set; }
            public double MaxZ { get; set; }
        }

        public sealed class SpatialPair
        {
            public SpatialBox Source { get; set; } = new SpatialBox();
            public SpatialBox Target { get; set; } = new SpatialBox();
            public double OverlapXMm { get; set; }
            public double OverlapYMm { get; set; }
            public double XyOverlapMm2 { get; set; }
            public double ZGapMm { get; set; }
            public double DistanceMm { get; set; }
        }

        public sealed class SpatialRelateResult
        {
            public List<SpatialPair> Pairs { get; set; } = new List<SpatialPair>();
            public List<SpatialBox> UnmatchedSources { get; set; } = new List<SpatialBox>();
            public int MatchedSourceCount { get; set; }
        }

        public static string NormalizeRelation(string? raw)
        {
            string r = (raw ?? "intersects").Trim().ToLowerInvariant();
            switch (r)
            {
                case "on_top_of":
                case "supports":
                case "rests_on":
                case "apoya_en":
                case "stacked":
                    return "rests_on";
                case "inside_xy":
                    return "inside_xy";
                case "penetrates":
                case "pierces":
                case "passes_through":
                case "atraviesa":
                    return "pierces";
                case "contains":
                case "contiene":
                    return "contains";
                case "within_distance":
                case "near":
                    return "within_distance";
                default:
                    return "intersects";
            }
        }

        public static SpatialRelateResult Evaluate(
            IReadOnlyList<SpatialBox> sources,
            IReadOnlyList<SpatialBox> targets,
            string relation,
            double xyTolMm = 20.0,
            double zTolMm = 50.0,
            double minXyOverlapMm2 = 0.0)
        {
            string normRel = NormalizeRelation(relation);
            var sortedTargets = targets.OrderBy(t => t.MinX).ToList();
            int tCount = sortedTargets.Count;

            // Prefix maximum of MaxX so we can prune targets completely to the left of source
            var prefixMaxX = new double[tCount];
            double runMax = double.NegativeInfinity;
            for (int i = 0; i < tCount; i++)
            {
                if (sortedTargets[i].MaxX > runMax) runMax = sortedTargets[i].MaxX;
                prefixMaxX[i] = runMax;
            }

            double searchTolX = normRel == "within_distance" ? Math.Max(xyTolMm, zTolMm) : xyTolMm;
            var pairs = new List<SpatialPair>();
            var unmatched = new List<SpatialBox>();
            int matchedSources = 0;

            foreach (var a in sources)
            {
                bool aMatched = false;
                double aMaxSearchX = a.MaxX + searchTolX;
                double aMinSearchX = a.MinX - searchTolX;

                // Upper bound: first target with MinX > aMaxSearchX
                int hi = UpperBoundMinX(sortedTargets, aMaxSearchX);

                for (int j = hi - 1; j >= 0; j--)
                {
                    if (prefixMaxX[j] < aMinSearchX)
                        break;

                    var b = sortedTargets[j];
                    if (a.Id == b.Id) continue;
                    if (b.MaxX < aMinSearchX) continue;
                    if (b.MaxY < a.MinY - searchTolX || b.MinY > a.MaxY + searchTolX) continue;

                    if (TestRelation(a, b, normRel, xyTolMm, zTolMm, minXyOverlapMm2, out double ovX, out double ovY, out double xyOv, out double zGap, out double dist))
                    {
                        pairs.Add(new SpatialPair
                        {
                            Source = a,
                            Target = b,
                            OverlapXMm = Math.Round(Math.Max(0.0, ovX), 1),
                            OverlapYMm = Math.Round(Math.Max(0.0, ovY), 1),
                            XyOverlapMm2 = Math.Round(xyOv, 1),
                            ZGapMm = Math.Round(zGap, 1),
                            DistanceMm = Math.Round(dist, 1)
                        });
                        aMatched = true;
                    }
                }

                if (aMatched) matchedSources++;
                else unmatched.Add(a);
            }

            return new SpatialRelateResult
            {
                Pairs = pairs,
                UnmatchedSources = unmatched,
                MatchedSourceCount = matchedSources
            };
        }

        private static int UpperBoundMinX(List<SpatialBox> sorted, double value)
        {
            int lo = 0, hi = sorted.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (sorted[mid].MinX <= value) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        private static bool TestRelation(
            SpatialBox a,
            SpatialBox b,
            string relation,
            double xyTol,
            double zTol,
            double minXyOverlapMm2,
            out double ovX,
            out double ovY,
            out double xyOverlapMm2,
            out double zGapMm,
            out double distMm)
        {
            ovX = Math.Min(a.MaxX, b.MaxX) - Math.Max(a.MinX, b.MinX);
            ovY = Math.Min(a.MaxY, b.MaxY) - Math.Max(a.MinY, b.MinY);
            double ovZ = Math.Min(a.MaxZ, b.MaxZ) - Math.Max(a.MinZ, b.MinZ);

            xyOverlapMm2 = (ovX > 0 && ovY > 0) ? ovX * ovY : 0.0;
            zGapMm = a.MinZ - b.MaxZ;

            double dx = ovX < 0 ? -ovX : 0.0;
            double dy = ovY < 0 ? -ovY : 0.0;
            double dz = ovZ < 0 ? -ovZ : 0.0;
            distMm = Math.Sqrt(dx * dx + dy * dy + dz * dz);

            switch (relation)
            {
                case "rests_on":
                {
                    bool xyOk = minXyOverlapMm2 > 0
                        ? xyOverlapMm2 >= minXyOverlapMm2
                        : (ovX >= -xyTol && ovY >= -xyTol);
                    if (!xyOk) return false;
                    // A's bottom rests on B's top within zTol, or slightly embeds into B while rising above B.MaxZ
                    bool onTop = Math.Abs(a.MinZ - b.MaxZ) <= zTol;
                    bool embeddedTop = a.MinZ >= b.MinZ - zTol && a.MinZ <= b.MaxZ + zTol && a.MaxZ > b.MaxZ;
                    return onTop || embeddedTop;
                }

                case "pierces":
                {
                    bool xyOk = minXyOverlapMm2 > 0
                        ? xyOverlapMm2 >= minXyOverlapMm2
                        : (ovX > -xyTol && ovY > -xyTol);
                    if (!xyOk) return false;
                    bool zOverlap = ovZ > -zTol;
                    bool verticalPierce = a.MinZ < b.MinZ + zTol && a.MaxZ > b.MaxZ - zTol;
                    bool horizontalPierce = ovZ > 0 && ((a.MinX < b.MinX && a.MaxX > b.MaxX) || (a.MinY < b.MinY && a.MaxY > b.MaxY));
                    return zOverlap && (verticalPierce || horizontalPierce);
                }

                case "inside_xy":
                    return a.MinX >= b.MinX - xyTol && a.MaxX <= b.MaxX + xyTol &&
                           a.MinY >= b.MinY - xyTol && a.MaxY <= b.MaxY + xyTol;

                case "contains":
                    return b.MinX >= a.MinX - xyTol && b.MaxX <= a.MaxX + xyTol &&
                           b.MinY >= a.MinY - xyTol && b.MaxY <= a.MaxY + xyTol &&
                           b.MinZ >= a.MinZ - zTol && b.MaxZ <= a.MaxZ + zTol;

                case "within_distance":
                    return distMm <= Math.Max(xyTol, zTol);

                default: // intersects
                {
                    bool xyOk = minXyOverlapMm2 > 0
                        ? xyOverlapMm2 >= minXyOverlapMm2
                        : (ovX >= -xyTol && ovY >= -xyTol);
                    return xyOk && ovZ >= -zTol;
                }
            }
        }
    }
}
