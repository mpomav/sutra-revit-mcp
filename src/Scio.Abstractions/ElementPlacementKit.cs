using System;
using System.Collections.Generic;

namespace Scio.Abstractions
{
    /*
     *   |  MURO  |   [===] ---> (al ambiente!)
     *   |  ARQ   |   cara trasera pegada, frente hacia afuera
     *
     *   "El origen de la familia miente; el bbox real nunca." — Marco (ACI, Paita)
     */
    /// <summary>
    /// Pure geometric helpers for T34 (vertical bbox anchor compensation) and
    /// T35 (nearest-wall orientation and back-face snap) in scio_create_elements.
    /// Unit-agnostic: callers pass consistent units (feet in Revit, mm in unit tests).
    /// </summary>
    public static class ElementPlacementKit
    {
        public const string AnchorOrigin = "origin";
        public const string AnchorBboxBottom = "bbox_bottom";
        public const string AnchorBboxCenter = "bbox_center";
        public const string AnchorBboxTop = "bbox_top";

        public sealed class WallSegment2D
        {
            public WallSegment2D(
                double x1,
                double y1,
                double x2,
                double y2,
                double zMin,
                double zMax,
                double halfWidth,
                string source = "")
            {
                X1 = x1;
                Y1 = y1;
                X2 = x2;
                Y2 = y2;
                ZMin = zMin;
                ZMax = zMax;
                HalfWidth = Math.Max(0.0, halfWidth);
                Source = source ?? string.Empty;
            }

            public double X1 { get; }
            public double Y1 { get; }
            public double X2 { get; }
            public double Y2 { get; }
            public double ZMin { get; }
            public double ZMax { get; }
            public double HalfWidth { get; }
            public string Source { get; }
        }

        public sealed class NearestWallResult
        {
            public NearestWallResult(
                WallSegment2D wall,
                double closestCenterX,
                double closestCenterY,
                double wallFaceX,
                double wallFaceY,
                double normalX,
                double normalY,
                double distanceToCenter,
                double distanceToFace)
            {
                Wall = wall;
                ClosestCenterX = closestCenterX;
                ClosestCenterY = closestCenterY;
                WallFaceX = wallFaceX;
                WallFaceY = wallFaceY;
                NormalX = normalX;
                NormalY = normalY;
                DistanceToCenter = distanceToCenter;
                DistanceToFace = distanceToFace;
            }

            public WallSegment2D Wall { get; }
            public double ClosestCenterX { get; }
            public double ClosestCenterY { get; }
            public double WallFaceX { get; }
            public double WallFaceY { get; }
            public double NormalX { get; }
            public double NormalY { get; }
            public double DistanceToCenter { get; }
            public double DistanceToFace { get; }
        }

        /// <summary>
        /// Normalizes an anchor string to one of: origin, bbox_bottom, bbox_center, bbox_top.
        /// Throws ArgumentException on unrecognized non-empty values.
        /// </summary>
        public static string NormalizeAnchor(string? anchor)
        {
            if (string.IsNullOrWhiteSpace(anchor))
                return AnchorOrigin;

            switch (anchor!.Trim().ToLowerInvariant())
            {
                case "origin":
                case "family_origin":
                    return AnchorOrigin;
                case "bbox_bottom":
                case "bottom":
                case "min":
                    return AnchorBboxBottom;
                case "bbox_center":
                case "center":
                case "middle":
                case "mid":
                    return AnchorBboxCenter;
                case "bbox_top":
                case "top":
                case "max":
                    return AnchorBboxTop;
                default:
                    throw new ArgumentException(
                        $"Unsupported anchor '{anchor}'. Expected 'origin', 'bbox_bottom', 'bbox_center', or 'bbox_top'.");
            }
        }

        /// <summary>
        /// Computes the Z shift to add to the placement origin so the chosen bounding-box anchor
        /// lands at the target Z elevation.
        /// originToMinZ = (measuredBboxMinZ - placedOriginZ),
        /// originToMaxZ = (measuredBboxMaxZ - placedOriginZ).
        /// </summary>
        public static double ComputeAnchorCompensation(string anchor, double originToMinZ, double originToMaxZ)
        {
            string norm = NormalizeAnchor(anchor);
            switch (norm)
            {
                case AnchorBboxBottom:
                    return -originToMinZ;
                case AnchorBboxCenter:
                    return -0.5 * (originToMinZ + originToMaxZ);
                case AnchorBboxTop:
                    return -originToMaxZ;
                default:
                    return 0.0;
            }
        }

