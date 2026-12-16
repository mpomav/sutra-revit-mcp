using System;
using System.Collections.Generic;
using Scio.Abstractions;
using Xunit;

namespace Scio.Core.Tests
{
    public sealed class ElementPlacementKitTests
    {
        [Fact]
        public void T34_AnchorCompensation_SimplexHornStrobe_2032mmOffset()
        {
            // Real ACI field case: Horn_Strobe Simplex has its origin 2032 mm below the body (body height 150 mm).
            // Placed at targetZ = 1500 mm -> raw bbox landed at [3532, 3682], so originToMin = +2032, originToMax = +2182.
            double originToMinMm = 2032.0;
            double originToMaxMm = 2182.0;

            Assert.Equal(0.0, ElementPlacementKit.ComputeAnchorCompensation("origin", originToMinMm, originToMaxMm), 3);
            Assert.Equal(-2032.0, ElementPlacementKit.ComputeAnchorCompensation("bbox_bottom", originToMinMm, originToMaxMm), 3);
            Assert.Equal(-2107.0, ElementPlacementKit.ComputeAnchorCompensation("bbox_center", originToMinMm, originToMaxMm), 3);
            Assert.Equal(-2182.0, ElementPlacementKit.ComputeAnchorCompensation("bbox_top", originToMinMm, originToMaxMm), 3);

            // Verify resulting bbox_bottom lands exactly at 1500 mm
            double newOriginZ = 1500.0 + ElementPlacementKit.ComputeAnchorCompensation("bbox_bottom", originToMinMm, originToMaxMm);
            double newBboxBottom = newOriginZ + originToMinMm;
            Assert.Equal(1500.0, newBboxBottom, 3);
        }

        [Fact]
        public void T34_NormalizeAnchor_HandlesAliasesAndRejectsInvalid()
        {
            Assert.Equal("origin", ElementPlacementKit.NormalizeAnchor(null));
            Assert.Equal("origin", ElementPlacementKit.NormalizeAnchor(""));
            Assert.Equal("bbox_bottom", ElementPlacementKit.NormalizeAnchor("bottom"));
            Assert.Equal("bbox_center", ElementPlacementKit.NormalizeAnchor("middle"));
            Assert.Equal("bbox_top", ElementPlacementKit.NormalizeAnchor("TOP"));
            Assert.Throws<ArgumentException>(() => ElementPlacementKit.NormalizeAnchor("invalid_anchor"));
        }

        [Fact]
        public void T35_FindNearestWall_OrientsNormalTowardRoomAndComputesFace()
        {
            // Horizontal wall along X from (0,0) to (5000,0), thickness 200 mm (halfWidth=100 mm), Z=[0, 3000].
            var walls = new List<ElementPlacementKit.WallSegment2D>
            {
                new ElementPlacementKit.WallSegment2D(0, 0, 5000, 0, 0, 3000, 100, "ARQ-007")
            };

            // Equipment placed 350 mm south of wall center (250 mm from south face).
            var hit = ElementPlacementKit.FindNearestWall(2000, -350, 1500, walls, maxFaceDistance: 1500, zTolerance: 300);
            Assert.NotNull(hit);
            Assert.Equal(0.0, hit!.NormalX, 6);
            Assert.Equal(-1.0, hit.NormalY, 6);
            Assert.Equal(2000.0, hit.WallFaceX, 3);
            Assert.Equal(-100.0, hit.WallFaceY, 3);
            Assert.Equal(250.0, hit.DistanceToFace, 3);
            Assert.Equal("ARQ-007", hit.Wall.Source);
        }

        [Fact]
        public void T35_FindNearestWall_PrefersMatchingVerticalLevelBand()
        {
            var walls = new List<ElementPlacementKit.WallSegment2D>
            {
                // Level 1 wall closer in XY, but Z=[0, 3000]
                new ElementPlacementKit.WallSegment2D(0, 0, 5000, 0, 0, 3000, 100, "L1"),
                // Level 2 wall slightly further in XY, Z=[3000, 6000]
                new ElementPlacementKit.WallSegment2D(0, 500, 5000, 500, 3000, 6000, 100, "L2")
            };

            var hit = ElementPlacementKit.FindNearestWall(2000, 150, 4500, walls, maxFaceDistance: 1500, zTolerance: 300);
            Assert.NotNull(hit);
            Assert.Equal("L2", hit!.Wall.Source);
            Assert.Equal(-1.0, hit.NormalY, 6); // Point at y=150 is south of wall at y=500
        }

        [Fact]
        public void T35_FindNearestWall_RespectsMaxFaceDistance()
        {
            var walls = new List<ElementPlacementKit.WallSegment2D>
            {
                new ElementPlacementKit.WallSegment2D(0, 0, 5000, 0, 0, 3000, 100, "ARQ")
            };

            // 2000 mm from center => 1900 mm from face > 1500 mm limit
            var hit = ElementPlacementKit.FindNearestWall(2000, 2000, 1500, walls, maxFaceDistance: 1500, zTolerance: 300);
            Assert.Null(hit);
        }

        [Fact]
        public void T35_SignedAngleAndBackFaceSnapShift()
        {
            // Facing +Y (0, 1) rotating to face +X (1, 0) => -90 deg (-pi/2)
            double radToEast = ElementPlacementKit.ComputeSignedAngleRad(0, 1, 1, 0);
            Assert.Equal(-Math.PI / 2.0, radToEast, 6);

            // Facing +Y (0, 1) rotating to face -X (-1, 0) => +90 deg (+pi/2)
            double radToWest = ElementPlacementKit.ComputeSignedAngleRad(0, 1, -1, 0);
            Assert.Equal(Math.PI / 2.0, radToWest, 6);

            // Wall face at x=100, normal=(1, 0). Device bbox X=[300, 380] (back face is 200 mm off wall).
            // Shift along +X must be -200 mm to sit flush against x=100.
            double shift = ElementPlacementKit.ComputeBackFaceSnapShift(
                wallFaceX: 100, wallFaceY: 2000,
                normalX: 1, normalY: 0,
                bbMinX: 300, bbMinY: 1950, bbMaxX: 380, bbMaxY: 2050);
            Assert.Equal(-200.0, shift, 3);
        }

        [Fact]
        public void T39_StripXrefPrefix_RemovesBoundAndLiveXrefPrefixes()
        {
            Assert.Equal("E-POWR-EQPM", CadXrefNormalizer.StripXrefPrefix("XREF-IEG 0611$0$E-POWR-EQPM"));
            Assert.Equal("E-POWR-EQPM", CadXrefNormalizer.StripXrefPrefix("XREF-IEG 1026$0$E-POWR-EQPM"));
            Assert.Equal("A-WALL", CadXrefNormalizer.StripXrefPrefix("XREF-ARQ 01|A-WALL"));
            Assert.Equal("C-DOOR", CadXrefNormalizer.StripXrefPrefix("Base$0$Sub$1$C-DOOR"));
            Assert.Equal("E-POWR-EQPM", CadXrefNormalizer.StripXrefPrefix("E-POWR-EQPM"));
            Assert.Equal(string.Empty, CadXrefNormalizer.StripXrefPrefix(null));
        }
    }
}
