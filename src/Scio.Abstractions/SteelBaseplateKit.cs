using System;
using System.Collections.Generic;

namespace Scio.Abstractions
{
    /// <summary>
    /// T17: Pure geometry & steel weight calculator for column baseplates, anchor bolt patterns,
    /// and leveling grout pads (mm coordinates, steel density 7850 kg/m3).
    /// </summary>
    public static class SteelBaseplateKit
    {
        public const double SteelDensityKgPerM3 = 7850.0;

        public sealed class BaseplateSpec
        {
            public string DetailId { get; set; } = "BP-01";
            public double PlateWidthMm { get; set; } = 500.0;
            public double PlateLengthMm { get; set; } = 500.0;
            public double PlateThicknessMm { get; set; } = 19.0;
            public double GroutThicknessMm { get; set; } = 25.0;

            public int BoltCount { get; set; } = 4;
            public double BoltDiameterMm { get; set; } = 25.4;
            public double BoltLengthMm { get; set; } = 400.0;
            public string BoltGrade { get; set; } = string.Empty;

            /// <summary>Pattern: "perimeter" (default), "2x2", "3x3_no_center", "nxm", "nxm_no_center".</summary>
            public string BoltPattern { get; set; } = "perimeter";
            public int PatternNx { get; set; } = 0;
            public int PatternNy { get; set; } = 0;
            public double GaugeXMm { get; set; } = 0.0;
            public double GaugeYMm { get; set; } = 0.0;
        }

        public sealed class BoltOffsetMm
        {
            public double LocalX { get; set; }
            public double LocalY { get; set; }
            public BoltOffsetMm(double x, double y) { LocalX = x; LocalY = y; }
        }

        public sealed class BaseplateMetrics
        {
            public List<BoltOffsetMm> BoltPositions { get; set; } = new List<BoltOffsetMm>();
            public double PlateWeightKg { get; set; }
            public double BoltsWeightKg { get; set; }
            public double TotalSteelWeightKg { get; set; }
            public double GroutVolumeM3 { get; set; }
        }

        public static BaseplateMetrics Compute(BaseplateSpec spec)
        {
            double b = Math.Max(50.0, spec.PlateWidthMm);
            double l = Math.Max(50.0, spec.PlateLengthMm);
            double t = Math.Max(3.0, spec.PlateThicknessMm);

            double gx = spec.GaugeXMm > 10.0 ? spec.GaugeXMm : Math.Max(40.0, b - 100.0);
            double gy = spec.GaugeYMm > 10.0 ? spec.GaugeYMm : (spec.GaugeXMm > 10.0 ? spec.GaugeXMm : Math.Max(40.0, l - 100.0));

            var bolts = ComputeBoltPattern(spec, gx, gy);

            double plateVolM3 = (b / 1000.0) * (l / 1000.0) * (t / 1000.0);
            double plateKg = plateVolM3 * SteelDensityKgPerM3;

            double rM = (Math.Max(6.0, spec.BoltDiameterMm) / 2.0) / 1000.0;
            double boltLenM = Math.Max(50.0, spec.BoltLengthMm) / 1000.0;
            double singleBoltKg = Math.PI * rM * rM * boltLenM * SteelDensityKgPerM3;
            double boltsKg = bolts.Count * singleBoltKg;

            double groutVolM3 = spec.GroutThicknessMm > 0
                ? (b / 1000.0) * (l / 1000.0) * (spec.GroutThicknessMm / 1000.0)
                : 0.0;

            return new BaseplateMetrics
            {
                BoltPositions = bolts,
                PlateWeightKg = Math.Round(plateKg, 2),
                BoltsWeightKg = Math.Round(boltsKg, 2),
                TotalSteelWeightKg = Math.Round(plateKg + boltsKg, 2),
                GroutVolumeM3 = Math.Round(groutVolM3, 5)
            };
        }

        private static List<BoltOffsetMm> ComputeBoltPattern(BaseplateSpec spec, double gx, double gy)
        {
            var pts = new List<BoltOffsetMm>();
            string pat = (spec.BoltPattern ?? "perimeter").Trim().ToLowerInvariant();
            bool noCenter = pat.Contains("no_center") || pat.Contains("sin centro") || pat.Contains("perimeter");

            int nx = spec.PatternNx;
            int ny = spec.PatternNy;
            if (nx <= 0 || ny <= 0)
            {
                if (pat.StartsWith("3x3") || spec.BoltCount == 8) { nx = 3; ny = 3; noCenter = true; }
                else if (pat.StartsWith("2x2") || spec.BoltCount == 4) { nx = 2; ny = 2; }
                else if (spec.BoltCount == 6) { nx = 3; ny = 2; }
                else if (spec.BoltCount == 12) { nx = 4; ny = 4; noCenter = true; }
                else
                {
                    // Generic perimeter fallback for arbitrary even count
                    nx = Math.Max(2, (int)Math.Ceiling(spec.BoltCount / 4.0) + 1);
                    ny = Math.Max(2, (int)Math.Ceiling(spec.BoltCount / 2.0) - nx + 2);
                    noCenter = true;
                }
            }

            double hx = 0.5 * gx;
            double hy = 0.5 * gy;

            for (int ix = 0; ix < nx; ix++)
            {
                double tx = nx == 1 ? 0.0 : -1.0 + 2.0 * ix / (nx - 1);
                for (int iy = 0; iy < ny; iy++)
                {
                    double ty = ny == 1 ? 0.0 : -1.0 + 2.0 * iy / (ny - 1);
                    bool isInterior = ix > 0 && ix < nx - 1 && iy > 0 && iy < ny - 1;
                    if (noCenter && isInterior) continue;
                    pts.Add(new BoltOffsetMm(Math.Round(tx * hx, 1), Math.Round(ty * hy, 1)));
                }
            }

            return pts;
        }
    }
}
