using System;
using System.Collections.Generic;
using System.Linq;

namespace Scio.Abstractions
{
    /// <summary>
    /// T16: 2D rigid/similarity transformation fitter (Kabsch/Procrustes least-squares from 3+ control pairs),
    /// CAD column-rectangle centroid extractor, and 1-to-1 DWG-vs-Revit spatial matcher.
    /// </summary>
    public static class CadModelMatchKit
    {
        public sealed class ControlPair
        {
            public double CadX { get; set; }
            public double CadY { get; set; }
            public double RevitX { get; set; }
            public double RevitY { get; set; }
            public string Label { get; set; } = string.Empty;
        }

        public sealed class RigidTransform2D
        {
            public double Scale { get; set; } = 1.0;
            public double Cos { get; set; } = 1.0;
            public double Sin { get; set; } = 0.0;
            public double AngleDeg { get; set; } = 0.0;
            public double Tx { get; set; } = 0.0;
            public double Ty { get; set; } = 0.0;
            public double RmsResidualMm { get; set; } = 0.0;
            public double MaxResidualMm { get; set; } = 0.0;
            public List<double> ControlResidualsMm { get; set; } = new List<double>();

            public (double X, double Y) Apply(double cadX, double cadY)
            {
                double rx = Scale * (Cos * cadX - Sin * cadY) + Tx;
                double ry = Scale * (Sin * cadX + Cos * cadY) + Ty;
                return (rx, ry);
            }
        }

        public sealed class Feature2D
        {
            public string Id { get; set; } = string.Empty;
            public double X { get; set; }
            public double Y { get; set; }
            public double WidthMm { get; set; }
            public double DepthMm { get; set; }
            public string Label { get; set; } = string.Empty;
            public string Layer { get; set; } = string.Empty;
        }

        public sealed class MatchedPair
        {
            public Feature2D Cad { get; set; } = new Feature2D();
            public Feature2D Revit { get; set; } = new Feature2D();
            public double TransformedCadX { get; set; }
            public double TransformedCadY { get; set; }
            public double DxMm { get; set; }
            public double DyMm { get; set; }
            public double OffsetMm { get; set; }
        }

        public sealed class MatchResult
        {
            public RigidTransform2D Transform { get; set; } = new RigidTransform2D();
            public List<MatchedPair> Matched { get; set; } = new List<MatchedPair>();
            public List<Feature2D> MissingInRevit { get; set; } = new List<Feature2D>();
            public List<Feature2D> ExtraInRevit { get; set; } = new List<Feature2D>();
            public double MeanOffsetMm { get; set; }
            public double MaxOffsetMm { get; set; }
        }

        /// <summary>
        /// Fits a 2D rigid (or uniform-scale similarity) transformation mapping CAD (x, y) -> Revit (x, y)
        /// using closed-form least squares (Procrustes / Kabsch). Requires at least 2 non-collinear pairs (3+ recommended).
        /// </summary>
        public static RigidTransform2D FitRigid2D(IReadOnlyList<ControlPair> pairs, bool allowScale = false)
        {
            if (pairs == null || pairs.Count < 2)
                throw new ArgumentException("At least 2 control pairs (3+ recommended) are required to fit a 2D transformation.");

            int n = pairs.Count;
            double cMeanX = pairs.Average(p => p.CadX);
            double cMeanY = pairs.Average(p => p.CadY);
            double rMeanX = pairs.Average(p => p.RevitX);
            double rMeanY = pairs.Average(p => p.RevitY);

            double sumDot = 0.0;   // sum(cx*rx + cy*ry)
            double sumCross = 0.0; // sum(cx*ry - cy*rx)
            double sumCadSq = 0.0;

            foreach (var p in pairs)
            {
                double cx = p.CadX - cMeanX;
                double cy = p.CadY - cMeanY;
                double rx = p.RevitX - rMeanX;
                double ry = p.RevitY - rMeanY;
                sumDot += cx * rx + cy * ry;
                sumCross += cx * ry - cy * rx;
                sumCadSq += cx * cx + cy * cy;
            }

            if (sumCadSq < 1e-9)
                throw new ArgumentException("Control points in CAD are coincident (zero spread).");

            double angleRad = Math.Atan2(sumCross, sumDot);
            double cos = Math.Cos(angleRad);
            double sin = Math.Sin(angleRad);
            double scale = allowScale ? Math.Sqrt(sumDot * sumDot + sumCross * sumCross) / sumCadSq : 1.0;

            double tx = rMeanX - scale * (cos * cMeanX - sin * cMeanY);
            double ty = rMeanY - scale * (sin * cMeanX + cos * cMeanY);

            var xf = new RigidTransform2D
            {
                Scale = Math.Round(scale, 6),
                Cos = cos,
                Sin = sin,
                AngleDeg = Math.Round(angleRad * 180.0 / Math.PI, 4),
                Tx = Math.Round(tx, 2),
                Ty = Math.Round(ty, 2)
            };

            double sumSqErr = 0.0;
            double maxErr = 0.0;
            foreach (var p in pairs)
            {
                var (px, py) = xf.Apply(p.CadX, p.CadY);
                double err = Math.Sqrt((px - p.RevitX) * (px - p.RevitX) + (py - p.RevitY) * (py - p.RevitY));
                xf.ControlResidualsMm.Add(Math.Round(err, 2));
                sumSqErr += err * err;
                if (err > maxErr) maxErr = err;
            }

            xf.RmsResidualMm = Math.Round(Math.Sqrt(sumSqErr / n), 2);
            xf.MaxResidualMm = Math.Round(maxErr, 2);
            return xf;
        }

