using System;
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
    public sealed class RoadmapPhases0To5Tests
    {
        private static string CreateTempDir(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"sutra_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        [Fact]
        public void Phase1_AuditLog_RecordsQueriesSummarizesAndExportsWithSha256()
        {
            string tmp = CreateTempDir("p1");
            try
            {
                string dbPath = Path.Combine(tmp, "test_local.db");
                string outDir = Path.Combine(tmp, "exports");

                var reg = new ServerToolRegistry { MockMode = true, ActiveProcedureRunId = "proc-test01" };
                var desc = new ToolDescriptor { Name = "scio_create_elements", Pack = "modeling", ReadOnly = false };
                var req = new ToolRequest
                {
                    Tool = "scio_create_elements",
                    Arguments = new JObject { ["dry_run"] = false, ["target_document"] = "Torre_A.rvt" }
                };
                var resp = ToolResponse.Success(
                    req.RequestId,
                    new JObject { ["created_ids"] = new JArray(101, 202, 303), ["document"] = "Torre_A.rvt" },
                    "Created 3 walls.",
                    VerificationStatus.Verified,
                    hostVerified: true);

                AuditLogTool.RecordFromDispatch(reg, req, resp, desc, elapsedMs: 42, dbPathOverride: dbPath);

                var qByEl = AuditLogTool.Handle(
                    new JObject { ["operation"] = "query", ["element_id"] = 202 },
                    CancellationToken.None,
                    dbPathOverride: dbPath);
                Assert.Equal(1, qByEl.Value<int>("count"));
                var first = (JObject)qByEl["entries"]![0]!;
                Assert.Equal("scio_create_elements", first.Value<string>("tool_name"));
                Assert.Equal("commit", first.Value<string>("mode"));
                Assert.True(first.Value<bool>("host_verified"));
                Assert.Equal(3, first.Value<int>("affected_count"));
                Assert.Equal("proc-test01", first.Value<string>("procedure_run_id"));

                var summary = AuditLogTool.Handle(
                    new JObject { ["operation"] = "summary" },
                    CancellationToken.None,
                    dbPathOverride: dbPath);
                Assert.Equal(1, summary.Value<int>("total_events"));
                Assert.Equal(1, summary.Value<int>("verified_commits"));
                Assert.Equal(3, summary.Value<int>("total_affected_elements"));

                var exp = AuditLogTool.Handle(
                    new JObject { ["operation"] = "export" },
                    CancellationToken.None,
                    dbPathOverride: dbPath,
                    outputDirOverride: outDir);
                Assert.True(File.Exists(exp.Value<string>("json_path")));
                Assert.True(File.Exists(exp.Value<string>("csv_path")));
                Assert.True(File.Exists(exp.Value<string>("sha256_path")));
                Assert.Equal(64, exp.Value<string>("json_sha256")!.Length);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        [Fact]
        public void Phase2_FirmBrain_DiscoversOverridesReadsValidatesAndBlocksTraversal()
        {
            string tmp = CreateTempDir("p2");
            try
            {
                string globalDir = Path.Combine(tmp, "global");
                string projectDir = Path.Combine(tmp, "project");
                Directory.CreateDirectory(globalDir);
                Directory.CreateDirectory(projectDir);

                File.WriteAllText(Path.Combine(globalDir, "bep-core.json"),
                    "{\"schema_version\":\"1.0\",\"name\":\"bep-core\",\"description\":\"Global BEP\",\"required_parameters\":{\"Walls\":[\"Mark\"]}}");
                File.WriteAllText(Path.Combine(projectDir, "bep-core.json"),
                    "{\"schema_version\":\"1.0\",\"name\":\"bep-core\",\"description\":\"Project Override BEP\",\"required_parameters\":{\"Walls\":[\"Mark\",\"FireRating\"]}}");

                var profiles = FirmBrainResourceProvider.DiscoverProfiles(globalDir, projectDir);
                Assert.Single(profiles);
                Assert.Equal("project", profiles[0].Scope);
                Assert.Equal("Project Override BEP", profiles[0].Description);

                Assert.True(FirmBrainResourceProvider.TryReadResource("sutra://standards/index", out var idx, out var idxErr, globalDir, projectDir));
                Assert.Null(idxErr);
                Assert.Contains("bep-core", idx!.Value<string>("text"));

                Assert.True(FirmBrainResourceProvider.TryReadResource("sutra://standards/bep-core", out var doc, out var docErr, globalDir, projectDir));
                Assert.Null(docErr);
                Assert.Contains("FireRating", doc!.Value<string>("text"));

                // Path traversal must be rejected
                Assert.True(FirmBrainResourceProvider.TryReadResource("sutra://standards/../../secrets", out var bad, out var badErr, globalDir, projectDir));
                Assert.Null(bad);
                Assert.NotNull(badErr);

                var val = FirmBrainResourceProvider.HandleTool(
                    new JObject { ["operation"] = "validate", ["profile"] = "bep-core" },
                    globalDir,
                    projectDir);
                Assert.True(val.Value<bool>("valid"));
                Assert.Empty((JArray)val["warnings"]!);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        [Fact]
        public void Phase3_Harness_EnforcesGateChecksAndExportsDossier()
        {
            string tmp = CreateTempDir("p3");
            try
            {
                string storePath = Path.Combine(tmp, "state.json");
                string dbPath = Path.Combine(tmp, "local.db");
                string dossierDir = Path.Combine(tmp, "dossiers");
                var reg = new ServerToolRegistry { MockMode = true };

                var started = ProcedureRunnerTool.Handle(
                    new JObject { ["operation"] = "start", ["procedure"] = "incremental_modeling_qa", ["enforce_gates"] = true },
                    CancellationToken.None,
                    storePathOverride: storePath,
                    registry: reg);
                string procId = started["procedure"]!.Value<string>("id")!;
                Assert.Equal(procId, reg.ActiveProcedureRunId);

                // Advancing without evidence must be refused
                Assert.Throws<ToolRefusalException>(() => ProcedureRunnerTool.Handle(
                    new JObject { ["operation"] = "advance", ["id"] = procId },
                    CancellationToken.None,
                    storePathOverride: storePath,
                    registry: reg));

                // Recording a failed gate without human signoff must still block advance
                ProcedureRunnerTool.Handle(
                    new JObject { ["operation"] = "record", ["id"] = procId, ["note"] = "2 new warnings", ["gate_passed"] = false },
                    CancellationToken.None,
                    storePathOverride: storePath);
                Assert.Throws<ToolRefusalException>(() => ProcedureRunnerTool.Handle(
                    new JObject { ["operation"] = "advance", ["id"] = procId },
                    CancellationToken.None,
                    storePathOverride: storePath,
                    registry: reg));

                // Explicit human signoff via decide unlocks advance
                ProcedureRunnerTool.Handle(
                    new JObject { ["operation"] = "decide", ["id"] = procId, ["choice"] = "proceed", ["rationale"] = "Approved by BIM Lead" },
                    CancellationToken.None,
                    storePathOverride: storePath);
                var advanced = ProcedureRunnerTool.Handle(
                    new JObject { ["operation"] = "advance", ["id"] = procId },
                    CancellationToken.None,
                    storePathOverride: storePath,
                    registry: reg);
                Assert.Equal(1, advanced["procedure"]!.Value<int>("current_step"));

                // Export dossier
                var dossier = ProcedureRunnerTool.Handle(
                    new JObject { ["operation"] = "export_dossier", ["id"] = procId },
                    CancellationToken.None,
                    storePathOverride: storePath,
                    dbPathOverride: dbPath,
                    dossierDirOverride: dossierDir);
                Assert.True(File.Exists(dossier.Value<string>("json_path")));
                Assert.True(File.Exists(dossier.Value<string>("markdown_path")));
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        [Fact]
        public void Phase4_WebBundle_ExportsManifestJsonAndOptionalGeometry()
        {
            string tmp = CreateTempDir("p4");
            try
            {
                string dbPath = Path.Combine(tmp, "web.db");
                string outDir = Path.Combine(tmp, "bundle");
                string fakeGlb = Path.Combine(tmp, "model.glb");
                File.WriteAllBytes(fakeGlb, new byte[] { 0x67, 0x6C, 0x54, 0x46, 0x02, 0x00, 0x00, 0x00 });

                // Seed DB with an audit_log event so scio_local.db exists with schema
                SqliteIngestor.RecordAuditEvent(new AuditLogEntry
                {
                    SessionId = "s1",
                    OsUser = "TEST\\engineer",
                    MachineName = "WS-01",
                    HostApp = "revit",
                    ToolName = "scio_create_elements",
                    Mode = "commit",
                    HostVerified = true,
                    Status = "ok"
                }, dbPath);

                var res = BiExportTool.Handle(
                    new JObject
                    {
                        ["operation"] = "export_web_bundle",
                        ["geometry_path"] = fakeGlb
                    },
                    CancellationToken.None,
                    dbPathOverride: dbPath,
                    outputDirOverride: outDir);

                Assert.Equal("export_web_bundle", res.Value<string>("operation"));
                Assert.Equal("geometry/model.glb", res.Value<string>("geometry_file"));
                Assert.True(File.Exists(res.Value<string>("manifest_path")));
                Assert.True(File.Exists(Path.Combine(outDir, "geometry", "model.glb")));

                var manifest = JObject.Parse(File.ReadAllText(res.Value<string>("manifest_path")!));
                Assert.Equal("sutra-web-bundle", manifest.Value<string>("format"));
                Assert.Equal(5, ((JArray)manifest["files"]!).Count);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        [Fact]
        public async Task Phase5_BatchQueue_EnforcesReadOnlyAndContinuesOnModelFailure()
        {
            string tmp = CreateTempDir("p5");
            try
            {
                var reg = new ServerToolRegistry();
                reg.RegisterServerTool(
                    new ToolDescriptor { Name = "scio_audit_model", Pack = "audit", ReadOnly = true },
                    (req, ct) =>
                    {
                        string doc = req.Arguments.Value<string>("target_document") ?? "";
                        if (doc.Contains("Broken", StringComparison.OrdinalIgnoreCase))
                            return Task.FromResult(ToolResponse.Failure(req.RequestId, "open_failed", "Simulated model failure"));
                        return Task.FromResult(ToolResponse.Success(req.RequestId, new JObject { ["warnings"] = 0 }, "OK"));
                    });
                reg.RegisterServerTool(
                    new ToolDescriptor { Name = "scio_delete_elements", Pack = "modeling", ReadOnly = false },
                    (req, ct) => Task.FromResult(ToolResponse.Success(req.RequestId, new JObject(), "Deleted")));

                // Mutating tool must be refused in unattended batch
                await Assert.ThrowsAsync<ToolRefusalException>(() => BatchQueueOrchestrator.HandleAsync(
                    reg,
                    new JObject
                    {
                        ["operation"] = "run",
                        ["models"] = new JArray("A.rvt"),
                        ["operations"] = new JArray("scio_delete_elements")
                    },
                    CancellationToken.None,
                    outputDirOverride: tmp));

                // Fault-tolerant batch across 2 models (1 fails, 1 succeeds)
                var res = await BatchQueueOrchestrator.HandleAsync(
                    reg,
                    new JObject
                    {
                        ["operation"] = "run",
                        ["continue_on_error"] = true,
                        ["models"] = new JArray("Broken.rvt", "Healthy.rvt"),
                        ["operations"] = new JArray("scio_audit_model")
                    },
                    CancellationToken.None,
                    outputDirOverride: tmp);

                Assert.Equal(2, res.Value<int>("models_total"));
                Assert.Equal(1, res.Value<int>("succeeded"));
                Assert.Equal(1, res.Value<int>("failed"));
                Assert.True(File.Exists(res.Value<string>("report_json")));
                Assert.True(File.Exists(res.Value<string>("report_md")));
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }
    }
}
