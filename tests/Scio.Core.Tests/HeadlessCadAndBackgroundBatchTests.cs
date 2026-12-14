using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    public sealed class HeadlessCadAndBackgroundBatchTests
    {
        [Fact]
        public async Task BatchQueue_AutoOpenAndAutoClose_OpensInBackgroundAndClosesOnFailure()
        {
            var registry = new ServerToolRegistry();
            var callLog = new List<(string Tool, JObject Args)>();

            var openSchema = new JObject { ["type"] = "object", ["additionalProperties"] = true };

            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_open_document", Pack = "core", ReadOnly = false, InputSchema = openSchema },
                (req, _) =>
                {
                    callLog.Add((req.Tool, (JObject)req.Arguments.DeepClone()));
                    return Task.FromResult(ToolResponse.Success(req.RequestId, new JObject
                    {
                        ["title"] = "TorreA_ARQ",
                        ["activated"] = req.Arguments["activate"]
                    }, "Opened."));
                });

            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_audit_model", Pack = "audit", ReadOnly = true, InputSchema = openSchema },
                (req, _) =>
                {
                    callLog.Add((req.Tool, (JObject)req.Arguments.DeepClone()));
                    return Task.FromResult(ToolResponse.Failure(req.RequestId, "simulated_err", "Simulated step failure"));
                });

            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_document_session", Pack = "core", ReadOnly = false, InputSchema = openSchema },
                (req, _) =>
                {
                    callLog.Add((req.Tool, (JObject)req.Arguments.DeepClone()));
                    return Task.FromResult(ToolResponse.Success(req.RequestId, new JObject { ["closed"] = true }, "Closed."));
                });

            string tempOut = Path.Combine(Path.GetTempPath(), "sutra_batch_bg_" + Guid.NewGuid().ToString("N"));
            try
            {
                var res = await BatchQueueOrchestrator.HandleAsync(registry, new JObject
                {
                    ["operation"] = "run",
                    ["auto_open"] = true,
                    ["auto_close"] = true,
                    ["detach"] = true,
                    ["models"] = new JArray(@"C:\fake\TorreA_ARQ.rvt"),
                    ["operations"] = new JArray("scio_audit_model")
                }, CancellationToken.None, tempOut);

                Assert.Equal(3, callLog.Count);
                Assert.Equal("scio_open_document", callLog[0].Tool);
                Assert.False(callLog[0].Args.Value<bool>("activate"));
                Assert.True(callLog[0].Args.Value<bool>("detach"));

                Assert.Equal("scio_audit_model", callLog[1].Tool);
                Assert.Equal("TorreA_ARQ", callLog[1].Args.Value<string>("target_document"));

                Assert.Equal("scio_document_session", callLog[2].Tool);
                Assert.Equal("close", callLog[2].Args.Value<string>("action"));
                Assert.Equal("TorreA_ARQ", callLog[2].Args.Value<string>("title"));
                Assert.False(callLog[2].Args.Value<bool>("save_modified"));

                Assert.True(File.Exists(res.Value<string>("report_json")));
                Assert.True(File.Exists(res.Value<string>("report_md")));
            }
            finally
            {
                if (Directory.Exists(tempOut)) Directory.Delete(tempOut, true);
            }
        }

        [Fact]
        public void HeadlessCad_ParseRawExtractionTsv_ScalesUnitsAndStripsMText()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "sutra_cad_tsv_" + Guid.NewGuid().ToString("N") + ".tsv");
            try
            {
                var tsv = string.Join("\n", new[]
                {
                    "META\tINSUNITS\t6",
                    "LAYER\tA-WALL",
                    "LAYER\tS-GRID",
                    "SEG\tS-GRID\t0.0\t0.0\t10.0\t0.0",
                    "SEG\tA-WALL\t1.0\t2.0\t5.0\t2.0",
                    "BLK\tDOOR_90\tA-DOOR\t3.0\t2.0\t90.0\t1.0\t1.0\tMARK=D01||WIDTH=900||",
                    "TXT\tMTEXT\tA-ANNO\t2.5\t3.5\t0.25\t{\\fArial|b0;SALA DE JUNTAS\\PNIVEL 01}"
                });
                File.WriteAllText(tmp, tsv, Encoding.UTF8);

                JObject snap = HeadlessCadTool.ParseRawExtractionTsv(tmp, @"C:\cads\N01.dwg", unitOverride: null);
                Assert.Equal("m", snap.Value<string>("unit"));
                Assert.Equal(1000.0, snap.Value<double>("scale_to_mm"));
                Assert.Equal(2, snap["summary"]!.Value<int>("lines_count"));
                Assert.Equal(1, snap["summary"]!.Value<int>("blocks_count"));
                Assert.Equal(1, snap["summary"]!.Value<int>("texts_count"));

                var seg0 = (JObject)snap["lines"]![0]!;
                Assert.Equal(10000.0, seg0.Value<double>("x2_mm"));

                var blk0 = (JObject)snap["blocks"]![0]!;
                Assert.Equal("DOOR_90", blk0.Value<string>("name"));
                Assert.Equal(3000.0, blk0.Value<double>("x_mm"));
                Assert.Equal("D01", blk0["attributes"]!.Value<string>("MARK"));

                var txt0 = (JObject)snap["texts"]![0]!;
                Assert.Equal("SALA DE JUNTAS NIVEL 01", txt0.Value<string>("text"));
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }

        [Fact]
        public async Task CadRevitDiff_AuditPlanAndApply_EnforcesTokenAndUpdatesInBackground()
        {
            var registry = new ServerToolRegistry();
            var calls = new List<(string Tool, JObject Args)>();

            var openSchema = new JObject { ["type"] = "object", ["additionalProperties"] = true };

            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_open_document", Pack = "core", ReadOnly = false, InputSchema = openSchema },
                (req, _) =>
                {
                    calls.Add((req.Tool, (JObject)req.Arguments.DeepClone()));
                    return Task.FromResult(ToolResponse.Success(req.RequestId, new JObject { ["title"] = "Edificio_ARQ" }, "Opened."));
                });

            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_cad_relink", Pack = "cad_ifc", ReadOnly = false, InputSchema = openSchema },
                (req, _) =>
                {
                    calls.Add((req.Tool, (JObject)req.Arguments.DeepClone()));
                    return Task.FromResult(ToolResponse.Success(req.RequestId, new JObject { ["committed"] = true }, "Relinked."));
                });

            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_save_document", Pack = "core", ReadOnly = false, InputSchema = openSchema },
                (req, _) =>
                {
                    calls.Add((req.Tool, (JObject)req.Arguments.DeepClone()));
                    return Task.FromResult(ToolResponse.Success(req.RequestId, new JObject { ["path"] = req.Arguments["save_as_path"] }, "Saved."));
                });

            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_document_session", Pack = "core", ReadOnly = false, InputSchema = openSchema },
                (req, _) =>
                {
                    calls.Add((req.Tool, (JObject)req.Arguments.DeepClone()));
                    return Task.FromResult(ToolResponse.Success(req.RequestId, new JObject { ["closed"] = true }, "Closed."));
                });

            var cadSnap = new JObject
            {
                ["lines"] = new JArray
                {
                    new JObject { ["layer"] = "S-GRID", ["x1_mm"] = 0, ["y1_mm"] = 0, ["x2_mm"] = 10000, ["y2_mm"] = 0 },
                    new JObject { ["layer"] = "S-GRID", ["x1_mm"] = 0, ["y1_mm"] = 5100, ["x2_mm"] = 10000, ["y2_mm"] = 5100 }, // shifted +100mm
                    new JObject { ["layer"] = "A-WALL", ["x1_mm"] = 0, ["y1_mm"] = 0, ["x2_mm"] = 4000, ["y2_mm"] = 0 },
                    new JObject { ["layer"] = "A-WALL", ["x1_mm"] = 4000, ["y1_mm"] = 0, ["x2_mm"] = 4000, ["y2_mm"] = 3000 } // new in CAD
                },
                ["blocks"] = new JArray
                {
                    new JObject { ["name"] = "CHAIR", ["layer"] = "A-FURN", ["x_mm"] = 2000, ["y_mm"] = 1500, ["rot_deg"] = 0 }
                },
                ["texts"] = new JArray
                {
                    new JObject { ["layer"] = "A-ANNO", ["x_mm"] = 1000, ["y_mm"] = 1000, ["text"] = "OFICINA 101" }
                }
            };

            var revitSnap = new JObject
            {
                ["grids"] = new JArray
                {
                    new JObject { ["id"] = 101, ["name"] = "A", ["x1_mm"] = 0, ["y1_mm"] = 0, ["x2_mm"] = 10000, ["y2_mm"] = 0 },
                    new JObject { ["id"] = 102, ["name"] = "B", ["x1_mm"] = 0, ["y1_mm"] = 5000, ["x2_mm"] = 10000, ["y2_mm"] = 5000 }
                },
                ["walls"] = new JArray
                {
                    new JObject { ["id"] = 201, ["type_name"] = "Basic 150", ["x1_mm"] = 0, ["y1_mm"] = 0, ["x2_mm"] = 4000, ["y2_mm"] = 0 }
                },
                ["families"] = new JArray
                {
                    new JObject { ["id"] = 301, ["category"] = "Furniture", ["family_name"] = "Chair", ["type_name"] = "Std", ["x_mm"] = 2000, ["y_mm"] = 1500, ["rot_deg"] = 0 }
                },
                ["texts"] = new JArray
                {
                    new JObject { ["id"] = 401, ["view"] = "Level 1", ["x_mm"] = 1000, ["y_mm"] = 1000, ["text"] = "OFICINA 101" }
                },
                ["cad_links"] = new JArray
                {
                    new JObject { ["link_type_id"] = 501, ["name"] = "N01_ARQ.dwg", ["path"] = @"C:\old\N01_ARQ.dwg", ["status"] = "Loaded" }
                }
            };

            string tempOut = Path.Combine(Path.GetTempPath(), "sutra_diff_" + Guid.NewGuid().ToString("N"));
            try
            {
                // 1. Audit
                var auditRes = await CadRevitDiffTool.HandleAsync(registry, new JObject
                {
                    ["operation"] = "audit",
                    ["pairs"] = new JArray
                    {
                        new JObject
                        {
                            ["dwg_path"] = @"C:\new\N01_ARQ.dwg",
                            ["rvt_path"] = @"C:\models\Edificio_ARQ.rvt",
                            ["tolerance_mm"] = 25,
                            ["cad_snapshot"] = cadSnap,
                            ["revit_snapshot"] = revitSnap
                        }
                    }
                }, CancellationToken.None, tempOut);

                string auditId = auditRes.Value<string>("audit_id")!;
                Assert.False(string.IsNullOrWhiteSpace(auditId));
                Assert.True(File.Exists(auditRes.Value<string>("report_json")));
                Assert.True(File.Exists(auditRes.Value<string>("report_md")));

                var pairSum = (JObject)auditRes["pairs_summary"]![0]!["summary"]!;
                Assert.Equal(1, pairSum.Value<int>("grids_matched"));
                Assert.Equal(1, pairSum.Value<int>("grids_moved"));
                Assert.Equal(1, pairSum.Value<int>("walls_matched"));
                Assert.Equal(1, pairSum.Value<int>("walls_cad_only"));
                Assert.Equal(1, pairSum.Value<int>("blocks_matched"));
                Assert.Equal(1, pairSum.Value<int>("texts_matched"));
                Assert.Equal("outdated_path", pairSum.Value<string>("cad_link_status"));

                // 2. Apply without token must fail closed
                await Assert.ThrowsAsync<ToolRefusalException>(() =>
                    CadRevitDiffTool.HandleAsync(registry, new JObject
                    {
                        ["operation"] = "apply_update",
                        ["audit_id"] = auditId
                    }, CancellationToken.None, tempOut));

                // 3. Plan update
                var planRes = await CadRevitDiffTool.HandleAsync(registry, new JObject
                {
                    ["operation"] = "plan_update",
                    ["audit_id"] = auditId,
                    ["actions"] = new JArray("relink_cad")
                }, CancellationToken.None, tempOut);

                string token = planRes.Value<string>("confirmation_token")!;
                Assert.StartsWith("sutra-upd-", token);

                // 4. Apply update with token
                var applyRes = await CadRevitDiffTool.HandleAsync(registry, new JObject
                {
                    ["operation"] = "apply_update",
                    ["audit_id"] = auditId,
                    ["confirmation_token"] = token
                }, CancellationToken.None, tempOut);

                Assert.Equal(1, applyRes.Value<int>("models_updated"));
                Assert.Equal(0, applyRes.Value<int>("models_failed"));

                Assert.Equal("scio_open_document", calls[0].Tool);
                Assert.False(calls[0].Args.Value<bool>("activate"));
                Assert.False(calls[0].Args.Value<bool>("detach"));

                Assert.Equal("scio_cad_relink", calls[1].Tool);
                Assert.Equal(501L, calls[1].Args.Value<long>("link_type_id"));
                Assert.Equal(@"C:\new\N01_ARQ.dwg", calls[1].Args.Value<string>("new_dwg_path"));

                Assert.Equal("scio_save_document", calls[2].Tool);
                Assert.Equal(@"C:\models\Edificio_ARQ_updated.rvt", calls[2].Args.Value<string>("save_as_path"));

                Assert.Equal("scio_document_session", calls[3].Tool);
                Assert.Equal("close", calls[3].Args.Value<string>("action"));
            }
            finally
            {
                if (Directory.Exists(tempOut)) Directory.Delete(tempOut, true);
            }
        }
    }
}
