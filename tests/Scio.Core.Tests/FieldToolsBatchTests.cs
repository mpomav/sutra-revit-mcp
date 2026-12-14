using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    public sealed class FieldToolsBatchTests
    {
        private static ServerToolRegistry CreateFullRegistry()
        {
            var registry = new ServerToolRegistry
            {
                MockMode = true,
                ActivePacks = ToolPackResolver.ResolveActivePacks(new[] { "all" })
            };
            _ = new McpStdioHost(registry, "full");
            return registry;
        }

        [Theory]
        [InlineData("Yes", true, 1)]
        [InlineData("YES", true, 1)]
        [InlineData("Sí", true, 1)]
        [InlineData("si", true, 1)]
        [InlineData("True", true, 1)]
        [InlineData("1", true, 1)]
        [InlineData("No", true, 0)]
        [InlineData("False", true, 0)]
        [InlineData("0", true, 0)]
        [InlineData("maybe", false, 0)]
        [InlineData("", false, 0)]
        public void YesNoValueParser_handles_bilingual_booleans(string raw, bool expectedOk, int expectedVal)
        {
            bool ok = YesNoValueParser.TryParse(raw, out int val);
            Assert.Equal(expectedOk, ok);
            if (expectedOk)
                Assert.Equal(expectedVal, val);
        }

        [Fact]
        public void ResolveSalidasFile_defaults_to_salidas_for_empty_or_relative_paths()
        {
            string defaultPath = ScioPaths.ResolveSalidasFile(null, "export_test.csv");
            Assert.StartsWith(ScioPaths.SalidasDir(), defaultPath, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("export_test.csv", defaultPath, StringComparison.OrdinalIgnoreCase);

            string relPath = ScioPaths.ResolveSalidasFile("my_table.csv", "fallback.csv");
            Assert.StartsWith(ScioPaths.SalidasDir(), relPath, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("my_table.csv", relPath, StringComparison.OrdinalIgnoreCase);

            string tempAbs = Path.Combine(Path.GetTempPath(), "sutra_test_abs.csv");
            string absPath = ScioPaths.ResolveSalidasFile(tempAbs, "fallback.csv");
            Assert.Equal(tempAbs, absPath);
        }

        [Fact]
        public void CadDiffTool_normalizes_symbols_dedupes_sheets_and_computes_changes()
        {
            Assert.Equal("4Ø5/8\" + 2Ø1/2\"", CadDiffTool.NormalizeCadText(@"{\fArial|b0;4%%C5/8""\P+ 2%%c1/2""}"));

            var baseline = new List<CadDiffTool.CadTextRecord>
            {
                new() { NormalizedText = "V-101 30x60", Layer = "EST-VIGAS", XMm = 1000, YMm = 1000 },
                new() { NormalizedText = "V-101 30x60", Layer = "EST-VIGAS", XMm = 50000, YMm = 1000 }, // duplicated sheet copy
                new() { NormalizedText = "C-01 40x40", Layer = "EST-COL", XMm = 2000, YMm = 2000 },
                new() { NormalizedText = "NOTA OLD", Layer = "NOTAS", XMm = 3000, YMm = 3000 }
            };
            var revised = new List<CadDiffTool.CadTextRecord>
            {
                new() { NormalizedText = "V-101 30x60", Layer = "EST-VIGAS", XMm = 1000, YMm = 1000 },
                new() { NormalizedText = "C-01 40x40", Layer = "EST-COL-REV", XMm = 2000, YMm = 2000 }, // moved layer
                new() { NormalizedText = "V-102 30x70", Layer = "EST-VIGAS", XMm = 4000, YMm = 1000 }   // added
            };

            var res = CadDiffTool.ComputeDiff("revA.dwg", baseline, "revB.dwg", revised);
            Assert.Equal(1, res.Summary.Value<int>("added_count"));
            Assert.Equal(1, res.Summary.Value<int>("removed_count"));
            Assert.Equal(1, res.Summary.Value<int>("layer_changed_count"));
            Assert.Equal(1, res.Summary["duplicate_sheets_baseline"]!.Value<int>("repeated_far_texts"));
        }

        [Fact]
        public async Task CadDiffTool_handles_csv_inputs_end_to_end()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "sutra_caddiff_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string csvA = Path.Combine(tmpDir, "a.csv");
                string csvB = Path.Combine(tmpDir, "b.csv");
                File.WriteAllText(csvA, "handle,space,kind,layer,x_mm,y_mm,height_mm,rot_deg,block,tag,text\n1,Model,TEXT,VIGAS,0,0,200,0,,,\"4%%C5/8\"\n2,Model,TEXT,NOTAS,100,0,200,0,,,OLD\n");
                File.WriteAllText(csvB, "handle,space,kind,layer,x_mm,y_mm,height_mm,rot_deg,block,tag,text\n1,Model,TEXT,VIGAS,0,0,200,0,,,\"4Ø5/8\"\n3,Model,TEXT,NOTAS,100,0,200,0,,,NEW\n");

                var summary = await CadDiffTool.HandleAsync(
                    null,
                    new JObject { ["baseline_csv"] = csvA, ["revised_csv"] = csvB },
                    CancellationToken.None,
                    outputDirOverride: tmpDir);

                Assert.Equal(1, summary.Value<int>("added_count"));
                Assert.Equal(1, summary.Value<int>("removed_count"));
                Assert.True(File.Exists(summary.Value<string>("csv_path")));
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        [Fact]
        public void SpatialRelateKit_handles_rests_on_pierces_and_1000x250_scale()
        {
            // Columns resting on footings
            var cols = new List<SpatialRelateKit.SpatialBox>
            {
                new() { Id = 1, Name = "Col 1", MinX = 0, MaxX = 400, MinY = 0, MaxY = 400, MinZ = 0, MaxZ = 3000 },
                new() { Id = 2, Name = "Col Floating", MinX = 5000, MaxX = 5400, MinY = 0, MaxY = 400, MinZ = 500, MaxZ = 3500 }
            };
            var footings = new List<SpatialRelateKit.SpatialBox>
            {
                new() { Id = 10, Name = "Footing 1", MinX = -300, MaxX = 700, MinY = -300, MaxY = 700, MinZ = -600, MaxZ = 0 }
            };

            var restRes = SpatialRelateKit.Evaluate(cols, footings, "rests_on", xyTolMm: 20, zTolMm: 50);
            Assert.Single(restRes.Pairs);
            Assert.Equal(1, restRes.Pairs[0].Source.Id);
            Assert.Equal(10, restRes.Pairs[0].Target.Id);
            Assert.Single(restRes.UnmatchedSources);
            Assert.Equal(2, restRes.UnmatchedSources[0].Id);

            // Performance benchmark: 1000 x 250 elements
            var bigSrc = new List<SpatialRelateKit.SpatialBox>(1000);
            for (int i = 0; i < 1000; i++)
                bigSrc.Add(new SpatialRelateKit.SpatialBox { Id = 1000 + i, MinX = i * 500, MaxX = i * 500 + 300, MinY = 0, MaxY = 300, MinZ = 0, MaxZ = 3000 });
            var bigTgt = new List<SpatialRelateKit.SpatialBox>(250);
            for (int j = 0; j < 250; j++)
                bigTgt.Add(new SpatialRelateKit.SpatialBox { Id = 5000 + j, MinX = j * 2000 - 100, MaxX = j * 2000 + 400, MinY = -100, MaxY = 400, MinZ = -500, MaxZ = 0 });

            var sw = Stopwatch.StartNew();
            var scaleRes = SpatialRelateKit.Evaluate(bigSrc, bigTgt, "rests_on", xyTolMm: 20, zTolMm: 50);
            sw.Stop();

            Assert.Equal(250, scaleRes.Pairs.Count);
            Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected fast sweep-and-prune, took {sw.ElapsedMilliseconds}ms");
        }

        [Fact]
        public async Task CadBeamPairingKit_pairs_parallel_lines_and_matches_labels()
        {
            var lines = new List<CadBeamPairingKit.LineSeg2D>
            {
                // Horizontal beam 300mm wide, 6000mm long
                new() { X1 = 0, Y1 = 0, X2 = 6000, Y2 = 0, Layer = "EST-VIGAS" },
                new() { X1 = 0, Y1 = 300, X2 = 6000, Y2 = 300, Layer = "EST-VIGAS" },
                // Vertical beam 400mm wide, 5000mm long
                new() { X1 = 10000, Y1 = 0, X2 = 10000, Y2 = 5000, Layer = "EST-VIGAS" },
                new() { X1 = 10400, Y1 = 0, X2 = 10400, Y2 = 5000, Layer = "EST-VIGAS" }
            };
            var labels = new List<CadBeamPairingKit.TextLabel2D>
            {
                new() { X = 3000, Y = 450, Text = "VP-101 (30x60)", Layer = "TEXTOS" },
                new() { X = 10200, Y = 2500, Text = "VS-202 (40x70)", Layer = "TEXTOS" }
            };

            var spans = CadBeamPairingKit.ExtractBeams(lines, labels, new CadBeamPairingKit.PairingOptions { LabelRegex = @"^V[PS]-" });
            Assert.Equal(2, spans.Count);
            var hBeam = spans.Single(s => s.Label.StartsWith("VP-101"));
            Assert.Equal(300.0, hBeam.WidthMm);
            Assert.Equal(6000.0, hBeam.LengthMm);

            string tmpDir = Path.Combine(Path.GetTempPath(), "sutra_beams_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                var toolRes = await CadBeamsFromLinesTool.HandleAsync(
                    null,
                    new JObject
                    {
                        ["lines"] = new JArray(
                            new JArray(0, 0, 6000, 0, "EST-VIGAS"),
                            new JArray(0, 300, 6000, 300, "EST-VIGAS")),
                        ["texts"] = new JArray(new JArray(3000, 400, "VP-101", "TEXTOS"))
                    },
                    CancellationToken.None,
                    outputDirOverride: tmpDir);

                Assert.Equal(1, toolRes.Value<int>("beams_total"));
                Assert.True(File.Exists(toolRes.Value<string>("csv_path")));
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        [Fact]
        public void ColumnRebarLayoutKit_computes_cases_A_B_C_and_perimeter_counts()
        {
            // Case A: base 90-deg hook + top lap splice, 3x2 = 6 bars
            var caseA = ColumnRebarLayoutKit.ComputeLongitudinalBars(new ColumnRebarLayoutKit.ColumnBarSpec
            {
                CenterXMm = 0, CenterYMm = 0, WidthXMm = 400, DepthYMm = 600,
                BottomZMm = 0, TopZMm = 3000,
                CountX = 3, CountY = 2,
                CasePreset = "A",
                BottomExtensionMm = 400, BottomHookLengthMm = 300,
                TopExtensionMm = 800
            });
            Assert.Equal(6, caseA.Count);
            Assert.All(caseA, b => Assert.Equal(3, b.PointsMm.Count)); // hook point + bottom + top
            Assert.All(caseA, b => Assert.Equal(-400.0, b.PointsMm[0].Z));
            Assert.All(caseA, b => Assert.Equal(3800.0, b.PointsMm[2].Z));

            // Case B: straight bottom + top lap splice, 3x3 = 8 bars
            var caseB = ColumnRebarLayoutKit.ComputeLongitudinalBars(new ColumnRebarLayoutKit.ColumnBarSpec
            {
                CenterXMm = 0, CenterYMm = 0, WidthXMm = 500, DepthYMm = 500,
                BottomZMm = 3000, TopZMm = 6000,
                CountX = 3, CountY = 3,
                CasePreset = "B",
                TopExtensionMm = 700
            });
            Assert.Equal(8, caseB.Count);
            Assert.All(caseB, b => Assert.Equal(2, b.PointsMm.Count));
            Assert.All(caseB, b => Assert.Equal(3700.0, b.TotalLengthMm));

            // Case C: straight bottom + top 90-deg inward hook, 2x2 = 4 bars
            var caseC = ColumnRebarLayoutKit.ComputeLongitudinalBars(new ColumnRebarLayoutKit.ColumnBarSpec
            {
                CenterXMm = 0, CenterYMm = 0, WidthXMm = 400, DepthYMm = 400,
                BottomZMm = 6000, TopZMm = 9000,
                CountX = 2, CountY = 2,
                CasePreset = "C",
                TopHookLengthMm = 250
            });
            Assert.Equal(4, caseC.Count);
            Assert.All(caseC, b => Assert.Equal(3, b.PointsMm.Count));
            Assert.All(caseC, b => Assert.Equal(3250.0, b.TotalLengthMm));
        }

        [Fact]
        public void New_cad_and_local_tools_are_registered_in_server_registry()
        {
            var registry = CreateFullRegistry();
            var tools = registry.ListVisibleTools().ToDictionary(t => t.Name);

            Assert.True(tools.ContainsKey("scio_cad_export_texts"));
            Assert.True(tools.ContainsKey("scio_cad_open"));
            Assert.True(tools.ContainsKey("scio_cad_close"));
            Assert.True(tools.ContainsKey("scio_cad_diff"));
            Assert.True(tools.ContainsKey("scio_cad_beams_from_lines"));
            Assert.True(SqliteIngestor.ShouldIngest("scio_cad_export_texts"));

            // T04 + Side-DB path param present on all CAD read tools
            foreach (string cadRead in new[] { "scio_cad_context", "scio_cad_censo", "scio_cad_texts", "scio_cad_entities", "scio_cad_export_texts" })
            {
                Assert.True(tools[cadRead].ReadOnly);
                Assert.NotNull(tools[cadRead].InputSchema["properties"]?["document"]);
                Assert.NotNull(tools[cadRead].InputSchema["properties"]?["path"]);
            }
            Assert.NotNull(tools["scio_cad_diff"].InputSchema["properties"]?["path_a"]);
            Assert.NotNull(tools["scio_cad_diff"].InputSchema["properties"]?["path_b"]);
        }

        [Fact]
        public void T02_T03_T05_T09_extended_spec_behaviors_work()
        {
            // T02: Unicode empty-set normalization and family grouping
            Assert.Equal("4Ø5/8\" @15", CadDiffTool.NormalizeCadText("4\u22055/8\" @15"));
            Assert.Equal("armado", CadDiffTool.ClassifyTextFamily("4Ø5/8\" @15"));
            Assert.Equal("secciones", CadDiffTool.ClassifyTextFamily("25x120"));
            Assert.Equal("etiquetas", CadDiffTool.ClassifyTextFamily("V-11"));
            Assert.Equal("notas", CadDiffTool.ClassifyTextFamily("DETALLE TIPICO DE ZAPATAS"));

            // T03: inside_xy + OverlapX/Y
            var a = new List<SpatialRelateKit.SpatialBox>
            {
                new() { Id = 1, MinX = 100, MaxX = 300, MinY = 100, MaxY = 300, MinZ = 0, MaxZ = 1000 }
            };
            var b = new List<SpatialRelateKit.SpatialBox>
            {
                new() { Id = 2, MinX = 0, MaxX = 500, MinY = 0, MaxY = 500, MinZ = -500, MaxZ = 0 }
            };
            var inside = SpatialRelateKit.Evaluate(a, b, "inside_xy", xyTolMm: 10, zTolMm: 50);
            Assert.Single(inside.Pairs);
            Assert.Equal(200.0, inside.Pairs[0].OverlapXMm);
            Assert.Equal(200.0, inside.Pairs[0].OverlapYMm);

            // T05: collinear merge & axis label propagation
            var lines = new List<CadBeamPairingKit.LineSeg2D>
            {
                // Two collinear 250mm-wide spans separated by 300mm column gap (should merge)
                new() { X1 = 0, Y1 = 0, X2 = 3000, Y2 = 0, Layer = "_vigas" },
                new() { X1 = 0, Y1 = 250, X2 = 3000, Y2 = 250, Layer = "_vigas" },
                new() { X1 = 3300, Y1 = 0, X2 = 6300, Y2 = 0, Layer = "_vigas" },
                new() { X1 = 3300, Y1 = 250, X2 = 6300, Y2 = 250, Layer = "_vigas" },
                // Distant span on same axis (gap 2000mm > MergeGapMm, should inherit label V11)
                new() { X1 = 8300, Y1 = 0, X2 = 11300, Y2 = 0, Layer = "_vigas" },
                new() { X1 = 8300, Y1 = 250, X2 = 11300, Y2 = 250, Layer = "_vigas" }
            };
            var labels = new List<CadBeamPairingKit.TextLabel2D>
            {
                new() { X = 1500, Y = 300, Text = "V11", Layer = "TEXTOS" }
            };
            var spans = CadBeamPairingKit.ExtractBeams(lines, labels, new CadBeamPairingKit.PairingOptions
            {
                TargetWidthsMm = new List<double> { 150, 250 },
                MergeCollinear = true,
                MergeGapMm = 600,
                PropagateLabels = true
            });
            Assert.Equal(2, spans.Count);
            Assert.All(spans, s => Assert.Equal("V11", s.Label));
            Assert.All(spans, s => Assert.Equal(250.0, s.WidthMm));

            // T09: scio_submit_job accepts both 'arguments' and 'args'
            var reg = CreateFullRegistry();
            var j1 = reg.Jobs.Submit(reg, new JObject { ["tool"] = "scio_audit_access", ["arguments"] = new JObject() });
            var j2 = reg.Jobs.Submit(reg, new JObject { ["tool"] = "scio_audit_access", ["args"] = new JObject(), ["timeout_sec"] = 300 });
            Assert.False(string.IsNullOrEmpty(j1.Value<string>("job_id")));
            Assert.False(string.IsNullOrEmpty(j2.Value<string>("job_id")));
        }

        [Fact]
        public void T12_DwgScaleHeuristic_detects_meters_in_millimeters_dwg_and_preserves_precision()
        {
            // DWG declares Millimeters, but texts are 0.25 and lines are 4.5 (drawn in meters!)
            var meterInMm = DwgScaleHeuristic.Analyze(
                "Millimeters",
                hasUnitsOverride: false,
                rawTextHeights: new[] { 0.15, 0.20, 0.25, 0.30, 0.25 },
                rawLineLengths: new[] { 1.41, 4.25, 6.0, 3.5 });
            Assert.Equal("m", meterInMm.SuspectedUnits);
            Assert.Equal(4, meterInMm.RecommendedDecimals);
            Assert.False(string.IsNullOrEmpty(meterInMm.Warning));

            // Proper mm DWG: texts are 200mm, lines are 4500mm -> no warning, 1 decimal
            var trueMm = DwgScaleHeuristic.Analyze(
                "Millimeters",
                hasUnitsOverride: false,
                rawTextHeights: new[] { 150.0, 200.0, 250.0 },
                rawLineLengths: new[] { 1410.0, 4250.0, 6000.0 });
            Assert.Null(trueMm.SuspectedUnits);
            Assert.Equal(1, trueMm.RecommendedDecimals);
            Assert.Null(trueMm.Warning);

            // Explicit override suppresses warning
            var overridden = DwgScaleHeuristic.Analyze(
                "Millimeters",
                hasUnitsOverride: true,
                rawTextHeights: new[] { 0.25 },
                rawLineLengths: new[] { 4.25 });
            Assert.Null(overridden.Warning);
        }

        [Fact]
        public async Task T16_CadModelMatchKit_fits_rigid_transform_extracts_columns_and_matches()
        {
            // Ground-truth rigid transform: rotate 30 deg + translate (+50000, -12000)
            double rad = 30.0 * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            (double X, double Y) GroundTruth(double cx, double cy) => (cos * cx - sin * cy + 50000.0, sin * cx + cos * cy - 12000.0);

            // Build 4 CAD column rectangles (400x400) + 1 missing in Revit
            var cadCenters = new[] { (0.0, 0.0), (6000.0, 0.0), (6000.0, 5000.0), (0.0, 5000.0), (12000.0, 5000.0) };
            var cadLines = new List<CadBeamPairingKit.LineSeg2D>();
            foreach (var (cx, cy) in cadCenters)
            {
                cadLines.Add(new() { X1 = cx - 200, Y1 = cy - 200, X2 = cx + 200, Y2 = cy - 200, Layer = "COL" });
                cadLines.Add(new() { X1 = cx + 200, Y1 = cy - 200, X2 = cx + 200, Y2 = cy + 200, Layer = "COL" });
                cadLines.Add(new() { X1 = cx + 200, Y1 = cy + 200, X2 = cx - 200, Y2 = cy + 200, Layer = "COL" });
                cadLines.Add(new() { X1 = cx - 200, Y1 = cy + 200, X2 = cx - 200, Y2 = cy - 200, Layer = "COL" });
            }

            var extractedCols = CadModelMatchKit.ExtractColumnCentroidsFromLines(cadLines);
            Assert.Equal(5, extractedCols.Count);

            var controlPairs = new JArray();
            var revitPts = new JArray();
            for (int i = 0; i < 4; i++)
            {
                var (rx, ry) = GroundTruth(cadCenters[i].Item1, cadCenters[i].Item2);
                // Add tiny 1.5 mm noise to test residual
                double noisyRx = rx + (i % 2 == 0 ? 1.5 : -1.0);
                revitPts.Add(new JArray(100 + i, noisyRx, ry, "C-40x40"));
                controlPairs.Add(new JObject
                {
                    ["cad_mm"] = new JArray(cadCenters[i].Item1, cadCenters[i].Item2),
                    ["revit_mm"] = new JArray(noisyRx, ry)
                });
            }
            // Add 1 extra column in Revit not in CAD
            revitPts.Add(new JArray(999, 90000.0, 90000.0, "C-EXTRA"));

            string tmpDir = Path.Combine(Path.GetTempPath(), "sutra_cadmatch_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                var cadLinesArr = new JArray(cadLines.Select(l => new JArray(l.X1, l.Y1, l.X2, l.Y2, l.Layer)));
                var res = await CadMatchToModelTool.HandleAsync(
                    null,
                    new JObject
                    {
                        ["mode"] = "columns",
                        ["control_pairs"] = controlPairs,
                        ["cad_lines"] = cadLinesArr,
                        ["revit_points"] = revitPts,
                        ["match_tolerance_mm"] = 100
                    },
                    CancellationToken.None,
                    outputDirOverride: tmpDir);

                Assert.True(res["transform"]!.Value<double>("rms_residual_mm") <= 5.0);
                Assert.Equal(30.0, res["transform"]!.Value<double>("angle_deg"), precision: 1);
                Assert.Equal(4, res.Value<int>("matched_count"));
                Assert.Equal(1, res.Value<int>("missing_in_revit_count"));
                Assert.Equal(1, res.Value<int>("extra_in_revit_count"));
                Assert.True(File.Exists(res.Value<string>("csv_path")));
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }

            // Verify registration
            var reg = CreateFullRegistry();
            Assert.Contains(reg.ListVisibleTools(), t => t.Name == "scio_cad_match_to_model");
        }

        [Fact]
        public void T02_handle_diff_detects_layer_rename_and_entity_movement()
        {
            var a = new List<CadDiffTool.CadTextRecord>
            {
                new() { Handle = "10A", Kind = "LINE", Layer = "EST-VIGAS", Length = 5.0, XMm = 10.0, YMm = 20.0, X0 = 7.5, Y0 = 20.0, X1 = 12.5, Y1 = 20.0 },
                new() { Handle = "10B", Kind = "LINE", Layer = "EST-COL", Length = 4.0, XMm = 30.0, YMm = 40.0, X0 = 28.0, Y0 = 40.0, X1 = 32.0, Y1 = 40.0 },
                new() { Handle = "10C", Kind = "TEXT", Layer = "NOTAS", XMm = 5.0, YMm = 5.0, NormalizedText = "V-101" }
            };
            var b = new List<CadDiffTool.CadTextRecord>
            {
                // Layer renamed only
                new() { Handle = "10A", Kind = "LINE", Layer = "- PRISMA -", Length = 5.0, XMm = 10.0, YMm = 20.0, X0 = 7.5, Y0 = 20.0, X1 = 12.5, Y1 = 20.0 },
                // Moved 2.5 units without changing length!
                new() { Handle = "10B", Kind = "LINE", Layer = "EST-COL", Length = 4.0, XMm = 32.5, YMm = 40.0, X0 = 30.5, Y0 = 40.0, X1 = 34.5, Y1 = 40.0 },
                // Identical
                new() { Handle = "10C", Kind = "TEXT", Layer = "NOTAS", XMm = 5.0, YMm = 5.0, NormalizedText = "V-101" }
            };

            Assert.True(CadDiffTool.CanUseHandleDiff(a, b, out double ratio));
            Assert.Equal(1.0, ratio);

            var res = CadDiffTool.ComputeHandleDiff("v2.csv", a, "v2f.csv", b, moveTol: 0.1);
            Assert.Equal(0, res.Summary.Value<int>("only_in_a"));
            Assert.Equal(0, res.Summary.Value<int>("only_in_b"));
            Assert.Equal(1, res.Summary.Value<int>("layer_changed"));
            Assert.Equal(1, res.Summary.Value<int>("moved"));
            Assert.Equal(1, res.Summary.Value<int>("unchanged"));
            Assert.False(res.Summary.Value<bool>("identical"));
        }

        [Fact]
        public void T17_SteelBaseplateKit_computes_garita_de_pago_plate_and_8_bolts()
        {
            // Garita de pago: 500x500x19 plate, 8 bolts 1" (25.4mm) x 423mm A193 B7, 3x3 sin centro, gramil 400mm, mortero 25mm
            var metrics = SteelBaseplateKit.Compute(new SteelBaseplateKit.BaseplateSpec
            {
                DetailId = "GA-BASE-01",
                PlateWidthMm = 500,
                PlateLengthMm = 500,
                PlateThicknessMm = 19,
                GroutThicknessMm = 25,
                BoltCount = 8,
                BoltDiameterMm = 25.4,
                BoltLengthMm = 423,
                BoltGrade = "A193 B7",
                BoltPattern = "3x3_no_center",
                GaugeXMm = 400,
                GaugeYMm = 400
            });

            Assert.Equal(8, metrics.BoltPositions.Count);
            Assert.DoesNotContain(metrics.BoltPositions, p => p.LocalX == 0 && p.LocalY == 0);
            // 0.5 * 0.5 * 0.019 * 7850 = 37.2875 kg
            Assert.InRange(metrics.PlateWeightKg, 37.2, 37.4);
            // 8 * pi * (0.0127)^2 * 0.423 * 7850 = 13.46 kg
            Assert.InRange(metrics.BoltsWeightKg, 13.3, 13.6);
            Assert.InRange(metrics.TotalSteelWeightKg, 50.5, 51.0);
        }
    }
}
