using System;
using System.Collections.Generic;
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
    public sealed class Workflow4DAndMsProjectTests : IDisposable
    {
        private readonly string _tempDir;

        public Workflow4DAndMsProjectTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "sutra_4d_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public async Task CodeModeEngine_SupportsStringAndArrayLastIndexOf()
        {
            var reg = new ServerToolRegistry();
            var req = new ToolRequest
            {
                Tool = "scio_code_mode",
                Arguments = new JObject
                {
                    ["read_only"] = true,
                    ["code"] = @"
                        const p = '0.3.14.2';
                        const dot = p.lastIndexOf('.');
                        const parent = p.slice(0, dot);
                        const fromIdx = 'a.b.c.b'.lastIndexOf('b', 4);
                        const arrIdx = ['x', 'y', 'x', 'z'].lastIndexOf('x');
                        return { dot, parent, fromIdx, arrIdx };
                    "
                }
            };

            ToolResponse resp = await CodeModeTool.ExecuteAsync(reg, req, CancellationToken.None);
            Assert.True(resp.Ok);
            var obj = Assert.IsType<JObject>(resp.Data?["result"]);
            Assert.Equal(6, obj.Value<int>("dot"));
            Assert.Equal("0.3.14", obj.Value<string>("parent"));
            Assert.Equal(2, obj.Value<int>("fromIdx"));
            Assert.Equal(2, obj.Value<int>("arrIdx"));
        }

        [Fact]
        public async Task CodeModeTool_TryCall_ReturnsEnvelopeWithoutAborting()
        {
            var reg = new ServerToolRegistry();
            reg.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_test_ok",
                    Pack = "core",
                    ReadOnly = true,
                    Description = "Test ok tool",
                    InputSchema = JObject.Parse(@"{""type"":""object"",""additionalProperties"":true}")
                },
                (req, ct) => Task.FromResult(ToolResponse.Success(req.RequestId, new JObject { ["val"] = 42 }, "ok")));

            reg.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_test_fail",
                    Pack = "core",
                    ReadOnly = true,
                    Description = "Test failing tool",
                    InputSchema = JObject.Parse(@"{""type"":""object"",""additionalProperties"":true}")
                },
                (req, ct) => Task.FromResult(ToolResponse.Failure(req.RequestId, "boom", "simulated failure")));

            var req = new ToolRequest
            {
                Tool = "scio_code_mode",
                Arguments = new JObject
                {
                    ["read_only"] = true,
                    ["code"] = @"
                        const a = scio.tryCall('scio_test_ok', {});
                        const b = scio.tryCall('scio_test_fail', {});
                        return { a, b };
                    "
                }
            };

            ToolResponse resp = await CodeModeTool.ExecuteAsync(reg, req, CancellationToken.None);
            Assert.True(resp.Ok);
            var res = resp.Data?["result"] as JObject;
            Assert.NotNull(res);
            Assert.True(res!["a"]!.Value<bool>("ok"));
            Assert.Equal(42, res["a"]!["data"]!.Value<int>("val"));
            Assert.False(res["b"]!.Value<bool>("ok"));
            Assert.Contains("simulated failure", res["b"]!.Value<string>("error") ?? "");
        }

        [Fact]
        public void NavisAndMsProjectTools_AreRegisteredWithValidSchemasAndReadOnlyRules()
        {
            var reg = new ServerToolRegistry();
            var host = new McpStdioHost(reg);
            Assert.NotNull(host);

            // NW-01 DataSource
            var ds = reg.FindDescriptor("scio_navis_timeliner_datasource");
            Assert.NotNull(ds);
            Assert.Equal("navisworks", ds!.Pack);
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_navis_timeliner_datasource", new JObject { ["operation"] = "list" }));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_navis_timeliner_datasource", new JObject { ["operation"] = "edit_path" }));
            Assert.True(ArgumentValidator.Validate(ds, JObject.Parse("{\"operation\":\"field_map\",\"fields\":{\"user1\":\"Text1\",\"task_type\":\"Text2\"}}")).Ok);

            // NW-03, NW-04, NW-07
            var tl = reg.FindDescriptor("scio_navis_timeliner");
            Assert.NotNull(tl);
            Assert.True(ArgumentValidator.Validate(tl!, JObject.Parse("{\"operation\":\"update_task_type\",\"task_type\":\"Construcción\",\"simulation_start_appearance\":\"hidden\"}")).Ok);
            Assert.True(ArgumentValidator.Validate(tl!, JObject.Parse("{\"operation\":\"attach_selection\",\"task_path\":\"0.3.1\",\"selection_sets\":[\"Set A\",\"Set B\"],\"append\":true}")).Ok);
            Assert.True(ArgumentValidator.Validate(tl!, JObject.Parse("{\"operation\":\"auto_map\",\"parent_path\":\"0.3\",\"set_folder\":\"4D TAREAS\",\"dry_run\":true}")).Ok);

            // NW-05, NW-06
            var ss = reg.FindDescriptor("scio_navis_selection_sets");
            Assert.NotNull(ss);
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_navis_selection_sets", new JObject { ["operation"] = "inspect" }));
            Assert.True(ArgumentValidator.Validate(ss!, JObject.Parse("{\"operation\":\"select\",\"name\":\"Set A\",\"add_to_selection\":true}")).Ok);
            Assert.True(ArgumentValidator.Validate(ss!, JObject.Parse("{\"operation\":\"merge\",\"source_sets\":[\"Set A\",\"Set A [2]\"],\"target_name\":\"Set A Merged\"}")).Ok);
            Assert.True(ArgumentValidator.Validate(ss!, JObject.Parse("{\"operation\":\"create_folder\",\"folder\":\"4D TAREAS/03.20 PAIS\",\"dry_run\":true}")).Ok);
            Assert.True(ArgumentValidator.Validate(ss!, JObject.Parse("{\"operation\":\"create_from_tree\",\"folder\":\"4D TAREAS/03.20 PAIS\",\"name\":\"4.20.3 PAIS · Áreas Verdes\",\"tree_paths\":[[\"TOP-002\",\"*\",\"Vegetación\"]],\"on_exists\":\"error\",\"dry_run\":true}")).Ok);
            Assert.True(ArgumentValidator.Validate(ss!, JObject.Parse("{\"operation\":\"create_from_selection\",\"folder\":\"4D TAREAS/03.20 PAIS\",\"name\":\"Custom Sel\",\"on_exists\":\"replace\"}")).Ok);

            // BUG-04: scio_navis_search model_filter, timeout_ms, max_scanned, cancel
            var srch = reg.FindDescriptor("scio_navis_search");
            Assert.NotNull(srch);
            Assert.True(ArgumentValidator.Validate(srch!, JObject.Parse("{\"category\":\"Element\",\"property\":\"Level\",\"value_contains\":\"N1\",\"model_filter\":\"ADM\",\"timeout_ms\":5000,\"max_scanned\":10000}")).Ok);
            Assert.True(ArgumentValidator.Validate(srch!, JObject.Parse("{\"cancel\":true}")).Ok);

            // BUG-05: dry_run=true allowed under read_only=true
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_navis_selection_sets", JObject.Parse("{\"operation\":\"create_from_tree\",\"dry_run\":true}")));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_navis_selection_sets", JObject.Parse("{\"operation\":\"create_from_tree\",\"dry_run\":false}")));
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_navis_timeliner", JObject.Parse("{\"operation\":\"auto_map\",\"dry_run\":true}")));
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_msp_write_fields", JObject.Parse("{\"dry_run\":true}")));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_msp_write_fields", JObject.Parse("{\"dry_run\":false}")));

            // MSP-01..MSP-04
            Assert.NotNull(reg.FindDescriptor("scio_msp_read"));
            Assert.True(reg.FindDescriptor("scio_msp_read")!.ReadOnly);
            Assert.NotNull(reg.FindDescriptor("scio_msp_write_fields"));
            Assert.NotNull(reg.FindDescriptor("scio_msp_add_tasks"));
            Assert.NotNull(reg.FindDescriptor("scio_msp_export"));

            var packs = ToolPackResolver.ResolveActivePacks(new[] { "msproject" });
            Assert.Contains("msproject", packs);
            Assert.Contains("local", packs);
        }

        [Fact]
        public void MsProjectService_MspdiXml_ReadWriteAddAndExportRoundTrip()
        {
            string xmlPath = Path.Combine(_tempDir, "paita_sample.xml");
            File.WriteAllText(xmlPath, @"<?xml version=""1.0"" encoding=""UTF-8""?>
<Project xmlns=""http://schemas.microsoft.com/project"">
  <Name>Antepuerto Paita</Name>
  <StartDate>2014-01-01T07:00:00</StartDate>
  <FinishDate>2015-06-30T16:00:00</FinishDate>
  <Tasks>
    <Task><UID>0</UID><ID>0</ID><Name>Proyecto</Name><Summary>1</Summary><OutlineLevel>0</OutlineLevel></Task>
    <Task>
      <UID>10</UID><ID>1</ID><Name>03.01 ADM</Name><WBS>0.3.0</WBS><OutlineNumber>0.3.0</OutlineNumber>
      <OutlineLevel>2</OutlineLevel><Summary>1</Summary>
      <Start>2014-01-02T07:00:00</Start><Finish>2014-06-30T16:00:00</Finish>
    </Task>
    <Task>
      <UID>11</UID><ID>2</ID><Name>ESTRUCTURAS</Name><WBS>0.3.0.1</WBS><OutlineNumber>0.3.0.1</OutlineNumber>
      <OutlineLevel>3</OutlineLevel><Summary>0</Summary>
      <Start>2014-01-02T07:00:00</Start><Finish>2014-03-15T16:00:00</Finish>
      <PercentComplete>50</PercentComplete>
      <ExtendedAttribute><FieldID>188743731</FieldID><Value>4.1.1 ADM Estructuras</Value></ExtendedAttribute>
    </Task>
  </Tasks>
  <Resources>
    <Resource><UID>1</UID><ID>1</ID><Name>Cuadrilla Estructuras</Name><Type>1</Type></Resource>
  </Resources>
  <Assignments>
    <Assignment><UID>1</UID><TaskUID>11</TaskUID><ResourceUID>1</ResourceUID></Assignment>
  </Assignments>
</Project>");

            // 1. Read
            JObject readRes = MsProjectService.Read(new JObject
            {
                ["file_path"] = xmlPath,
                ["leaf_only"] = true
            });
            Assert.Equal("mspdi_xml", readRes.Value<string>("backend"));
            Assert.Equal(1, readRes.Value<int>("returned_tasks"));
            var task0 = readRes["tasks"]![0] as JObject;
            Assert.Equal(11, task0!.Value<int>("unique_id"));
            Assert.Equal("4.1.1 ADM Estructuras", task0["text_fields"]!.Value<string>("text1"));
            Assert.Equal("Cuadrilla Estructuras", task0.Value<string>("resource_names"));

            // 2. Write fields: dry_run -> token -> apply
            var writeArgs = new JObject
            {
                ["file_path"] = xmlPath,
                ["updates"] = new JArray
                {
                    new JObject
                    {
                        ["unique_id"] = 11,
                        ["fields"] = new JObject { ["Texto2"] = "Construcción" }
                    }
                },
                ["dry_run"] = true
            };
            JObject dryWrite = MsProjectService.WriteFields(writeArgs);
            Assert.True(dryWrite.Value<bool>("dry_run"));
            string token = dryWrite.Value<string>("confirmation_token")!;
            Assert.False(string.IsNullOrEmpty(token));

            writeArgs["dry_run"] = false;
            writeArgs["confirmation_token"] = token;
            JObject appliedWrite = MsProjectService.WriteFields(writeArgs);
            Assert.True(appliedWrite.Value<bool>("applied"));

            // Verify read-back
            JObject afterWrite = MsProjectService.Read(new JObject { ["file_path"] = xmlPath, ["leaf_only"] = true });
            Assert.Equal("Construcción", afterWrite["tasks"]![0]!["text_fields"]!.Value<string>("text2"));

            // 3. Add task copying dates from UID 11
            var addArgs = new JObject
            {
                ["file_path"] = xmlPath,
                ["tasks"] = new JArray
                {
                    new JObject
                    {
                        ["name"] = "ESTRUCTURAS [2]",
                        ["after_unique_id"] = 11,
                        ["fields"] = new JObject { ["text1"] = "4.1.1 ADM Estructuras [2]", ["text2"] = "Construcción" }
                    }
                },
                ["dry_run"] = true
            };
            JObject dryAdd = MsProjectService.AddTasks(addArgs);
            string addToken = dryAdd.Value<string>("confirmation_token")!;
            addArgs["dry_run"] = false;
            addArgs["confirmation_token"] = addToken;
            JObject appliedAdd = MsProjectService.AddTasks(addArgs);
            Assert.True(appliedAdd.Value<bool>("applied"));
            Assert.Equal(1, appliedAdd.Value<int>("added_count"));

            JObject afterAdd = MsProjectService.Read(new JObject { ["file_path"] = xmlPath, ["leaf_only"] = true });
            Assert.Equal(2, afterAdd.Value<int>("returned_tasks"));
            Assert.Equal("2014-01-02T07:00:00", afterAdd["tasks"]![1]!.Value<string>("start"));

            // 4. Export CSV (without touching user's real SQLite by setting load_to_sqlite=false)
            JObject expCsv = MsProjectService.Export(new JObject
            {
                ["file_path"] = xmlPath,
                ["format"] = "csv",
                ["load_to_sqlite"] = false
            });
            string csvPath = expCsv.Value<string>("csv_path")!;
            Assert.True(File.Exists(csvPath));
            Assert.Equal(3, expCsv.Value<int>("rows_exported"));
            try { File.Delete(csvPath); } catch { }
        }

        [Fact]
        public async Task AsyncJobManager_F7_PerToolTimeoutAndNonCancellableOvertimeTracking()
        {
            Assert.Equal(5400, AsyncJobManager.GetDefaultTimeoutSec("scio_ifc_batch"));
            Assert.Equal(AsyncJobManager.DefaultJobTimeoutSec, AsyncJobManager.GetDefaultTimeoutSec("scio_unknown_tool"));

            var reg = new ServerToolRegistry();
            reg.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_ifc_batch",
                    Pack = "interoperability",
                    TargetHost = "revit",
                    ReadOnly = false,
                    Description = "Batch IFC export",
                    InputSchema = JObject.Parse(@"{""type"":""object"",""additionalProperties"":true}")
                },
                (req, ct) => Task.FromResult(ToolResponse.Failure(req.RequestId, "timeout", "Simulated IPC deadline elapsed.")));

            int probeCalls = 0;
            reg.Jobs.OvertimePollIntervalMs = 25;
            reg.Jobs.ControlHealthProbeOverride = (pipe, ct) =>
            {
                int call = Interlocked.Increment(ref probeCalls);
                bool stillBusy = call <= 2;
                return Task.FromResult<ToolResponse?>(ToolResponse.Success("health", new JObject
                {
                    ["busy"] = stillBusy,
                    ["current_operation"] = stillBusy ? "scio_ifc_batch" : null
                }, "ok"));
            };

            JObject submitted = reg.Jobs.Submit(reg, new JObject
            {
                ["tool"] = "scio_ifc_batch",
                ["arguments"] = new JObject()
            });
            Assert.Equal(5400, submitted.Value<int>("job_timeout_sec"));
            string jobId = submitted.Value<string>("job_id")!;

            // Wait for overtime completion (should not fail on timeout).
            JObject? status = null;
            for (int i = 0; i < 40; i++)
            {
                status = reg.Jobs.Status(new JObject { ["job_id"] = jobId });
                string st = status.Value<string>("status") ?? "";
                if (st == "completed" || st == "failed") break;
                await Task.Delay(30);
            }

            Assert.NotNull(status);
            Assert.Equal("completed", status!.Value<string>("status"));
            Assert.True(status.Value<bool>("overtime"));
            Assert.True(status.Value<bool>("completed_after_timeout"));
            Assert.True(probeCalls >= 3);
        }

        [Fact]
        public void FileOpsTool_F9_ListHashAndStreamingCopyWithVerify()
        {
            string srcFile = Path.Combine(_tempDir, "model_sample.ifc");
            string dstFile = Path.Combine(_tempDir, "sub", "model_copy.ifc");
            File.WriteAllText(srcFile, "ISO-10303-21;\nHEADER;\nENDSEC;\nDATA;\nENDSEC;\nEND-ISO-10303-21;\n");

            // Read-only rules in ToolPackResolver
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_file_ops", JObject.Parse("{\"operation\":\"list\"}")));
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_file_ops", JObject.Parse("{\"operation\":\"hash\"}")));
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_file_ops", JObject.Parse("{\"operation\":\"copy\",\"dry_run\":true}")));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_file_ops", JObject.Parse("{\"operation\":\"copy\",\"dry_run\":false}")));

            // 1. list
            JObject listed = FileOpsTool.Handle(new JObject { ["operation"] = "list", ["path"] = _tempDir }, CancellationToken.None);
            Assert.Equal(1, listed.Value<int>("count"));

            // 2. hash
            JObject hashed = FileOpsTool.Handle(new JObject { ["operation"] = "hash", ["path"] = srcFile }, CancellationToken.None);
            string sha = hashed.Value<string>("hash")!;
            Assert.Equal(64, sha.Length);

            // 3. copy dry_run
            JObject dryCopy = FileOpsTool.Handle(new JObject
            {
                ["operation"] = "copy",
                ["source"] = srcFile,
                ["destination"] = dstFile,
                ["dry_run"] = true
            }, CancellationToken.None);
            Assert.True(dryCopy.Value<bool>("dry_run"));
            Assert.False(File.Exists(dstFile));

            // 4. copy with verify_hash
            JObject realCopy = FileOpsTool.Handle(new JObject
            {
                ["operation"] = "copy",
                ["source"] = srcFile,
                ["destination"] = dstFile,
                ["verify_hash"] = true
            }, CancellationToken.None);
            Assert.True(File.Exists(dstFile));
            Assert.True(realCopy["files"]![0]!.Value<bool>("verified"));
            Assert.Equal(sha, realCopy["files"]![0]!.Value<string>("destination_sha256"));

            // 5. destination_exists refusal without overwrite
            Assert.Throws<ToolRefusalException>(() => FileOpsTool.Handle(new JObject
            {
                ["operation"] = "copy",
                ["source"] = srcFile,
                ["destination"] = dstFile,
                ["overwrite"] = false
            }, CancellationToken.None));
        }
    }
}