        /// <summary>
        /// Finds the nearest wall segment within maxFaceDistance (distance from point to the wall's
        /// nearest face) and computes the outward unit normal pointing toward the room side of (px, py).
        /// Prefers walls whose vertical span [ZMin - zTolerance, ZMax + zTolerance] contains pz,
        /// falling back to all walls if none match vertically.
        /// </summary>
        public static NearestWallResult? FindNearestWall(
            double px,
            double py,
            double pz,
            IReadOnlyList<WallSegment2D> walls,
            double maxFaceDistance,
            double zTolerance = 0.5)
        {
            if (walls == null || walls.Count == 0 || maxFaceDistance < 0.0)
                return null;

            NearestWallResult? verticalMatch = FindNearestWallCore(px, py, pz, walls, maxFaceDistance, zTolerance, filterZ: true);
            if (verticalMatch != null)
                return verticalMatch;

            return FindNearestWallCore(px, py, pz, walls, maxFaceDistance, zTolerance, filterZ: false);
        }

        private static NearestWallResult? FindNearestWallCore(
            double px,
            double py,
            double pz,
            IReadOnlyList<WallSegment2D> walls,
            double maxFaceDistance,
            double zTolerance,
            bool filterZ)
        {
            NearestWallResult? best = null;
            double bestFaceDist = double.MaxValue;
            double bestCenterDist = double.MaxValue;

            for (int i = 0; i < walls.Count; i++)
            {
                var w = walls[i];
                if (filterZ && w.ZMax >= w.ZMin)
                {
                    if (pz < w.ZMin - zTolerance || pz > w.ZMax + zTolerance)
                        continue;
                }

                double dx = w.X2 - w.X1;
                double dy = w.Y2 - w.Y1;
                double lenSq = dx * dx + dy * dy;
                if (lenSq < 1e-10)
                    continue;

                double len = Math.Sqrt(lenSq);
                double t = ((px - w.X1) * dx + (py - w.Y1) * dy) / lenSq;
                if (t < 0.0) t = 0.0;
                else if (t > 1.0) t = 1.0;

                double cx = w.X1 + t * dx;
                double cy = w.Y1 + t * dy;
                double vx = px - cx;
                double vy = py - cy;
                double distCenter = Math.Sqrt(vx * vx + vy * vy);
                double distFace = Math.Max(0.0, distCenter - w.HalfWidth);

                if (distFace > maxFaceDistance)
                    continue;

                if (distFace < bestFaceDist - 1e-9 ||
                    (Math.Abs(distFace - bestFaceDist) <= 1e-9 && distCenter < bestCenterDist))
                {
                    // Unit normal strictly perpendicular to the wall segment.
                    double perpX = -dy / len;
                    double perpY = dx / len;

                    // Orient the normal toward the side of the wall where (px, py) lies.
                    double dot = vx * perpX + vy * perpY;
                    if (dot < -1e-9)
                    {
                        perpX = -perpX;
                        perpY = -perpY;
                    }

                    double faceX = cx + perpX * w.HalfWidth;
                    double faceY = cy + perpY * w.HalfWidth;

                    bestFaceDist = distFace;
                    bestCenterDist = distCenter;
                    best = new NearestWallResult(w, cx, cy, faceX, faceY, perpX, perpY, distCenter, distFace);
                }
            }

            return best;
        }

        /// <summary>
        /// Computes the signed CCW angle in radians (-pi, pi] to rotate vector (fromX, fromY)
        /// onto (toX, toY).
        /// </summary>
        public static double ComputeSignedAngleRad(double fromX, double fromY, double toX, double toY)
        {
            double fromLen = Math.Sqrt(fromX * fromX + fromY * fromY);
            double toLen = Math.Sqrt(toX * toX + toY * toY);
            if (fromLen < 1e-9 || toLen < 1e-9)
                return 0.0;

            double fx = fromX / fromLen;
            double fy = fromY / fromLen;
            double tx = toX / toLen;
            double ty = toY / toLen;

            double cross = fx * ty - fy * tx;
            double dot = fx * tx + fy * ty;
            return Math.Atan2(cross, dot);
        }

        /// <summary>
        /// Computes the scalar translation along (normalX, normalY) needed so the back-most
        /// corner of the XY bounding box [bbMinX..bbMaxX] x [bbMinY..bbMaxY] rests flush
        /// against the wall face point (wallFaceX, wallFaceY).
        /// </summary>
        public static double ComputeBackFaceSnapShift(
            double wallFaceX,
            double wallFaceY,
            double normalX,
            double normalY,
            double bbMinX,
            double bbMinY,
            double bbMaxX,
            double bbMaxY)
        {
            double wallFaceProj = wallFaceX * normalX + wallFaceY * normalY;
            double p00 = bbMinX * normalX + bbMinY * normalY;
            double p01 = bbMinX * normalX + bbMaxY * normalY;
            double p10 = bbMaxX * normalX + bbMinY * normalY;
            double p11 = bbMaxX * normalX + bbMaxY * normalY;
            double minBodyProj = Math.Min(Math.Min(p00, p01), Math.Min(p10, p11));
            return wallFaceProj - minBodyProj;
        }
    }
}
