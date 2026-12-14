using System;
using System.Collections.Generic;

namespace Scio.Abstractions
{
    /// <summary>
    /// Computes 3D longitudinal rebar centerlines (in mm) for rectangular concrete columns,
    /// supporting straight, lap-splice, and 90-degree bent-leg anchorage at bottom and top.
    /// Organisation-neutral: all lengths, covers, and modes are caller-supplied parameters.
    /// </summary>
    public static class ColumnRebarLayoutKit
    {
        public sealed class ColumnBarSpec
        {
            public double CenterXMm { get; set; }
            public double CenterYMm { get; set; }
            public double WidthXMm { get; set; }
            public double DepthYMm { get; set; }
            public double RotationRad { get; set; }
            public double BottomZMm { get; set; }
            public double TopZMm { get; set; }

            public int CountX { get; set; } = 2;
            public int CountY { get; set; } = 2;
            public double CoverMm { get; set; } = 40.0;
            public double StirrupDiameterMm { get; set; } = 10.0;
            public double BarDiameterMm { get; set; } = 16.0;

            /// <summary>Optional convenience preset: "A" (base hook + top lap), "B" (straight + top lap), "C" (straight + top hook).</summary>
            public string? CasePreset { get; set; }

            /// <summary>Bottom termination: "straight", "hook_90", or "dowel_hook_90".</summary>
            public string? BottomMode { get; set; }

            /// <summary>Top termination: "straight", "lap_splice", or "hook_90".</summary>
            public string? TopMode { get; set; }

            public double BottomExtensionMm { get; set; } = 0.0;
            public double BottomHookLengthMm { get; set; } = 300.0;
            public double TopExtensionMm { get; set; } = 0.0;
            public double TopHookLengthMm { get; set; } = 300.0;

            /// <summary>Hook bend direction for bottom hooks: "outward" (default) or "inward". Top hooks bend inward by default.</summary>
            public string BottomHookDirection { get; set; } = "outward";
            public string TopHookDirection { get; set; } = "inward";
        }

        public sealed class Point3Mm
        {
            public double X { get; set; }
            public double Y { get; set; }
            public double Z { get; set; }

            public Point3Mm(double x, double y, double z) { X = x; Y = y; Z = z; }
        }

        public sealed class RebarPathSpec
        {
            public List<Point3Mm> PointsMm { get; set; } = new List<Point3Mm>();
            public double NormalX { get; set; }
            public double NormalY { get; set; }
            public double NormalZ { get; set; }
            public double TotalLengthMm { get; set; }
        }

        public static void ResolveModes(ColumnBarSpec spec, out string bottomMode, out string topMode)
        {
            string preset = (spec.CasePreset ?? string.Empty).Trim().ToUpperInvariant();
            string defaultBot = "straight";
            string defaultTop = "straight";

            switch (preset)
            {
                case "A":
                    defaultBot = "hook_90";
                    defaultTop = "lap_splice";
                    break;
                case "B":
                    defaultBot = "straight";
                    defaultTop = "lap_splice";
                    break;
                case "C":
                    defaultBot = "straight";
                    defaultTop = "hook_90";
                    break;
            }

            bottomMode = string.IsNullOrWhiteSpace(spec.BottomMode) ? defaultBot : spec.BottomMode!.Trim().ToLowerInvariant();
            topMode = string.IsNullOrWhiteSpace(spec.TopMode) ? defaultTop : spec.TopMode!.Trim().ToLowerInvariant();
        }

