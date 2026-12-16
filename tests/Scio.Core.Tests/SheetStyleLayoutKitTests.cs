using System.Collections.Generic;
using Scio.Abstractions;
using Xunit;

namespace Scio.Core.Tests
{
    public sealed class SheetStyleLayoutKitTests
    {
        [Fact]
        public void ShiftedTitleblockOrigin_NormalizesAndRoundTripsAccurately()
        {
            // Real ARQ-VF A1 titleblock shifted far from (0,0)
            var tb = new SheetBoxMm
            {
                MinX = 209926.0,
                MinY = -238216.0,
                MaxX = 209926.0 + 841.0,
                MaxY = -238216.0 + 594.0
            };

            var slot = SheetStyleLayoutKit.ToNormalizedSlot(tb, 210346.5, -237919.0, 827.0, 540.0, "main");
            Assert.Equal(0.5, slot.RelCenterX, 3);
            Assert.Equal(0.5, slot.RelCenterY, 3);
            Assert.True(slot.RelWidth > 0.95 && slot.RelWidth < 1.0);

            // Project same slot onto a standard (0,0) A1 sheet
            var stdA1 = new SheetBoxMm { MinX = 0, MinY = 0, MaxX = 841.0, MaxY = 594.0 };
            var (cx, cy) = SheetStyleLayoutKit.ToAbsoluteCenterMm(stdA1, slot.RelCenterX, slot.RelCenterY);
            Assert.Equal(420.5, cx, 1);
            Assert.Equal(297.0, cy, 1);
        }

        [Fact]
        public void ClassifyComposition_DetectsAllRealArchetypes()
        {
            Assert.Equal("empty", SheetStyleLayoutKit.ClassifyComposition(0, 0));
            Assert.Equal("schedule_only", SheetStyleLayoutKit.ClassifyComposition(0, 2));
            Assert.Equal("single_centered", SheetStyleLayoutKit.ClassifyComposition(1, 0));
            Assert.Equal("main_plus_keyplan", SheetStyleLayoutKit.ClassifyComposition(2, 0, new[] { 446000.0, 36000.0 }));
            Assert.Equal("multi_grid", SheetStyleLayoutKit.ClassifyComposition(5, 0));
        }

        [Fact]
        public void PlanBalancedGrid_FiveViews_ProducesThreeOverTwoCenteredWithoutOverlap()
        {
            var tb = new SheetBoxMm { MinX = 0, MinY = 0, MaxX = 841, MaxY = 594 };
            var usable = SheetStyleLayoutKit.ComputeUsableArea(tb, 12, 12, 12, 50);

            var items = new List<(string, double, double)>
            {
                ("v1", 170, 118.6),
                ("v2", 170, 118.6),
                ("v3", 170, 118.6),
                ("v4", 170, 118.6),
                ("v5", 170, 118.6)
            };

            var planned = SheetStyleLayoutKit.PlanBalancedGrid(usable, items, gapMm: 30.0);
            Assert.Equal(5, planned.Count);

            // Row 0 has 3 views, Row 1 has 2 views centered
            Assert.Equal(0, planned[0].Row);
            Assert.Equal(0, planned[1].Row);
            Assert.Equal(0, planned[2].Row);
            Assert.Equal(1, planned[3].Row);
            Assert.Equal(1, planned[4].Row);

            // Top row should be higher Y than bottom row
            Assert.True(planned[0].CenterYMm > planned[3].CenterYMm);

            // QA check: zero overlaps and all inside usable area
            var rects = new List<Rect2D>();
            foreach (var p in planned)
            {
                var b = SheetBoxMm.FromCenterSize(p.CenterXMm, p.CenterYMm, p.WidthMm, p.HeightMm);
                rects.Add(new Rect2D { Id = p.ItemId, MinX = b.MinX, MinY = b.MinY, MaxX = b.MaxX, MaxY = b.MaxY });
            }
            var qa = SheetStyleLayoutKit.CheckLayoutQa(usable, rects);
            Assert.True(qa.Passed);
        }

        [Fact]
        public void ChooseBestScale_PicksLargestReadableScaleAndFlagsOverflow()
        {
            // Model 30m x 18m (30000 x 18000 mm) into 800 x 500 mm slot -> 1:50 gives 600 x 360 mm (fits!)
            var (sc, fits) = SheetStyleLayoutKit.ChooseBestScale(30000, 18000, 800, 500, new[] { 25, 50, 100, 200 });
            Assert.True(fits);
            Assert.Equal(50, sc);

            // Model 300m x 200m into 800 x 500 mm with max scale 200 -> overflow
            var (sc2, fits2) = SheetStyleLayoutKit.ChooseBestScale(300000, 200000, 800, 500, new[] { 50, 100, 200 });
            Assert.False(fits2);
            Assert.Equal(200, sc2);
        }

        [Fact]
        public void FormatSheetNumber_And_ExtractTypeToken_WorkCleanly()
        {
            Assert.Equal("ARQ-HO-PD-1", SheetStyleLayoutKit.FormatSheetNumber("ARQ-{zone}-{type}-{seq}", "HO", "PD", 1));
            Assert.Equal("ARQ-AD-CD-03", SheetStyleLayoutKit.FormatSheetNumber("ARQ-{zone}-{type}-{seq}", "AD", "CD", 3, padWidth: 2));
            Assert.Equal("PD", SheetStyleLayoutKit.ExtractSheetTypeToken("ARQ-HO-PD-9"));
            Assert.Equal("3D", SheetStyleLayoutKit.ExtractSheetTypeToken("ARQ-RM-3D"));
            Assert.Equal("PDFC", SheetStyleLayoutKit.ExtractSheetTypeToken("ARQ-HO-PDFC-5"));
        }

        [Fact]
        public void CheckLayoutQa_FlagsTitleblockIntrusionAndOverlap()
        {
            var usable = new SheetBoxMm { MinX = 12, MinY = 50, MaxX = 829, MaxY = 582 };
            var rects = new List<Rect2D>
            {
                new Rect2D { Id = "vp1", MinX = 100, MinY = 20, MaxX = 300, MaxY = 200 }, // intrudes bottom strip (MinY=20 < 50)
                new Rect2D { Id = "vp2", MinX = 250, MinY = 100, MaxX = 450, MaxY = 300 } // overlaps vp1
            };

            var qa = SheetStyleLayoutKit.CheckLayoutQa(usable, rects);
            Assert.False(qa.Passed);
            Assert.Contains("vp1", qa.OutOfBoundsIds);
            Assert.Single(qa.OverlapPairs);
        }
    }
}