        /// <summary>
        /// Extracts column centroids from CAD line segments by clustering connected/nearby perimeter segments
        /// whose bounding box falls within [minDimMm, maxDimMm].
        /// </summary>
        public static List<Feature2D> ExtractColumnCentroidsFromLines(
            IReadOnlyList<CadBeamPairingKit.LineSeg2D> lines,
            double minDimMm = 120.0,
            double maxDimMm = 2500.0,
            double clusterTolMm = 30.0)
        {
            var qualified = lines.Where(l =>
            {
                double len = Math.Sqrt((l.X2 - l.X1) * (l.X2 - l.X1) + (l.Y2 - l.Y1) * (l.Y2 - l.Y1));
                return len >= minDimMm * 0.5 && len <= maxDimMm * 1.2;
            }).ToList();

            int n = qualified.Count;
            if (n == 0) return new List<Feature2D>();

            // Disjoint-set union of segments sharing endpoints within clusterTolMm
            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;

            int Find(int x)
            {
                while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
                return x;
            }
            void Union(int a, int b)
            {
                int ra = Find(a), rb = Find(b);
                if (ra != rb) parent[ra] = rb;
            }

            // Spatial grid hash on endpoints for O(N) clustering
            double cell = Math.Max(10.0, clusterTolMm * 2.0);
            var grid = new Dictionary<(long, long), List<int>>();

            void RegisterEnd(double x, double y, int segIdx)
            {
                long gx = (long)Math.Floor(x / cell);
                long gy = (long)Math.Floor(y / cell);
                for (long dx = -1; dx <= 1; dx++)
                {
                    for (long dy = -1; dy <= 1; dy++)
                    {
                        if (grid.TryGetValue((gx + dx, gy + dy), out var bucket))
                        {
                            foreach (int other in bucket)
                            {
                                var ol = qualified[other];
                                if (Near(x, y, ol.X1, ol.Y1, clusterTolMm) || Near(x, y, ol.X2, ol.Y2, clusterTolMm))
                                    Union(segIdx, other);
                            }
                        }
                    }
                }
                if (!grid.TryGetValue((gx, gy), out var own))
                    grid[(gx, gy)] = own = new List<int>();
                own.Add(segIdx);
            }

            for (int i = 0; i < n; i++)
            {
                RegisterEnd(qualified[i].X1, qualified[i].Y1, i);
                RegisterEnd(qualified[i].X2, qualified[i].Y2, i);
            }

            var clusters = new Dictionary<int, List<CadBeamPairingKit.LineSeg2D>>();
            for (int i = 0; i < n; i++)
            {
                int r = Find(i);
                if (!clusters.TryGetValue(r, out var list))
                    clusters[r] = list = new List<CadBeamPairingKit.LineSeg2D>();
                list.Add(qualified[i]);
            }

            var features = new List<Feature2D>();
            int idx = 1;
            foreach (var kv in clusters)
            {
                var segs = kv.Value;
                if (segs.Count < 3) continue; // need at least 3-4 sides of a column box

                double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
                double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
                foreach (var s in segs)
                {
                    if (s.X1 < minX) minX = s.X1; if (s.X1 > maxX) maxX = s.X1;
                    if (s.X2 < minX) minX = s.X2; if (s.X2 > maxX) maxX = s.X2;
                    if (s.Y1 < minY) minY = s.Y1; if (s.Y1 > maxY) maxY = s.Y1;
                    if (s.Y2 < minY) minY = s.Y2; if (s.Y2 > maxY) maxY = s.Y2;
                }

                double w = maxX - minX;
                double h = maxY - minY;
                if (w < minDimMm || h < minDimMm || w > maxDimMm || h > maxDimMm) continue;

                features.Add(new Feature2D
                {
                    Id = "CAD_" + idx++,
                    X = Math.Round(0.5 * (minX + maxX), 1),
                    Y = Math.Round(0.5 * (minY + maxY), 1),
                    WidthMm = Math.Round(w, 1),
                    DepthMm = Math.Round(h, 1),
                    Layer = segs[0].Layer
                });
            }
            return features;
        }