        public static List<RebarPathSpec> ComputeLongitudinalBars(ColumnBarSpec spec)
        {
            ResolveModes(spec, out string bottomMode, out string topMode);

            int nx = Math.Max(2, spec.CountX);
            int ny = Math.Max(2, spec.CountY);
            double inset = Math.Max(10.0, spec.CoverMm + spec.StirrupDiameterMm + 0.5 * spec.BarDiameterMm);
            double halfX = Math.Max(10.0, 0.5 * spec.WidthXMm - inset);
            double halfY = Math.Max(10.0, 0.5 * spec.DepthYMm - inset);

            // Generate perimeter local (lx, ly) positions
            var localPts = new List<(double Lx, double Ly)>();
            // Bottom edge (y = -halfY) and Top edge (y = +halfY)
            for (int ix = 0; ix < nx; ix++)
            {
                double t = nx == 1 ? 0.0 : -1.0 + 2.0 * ix / (nx - 1);
                localPts.Add((t * halfX, -halfY));
                localPts.Add((t * halfX, halfY));
            }
            // Intermediate left and right edges (excluding corners already added)
            for (int iy = 1; iy < ny - 1; iy++)
            {
                double t = -1.0 + 2.0 * iy / (ny - 1);
                localPts.Add((-halfX, t * halfY));
                localPts.Add((halfX, t * halfY));
            }

            double cosR = Math.Cos(spec.RotationRad);
            double sinR = Math.Sin(spec.RotationRad);

            double zBot = spec.BottomZMm - Math.Max(0.0, spec.BottomExtensionMm);
            double zTop = spec.TopZMm + (topMode == "lap_splice" ? Math.Max(0.0, spec.TopExtensionMm) : Math.Max(0.0, spec.TopExtensionMm));
            if (zTop <= zBot + 50.0)
                throw new ArgumentException("Column longitudinal bar height must be > 50 mm.");

            bool hasBotHook = (bottomMode == "hook_90" || bottomMode == "dowel_hook_90") && spec.BottomHookLengthMm > 10.0;
            bool hasTopHook = topMode == "hook_90" && spec.TopHookLengthMm > 10.0;
            bool botInward = string.Equals(spec.BottomHookDirection, "inward", StringComparison.OrdinalIgnoreCase);
            bool topOutward = string.Equals(spec.TopHookDirection, "outward", StringComparison.OrdinalIgnoreCase);

            var paths = new List<RebarPathSpec>(localPts.Count);

            foreach (var (lx, ly) in localPts)
            {
                // Radial unit vector in local coords for hook orientation (prefer dominant axis for clean 90-deg hooks)
                double rx, ry;
                if (Math.Abs(lx) >= Math.Abs(ly))
                {
                    rx = lx >= 0 ? 1.0 : -1.0;
                    ry = 0.0;
                }
                else
                {
                    rx = 0.0;
                    ry = ly >= 0 ? 1.0 : -1.0;
                }

                // Rotate to world XY
                double wx = spec.CenterXMm + lx * cosR - ly * sinR;
                double wy = spec.CenterYMm + lx * sinR + ly * cosR;
                double wrx = rx * cosR - ry * sinR;
                double wry = rx * sinR + ry * cosR;

                // Plane normal perpendicular to vertical Z and radial hook direction (wrx, wry, 0)
                // cross( (0,0,1), (wrx, wry, 0) ) = (-wry, wrx, 0)
                double normX = -wry;
                double normY = wrx;

                var pts = new List<Point3Mm>(4);
                if (hasBotHook)
                {
                    double dir = botInward ? -1.0 : 1.0;
                    pts.Add(new Point3Mm(
                        wx + dir * wrx * spec.BottomHookLengthMm,
                        wy + dir * wry * spec.BottomHookLengthMm,
                        zBot));
                }

                pts.Add(new Point3Mm(wx, wy, zBot));
                pts.Add(new Point3Mm(wx, wy, zTop));

                if (hasTopHook)
                {
                    double dir = topOutward ? 1.0 : -1.0;
                    pts.Add(new Point3Mm(
                        wx + dir * wrx * spec.TopHookLengthMm,
                        wy + dir * wry * spec.TopHookLengthMm,
                        zTop));
                }

                double totalLen = 0.0;
                for (int i = 0; i < pts.Count - 1; i++)
                {
                    double dx = pts[i + 1].X - pts[i].X;
                    double dy = pts[i + 1].Y - pts[i].Y;
                    double dz = pts[i + 1].Z - pts[i].Z;
                    totalLen += Math.Sqrt(dx * dx + dy * dy + dz * dz);
                }

                paths.Add(new RebarPathSpec
                {
                    PointsMm = pts,
                    NormalX = normX,
                    NormalY = normY,
                    NormalZ = 0.0,
                    TotalLengthMm = Math.Round(totalLen, 1)
                });
            }

            return paths;
        }
    }
}