        /// <summary>
        /// Transforms CAD features into Revit coordinates and performs 1-to-1 greedy nearest-neighbor matching
        /// within matchToleranceMm.
        /// </summary>
        public static MatchResult MatchFeatures(
            IReadOnlyList<Feature2D> cadFeatures,
            IReadOnlyList<Feature2D> revitFeatures,
            RigidTransform2D xf,
            double matchToleranceMm = 150.0)
        {
            var transformed = new (double X, double Y)[cadFeatures.Count];
            for (int i = 0; i < cadFeatures.Count; i++)
                transformed[i] = xf.Apply(cadFeatures[i].X, cadFeatures[i].Y);

            var candidates = new List<(int CadIdx, int RevIdx, double Dist)>();
            double tolSq = matchToleranceMm * matchToleranceMm;

            for (int i = 0; i < cadFeatures.Count; i++)
            {
                double cx = transformed[i].X;
                double cy = transformed[i].Y;
                for (int j = 0; j < revitFeatures.Count; j++)
                {
                    double dx = cx - revitFeatures[j].X;
                    double dy = cy - revitFeatures[j].Y;
                    double dSq = dx * dx + dy * dy;
                    if (dSq <= tolSq)
                        candidates.Add((i, j, Math.Sqrt(dSq)));
                }
            }

            candidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));
            var usedCad = new bool[cadFeatures.Count];
            var usedRev = new bool[revitFeatures.Count];
            var matched = new List<MatchedPair>();

            foreach (var c in candidates)
            {
                if (usedCad[c.CadIdx] || usedRev[c.RevIdx]) continue;
                usedCad[c.CadIdx] = true;
                usedRev[c.RevIdx] = true;

                var cf = cadFeatures[c.CadIdx];
                var rf = revitFeatures[c.RevIdx];
                var (tx, ty) = transformed[c.CadIdx];
                matched.Add(new MatchedPair
                {
                    Cad = cf,
                    Revit = rf,
                    TransformedCadX = Math.Round(tx, 1),
                    TransformedCadY = Math.Round(ty, 1),
                    DxMm = Math.Round(tx - rf.X, 1),
                    DyMm = Math.Round(ty - rf.Y, 1),
                    OffsetMm = Math.Round(c.Dist, 1)
                });
            }

            var missing = new List<Feature2D>();
            for (int i = 0; i < cadFeatures.Count; i++)
            {
                if (!usedCad[i])
                {
                    var (tx, ty) = transformed[i];
                    missing.Add(new Feature2D
                    {
                        Id = cadFeatures[i].Id,
                        X = Math.Round(tx, 1),
                        Y = Math.Round(ty, 1),
                        WidthMm = cadFeatures[i].WidthMm,
                        DepthMm = cadFeatures[i].DepthMm,
                        Label = cadFeatures[i].Label,
                        Layer = cadFeatures[i].Layer
                    });
                }
            }

            var extra = new List<Feature2D>();
            for (int j = 0; j < revitFeatures.Count; j++)
                if (!usedRev[j]) extra.Add(revitFeatures[j]);

            return new MatchResult
            {
                Transform = xf,
                Matched = matched,
                MissingInRevit = missing,
                ExtraInRevit = extra,
                MeanOffsetMm = matched.Count > 0 ? Math.Round(matched.Average(m => m.OffsetMm), 1) : 0.0,
                MaxOffsetMm = matched.Count > 0 ? Math.Round(matched.Max(m => m.OffsetMm), 1) : 0.0
            };
        }

        private static bool Near(double x1, double y1, double x2, double y2, double tol)
        {
            double dx = x1 - x2;
            double dy = y1 - y2;
            return dx * dx + dy * dy <= tol * tol;
        }
    }
}
