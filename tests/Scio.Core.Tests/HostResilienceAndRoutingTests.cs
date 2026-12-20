using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Ipc;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    [Collection("ProcessState")]
    public sealed class HostResilienceAndRoutingTests : IDisposable
    {
        private readonly string _root;
        private readonly string _revitDir;
        private readonly string _cadDir;
        private readonly string _settingsPath;
        private readonly HashSet<int> _alive = new HashSet<int>();

        public HostResilienceAndRoutingTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "sutra-resilience-" + Guid.NewGuid().ToString("N"));
            _revitDir = Path.Combine(_root, "revit");
            _cadDir = Path.Combine(_root, "cad");
            _settingsPath = Path.Combine(_root, "settings.json");
            Directory.CreateDirectory(_revitDir);
            Directory.CreateDirectory(_cadDir);

            SessionRegistry.DirectoryOverride = _revitDir;
            SessionRegistry.LivenessProbe = pid => { lock (_alive) return _alive.Contains(pid); };

            CadSessionRegistry.DirectoryOverride = _cadDir;
            CadSessionRegistry.LivenessProbe = pid => { lock (_alive) return _alive.Contains(pid); };

            SutraSettings.SettingsPathOverride = _settingsPath;
        }

        public void Dispose()
        {
            SessionRegistry.DirectoryOverride = null;
            SessionRegistry.LivenessProbe = null;
            CadSessionRegistry.DirectoryOverride = null;
            CadSessionRegistry.LivenessProbe = null;
            SutraSettings.SettingsPathOverride = null;
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, true);
            }
            catch { }
        }

        private void PublishRevit(int year, int pid)
        {
            var o = new JObject
            {
                ["pipe_name"] = $"scio-revit-v4-test-{year}-{pid}",
                ["pid"] = pid,
                ["revit_year"] = year,
                ["version"] = "1.5.2",
                ["contract_hash"] = "test-hash"
            };
            File.WriteAllText(Path.Combine(_revitDir, $"revit-{year}-{pid}.json"), o.ToString());
            lock (_alive) _alive.Add(pid);
        }

        private void PublishNavis(string year, int pid)
        {
            var o = new JObject
            {
                ["schema"] = 3,
                ["host"] = "navisworks",
                ["year"] = year,
                ["cad_year"] = year,
                ["pipe_name"] = "ScioNavis-" + pid,
                ["control_pipe_name"] = "ScioNavis-" + pid + "-ctl",
                ["auth_token"] = "navis-tok",
                ["pid"] = pid,
                ["addin_version"] = "1.5.2",
                ["commands"] = new JArray("scio_health", "navis_search")
            };
            File.WriteAllText(Path.Combine(_cadDir, $"navis-{year}-{pid}.json"), o.ToString());
            lock (_alive) _alive.Add(pid);
        }

        private void PublishCad(string host, string year, int pid)
        {
            var o = new JObject
            {
                ["schema"] = 3,
                ["host"] = host,
                ["year"] = year,
                ["cad_year"] = year,
                ["pipe_name"] = "ScioCad-" + pid,
                ["auth_token"] = "cad-tok",
                ["pid"] = pid,
                ["addin_version"] = "1.5.2",
                ["commands"] = new JArray("scio_health", "cad_context")
            };
            File.WriteAllText(Path.Combine(_cadDir, $"cad-{year}-{pid}.json"), o.ToString());
            lock (_alive) _alive.Add(pid);
        }

        [Fact]
        public void Falla2_ToolRequest_IsExpired_detects_past_deadline_utc()
        {
            var expired = new ToolRequest { DeadlineUtc = DateTime.UtcNow.AddSeconds(-2) };
            var active = new ToolRequest { DeadlineUtc = DateTime.UtcNow.AddSeconds(30) };
            var noDeadline = new ToolRequest { DeadlineUtc = null };

            Assert.True(expired.IsExpired());
            Assert.False(active.IsExpired());
            Assert.False(noDeadline.IsExpired());
        }

        [Fact]
        public void Falla1_RequestCancellationRegistry_cancels_active_and_precancelled_requests()
        {
            var reg = new RequestCancellationRegistry();

            using (var cts = reg.Register("req-1", DateTime.UtcNow.AddMinutes(1)))
            {
                Assert.False(cts.IsCancellationRequested);
                Assert.True(reg.Cancel("req-1"));
                Assert.True(cts.IsCancellationRequested);
                reg.Unregister("req-1", cts);
            }

            // Pre-cancel before Register arrives
            Assert.False(reg.Cancel("req-2"));
            using (var cts2 = reg.Register("req-2", DateTime.UtcNow.AddMinutes(1)))
            {
                Assert.True(cts2.IsCancellationRequested);
                reg.Unregister("req-2", cts2);
            }

            // Already-expired deadline cancels immediately
            using (var cts3 = reg.Register("req-3", DateTime.UtcNow.AddSeconds(-1)))
            {
                Assert.True(cts3.IsCancellationRequested);
                reg.Unregister("req-3", cts3);
            }
        }

        [Fact]
        public void Falla3_HostBusyTracker_enforces_single_flight_and_reports_elapsed()
        {
            var tracker = new HostBusyTracker();
            Assert.True(tracker.TryBegin("req-a", "navis_search", out var s1, queuedRequests: 0));
            Assert.True(s1.Busy);
            Assert.Equal("navis_search", s1.CurrentOperation);

            // Second concurrent request is rejected immediately
            Assert.False(tracker.TryBegin("req-b", "navis_clashes", out var s2, queuedRequests: 0));
            Assert.True(s2.Busy);
            Assert.Equal("navis_search", s2.CurrentOperation);
            Assert.Equal("req-a", s2.CurrentRequestId);

            tracker.End("req-a");
            var idle = tracker.GetSnapshot(0);
            Assert.False(idle.Busy);
            Assert.Null(idle.CurrentOperation);

            Assert.True(tracker.TryBegin("req-c", "navis_clashes", out _, queuedRequests: 0));
            tracker.End("req-c");
        }

        [Fact]
        public async Task Falla4_Pinning_Navisworks_does_not_reset_pinned_Revit_2024()
        {
            PublishRevit(2024, 1024);
            PublishRevit(2027, 1027);
            PublishNavis("2025", 2025);
            PublishCad("civil3d", "2025", 3025);

            var registry = new ServerToolRegistry { MockMode = true };
            _ = new McpStdioHost(registry, "full");

            // 1. Pin Revit 2024 by PID
            var pinRevit = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_target",
                Arguments = new JObject { ["pid"] = 1024 }
            }, CancellationToken.None);
            Assert.True(pinRevit.Ok);
            Assert.Equal("scio-revit-v4-test-2024-1024", registry.ResolveTargetPipe());

            // 2. Pin Navisworks by PID -> Revit pin MUST remain 2024, NOT revert to 2027!
            var pinNavis = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_target",
                Arguments = new JObject { ["pid"] = 2025 }
            }, CancellationToken.None);
            Assert.True(pinNavis.Ok);
            Assert.Equal(2025, registry.PinnedNavisPid);
            Assert.Equal("scio-revit-v4-test-2024-1024", registry.ResolveTargetPipe());

            // 3. Pin Civil 3D -> Revit and Navisworks pins MUST both remain intact!
            var pinCad = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_target",
                Arguments = new JObject { ["pid"] = 3025 }
            }, CancellationToken.None);
            Assert.True(pinCad.Ok);
            Assert.Equal(3025, registry.PinnedCadPid);
            Assert.Equal(2025, registry.PinnedNavisPid);
            Assert.Equal("scio-revit-v4-test-2024-1024", registry.ResolveTargetPipe());

            // 4. Clear only Navisworks pin -> Revit and CAD pins remain intact
            var clearNavis = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_target",
                Arguments = new JObject { ["host"] = "navisworks", ["clear"] = true }
            }, CancellationToken.None);
            Assert.True(clearNavis.Ok);
            Assert.Null(registry.PinnedNavisPid);
            Assert.Equal(3025, registry.PinnedCadPid);
            Assert.Equal("scio-revit-v4-test-2024-1024", registry.ResolveTargetPipe());
        }

        [Fact]
        public async Task Falla4_AllowedRevitYears_refuses_Revit_2027_when_only_2024_is_allowed()
        {
            PublishRevit(2027, 1027);
            File.WriteAllText(_settingsPath, new JObject
            {
                ["targets"] = new JObject
                {
                    ["revit"] = new JObject
                    {
                        ["allowed_years"] = new JArray(2024),
                        ["deny_pids"] = new JArray()
                    }
                }
            }.ToString());

            var registry = new ServerToolRegistry();
            _ = new McpStdioHost(registry, "full");

            string? pipe = registry.ResolveTargetPipe(out string? refusal, out string? code);
            Assert.Null(pipe);
            Assert.Equal("target_not_allowed", code);
            Assert.NotNull(refusal);
            Assert.Contains("2024", refusal);

            // Dispatching any Revit tool must refuse with target_not_allowed instead of routing to Revit 2027
            var resp = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_health",
                Arguments = new JObject()
            }, CancellationToken.None);
            Assert.False(resp.Ok);
            Assert.Equal("target_not_allowed", resp.Error?.Code);
        }

        [Fact]
        public async Task P2_Acceptance_Pinned_Revit_2024_closed_returns_pinned_target_gone_and_never_switches_to_2027()
        {
            PublishRevit(2024, 1024);
            PublishRevit(2027, 7196);
            PublishNavis("2026", 2026);
            File.WriteAllText(_settingsPath, new JObject
            {
                ["targets"] = new JObject
                {
                    ["revit"] = new JObject { ["allowed_years"] = new JArray(2024) },
                    ["navisworks"] = new JObject { ["allowed_years"] = new JArray(2026) }
                }
            }.ToString());

            var registry = new ServerToolRegistry();
            _ = new McpStdioHost(registry, "full");

            // 1. Pin Revit 2024, then pin Navisworks -> Revit pin stays on 1024
            var r1 = await registry.DispatchAsync(new ToolRequest { Tool = "scio_target", Arguments = new JObject { ["pid"] = 1024 } }, CancellationToken.None);
            Assert.True(r1.Ok);
            var r2 = await registry.DispatchAsync(new ToolRequest { Tool = "scio_target", Arguments = new JObject { ["pid"] = 2026 } }, CancellationToken.None);
            Assert.True(r2.Ok);
            Assert.Equal(1024, r2.Data?["pins"]?["revit"]?.Value<int?>("pid"));
            Assert.Equal(2026, r2.Data?["pins"]?["navisworks"]?.Value<int?>("pid"));

            // 2. Close Revit 2024 -> pinned_target_gone, Revit 2027 is NEVER called
            lock (_alive) _alive.Remove(1024);
            bool revit2027Called = false;
            registry.RevitDispatchOverride = (pipe, req, ct) =>
            {
                revit2027Called = true;
                return Task.FromResult(ToolResponse.Success(req.RequestId, new JObject()));
            };

            var execResp = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_health",
                Arguments = new JObject { ["host"] = "revit" }
            }, CancellationToken.None);

            Assert.False(execResp.Ok);
            Assert.Equal("pinned_target_gone", execResp.Error?.Code);
            Assert.False(revit2027Called);
        }

        [Fact]
        public async Task P2_Dynamic_LockYear_auto_detects_and_locks_any_version_without_hardcoding()
        {
            PublishRevit(2025, 5025);
            PublishRevit(2026, 6026);
            PublishNavis("2025", 7025);

            var registry = new ServerToolRegistry();
            _ = new McpStdioHost(registry, "full");

            // Pin Revit 2025 by PID with lock_year=true -> auto-detects 2025 and locks allowed_years to [2025]
            var pinRes = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_target",
                Arguments = new JObject { ["pid"] = 5025, ["lock_year"] = true }
            }, CancellationToken.None);

            Assert.True(pinRes.Ok);
            var lockedYears = pinRes.Data?["targets_policy"]?["revit"]?["allowed_years"]?.ToObject<List<int>>();
            Assert.NotNull(lockedYears);
            Assert.Equal(new List<int> { 2025 }, lockedYears);

            // Clearing the pin without clearing the lock still refuses Revit 2026 if 2025 closes
            lock (_alive) _alive.Remove(5025);
            registry.PinnedRevitPid = null;
            registry.PinnedPipeName = null;

            string? pipe = registry.ResolveTargetPipe(out string? refusal, out string? code);
            Assert.Null(pipe);
            Assert.Equal("target_not_allowed", code);
            Assert.Contains("2025", refusal);
        }

        [Fact]
        public void Falla4_DenyPids_blocks_denied_Revit_and_Navis_sessions()
        {
            PublishRevit(2024, 4024);
            PublishNavis("2025", 5025);
            File.WriteAllText(_settingsPath, new JObject
            {
                ["deny_pids"] = new JArray(4024, 5025)
            }.ToString());

            var registry = new ServerToolRegistry();

            string? revitPipe = registry.ResolveTargetPipe(out string? revitRefusal);
            Assert.Null(revitPipe);
            Assert.NotNull(revitRefusal);
            Assert.Contains("deny_pids", revitRefusal);

            var navis = registry.ResolveNavisTarget(out string? navisRefusal, out string? navisCode);
            Assert.Null(navis);
            Assert.NotNull(navisRefusal);
            Assert.Equal("target_not_allowed", navisCode);
        }

        [Fact]
        public async Task Falla1_ScioPipeClient_sends_out_of_band_cancel_on_timeout()
        {
            string pipeName = "scio-test-cancel-" + Guid.NewGuid().ToString("N");
            string ctrlPipeName = ScioPipeClient.GetControlPipeName(pipeName);
            string? receivedCancelReqId = null;

            using var mainServer = new ScioPipeServer(pipeName, async (req, ct) =>
            {
                // Simulate a stuck operation that takes longer than client timeout
                await Task.Delay(5000, ct);
                return ToolResponse.Success(req.RequestId, new JObject());
            });
            using var ctrlServer = new ScioPipeServer(ctrlPipeName, (req, ct) =>
            {
                if (req.Tool == "_scio_cancel")
                    receivedCancelReqId = req.Arguments?.Value<string>("request_id");
                return Task.FromResult(ToolResponse.Success(req.RequestId, new JObject { ["cancelled"] = true }));
            });

            mainServer.Start();
            ctrlServer.Start();

            var client = new ScioPipeClient(pipeName);
            var req = new ToolRequest
            {
                RequestId = "req-timeout-revit",
                Tool = "scio_slow_op",
                TimeoutMs = 300
            };

            var resp = await client.SendAsync(req, connectTimeoutMs: 250);
            Assert.False(resp.Ok);
            Assert.Equal("timeout", resp.Error?.Code);
            Assert.Equal("req-timeout-revit", receivedCancelReqId);
            Assert.True(resp.Error?.Details?.Value<bool>("cancel_sent"));
        }

        [Fact]
        public async Task Falla1_And_Falla3_CadPipeClient_propagates_cancel_and_reads_oob_health()
        {
            string pipeName = "ScioNavisTest-" + Guid.NewGuid().ToString("N");
            string ctrlPipeName = pipeName + "-ctl";
            string token = "secret-token";
            string? cancelledRequestId = null;
            DateTime? seenDeadline = null;

            var beacon = new CadSessionBeacon
            {
                Host = "navisworks",
                PipeName = pipeName,
                ControlPipeName = ctrlPipeName,
                AuthToken = token,
                Pid = 9999
            };

            using var cts = new CancellationTokenSource();

            // Main pipe hangs on navis_search
            var mainTask = Task.Run(async () =>
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(cts.Token);
                using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
                string? line = await reader.ReadLineAsync();
                if (!string.IsNullOrEmpty(line))
                {
                    var req = JObject.Parse(line!);
                    if (req["deadline_utc"] != null)
                        seenDeadline = DateTime.Parse(req["deadline_utc"]!.ToString()).ToUniversalTime();
                }
                await Task.Delay(3000, cts.Token);
            });

            // Control pipe handles both scio_health and cancel immediately
            var ctrlTask = Task.Run(async () =>
            {
                for (int i = 0; i < 2 && !cts.IsCancellationRequested; i++)
                {
                    using var server = new NamedPipeServerStream(ctrlPipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(cts.Token);
                    using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
                    string? line = await reader.ReadLineAsync();
                    if (string.IsNullOrEmpty(line)) continue;
                    var req = JObject.Parse(line!);
                    string cmd = req.Value<string>("command") ?? "";
                    JObject reply;
                    if (cmd == "scio_health")
                    {
                        reply = new JObject
                        {
                            ["id"] = req["id"],
                            ["success"] = true,
                            ["data"] = new JObject
                            {
                                ["busy"] = true,
                                ["current_operation"] = "navis_search",
                                ["current_elapsed_ms"] = 1234,
                                ["queued_requests"] = 0,
                                ["out_of_band"] = true
                            },
                            ["error"] = null
                        };
                    }
                    else
                    {
                        cancelledRequestId = req["params"]?.Value<string>("request_id");
                        reply = new JObject
                        {
                            ["id"] = req["id"],
                            ["success"] = true,
                            ["data"] = new JObject { ["cancelled"] = true },
                            ["error"] = null
                        };
                    }
                    byte[] bytes = Encoding.UTF8.GetBytes(reply.ToString(Formatting.None) + "\n");
                    await server.WriteAsync(bytes, 0, bytes.Length, cts.Token);
                    await server.FlushAsync(cts.Token);
                }
            });

            var client = new CadPipeClient(beacon);

            // 1. Out-of-band scio_health works even without touching main pipe
            var health = await client.SendAsync("scio_health", new ToolRequest { Tool = "scio_health", TimeoutMs = 1000 });
            Assert.True(health.Ok);
            Assert.True(health.Data?.Value<bool>("busy"));
            Assert.Equal("navis_search", health.Data?.Value<string>("current_operation"));
            Assert.True(health.Data?.Value<bool>("out_of_band"));

            // 2. Slow navis_search times out and sends out-of-band cancel(request_id)
            var searchResp = await client.SendAsync("navis_search", new ToolRequest
            {
                RequestId = "navis-req-42",
                Tool = "scio_navis_search",
                TimeoutMs = 300
            }, connectTimeoutMs: 250);

            Assert.False(searchResp.Ok);
            Assert.Equal("timeout", searchResp.Error?.Code);
            Assert.NotNull(seenDeadline);
            Assert.Equal("navis-req-42", cancelledRequestId);
            Assert.True(searchResp.Error?.Details?.Value<bool>("cancel_sent"));

            cts.Cancel();
            try { await Task.WhenAll(mainTask, ctrlTask); } catch { }
        }

        [Fact]
        public void F12_HostBusyTracker_ReportsLiveDiskProgress_AndClearsOnEnd()
        {
            string tmpFile = Path.Combine(Path.GetTempPath(), $"sutra_f12_{Guid.NewGuid():N}.ifc");
            try
            {
                File.WriteAllBytes(tmpFile, new byte[4096]);
                var tracker = new HostBusyTracker();
                Assert.True(tracker.TryBegin("req-ifc-1", "scio_ifc_batch", out _));
                tracker.SetProgress(new HostProgressInfo
                {
                    Phase = "exporting_ifc",
                    CurrentFile = "EST-002.rvt",
                    OutputPath = tmpFile,
                    ElementsProcessed = 12345,
                    ItemsCompleted = 0,
                    ItemsTotal = 2
                });

                var snap = tracker.GetSnapshot();
                Assert.NotNull(snap.Progress);
                Assert.Equal("exporting_ifc", snap.Progress!.Phase);
                Assert.Equal(4096L, snap.Progress.BytesWritten);
                Assert.Equal(12345, snap.Progress.ElementsProcessed);
                var json = snap.ToJson();
                Assert.Equal(4096L, json["progress"]?.Value<long>("bytes_written"));

                tracker.End("req-ifc-1");
                var after = tracker.GetSnapshot();
                Assert.False(after.Busy);
                Assert.Null(after.Progress);
            }
            finally
            {
                try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
            }
        }

        [Fact]
        public async Task F10_CodeMode_AutoPromotesLongToolCall_ToBackgroundJob_AndPreservesResult()
        {
            var registry = new ServerToolRegistry();
            _ = new McpStdioHost(registry, "full");
            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_slow_export_test", Pack = "core", ReadOnly = true },
                async (req, ct) =>
                {
                    await Task.Delay(350, ct);
                    return ToolResponse.Success(req.RequestId, new JObject { ["exported"] = true, ["count"] = 7 }, "done");
                });

            var cmResp = await CodeModeTool.ExecuteAsync(
                registry,
                new ToolRequest
                {
                    RequestId = "cm-f10",
                    Tool = "scio_code_mode",
                    Arguments = new JObject
                    {
                        ["code"] = "return scio.call('scio_slow_export_test', {});",
                        ["timeout_ms"] = 120,
                        ["read_only"] = true
                    }
                },
                CancellationToken.None);

            Assert.True(cmResp.Ok);
            Assert.True(cmResp.Data?.Value<bool>("promoted_to_job"));
            string? jobId = cmResp.Data?.Value<string>("job_id");
            Assert.False(string.IsNullOrWhiteSpace(jobId));

            // Wait for background promoted job to complete and verify result is preserved
            JObject? status = null;
            for (int i = 0; i < 30; i++)
            {
                status = registry.Jobs.Status(new JObject { ["job_id"] = jobId });
                if (status.Value<string>("status") == "completed") break;
                await Task.Delay(40);
            }
            Assert.NotNull(status);
            Assert.Equal("completed", status!.Value<string>("status"));
            Assert.True(status.Value<bool>("promoted_from_code_mode"));
            Assert.NotNull(status["completed_utc"]);
            Assert.Equal(7, status["result"]?["data"]?.Value<int>("count"));
        }

        [Fact]
        public async Task F11_JobCancel_RefusesNonCancellableRevitExport_WithGuidance()
        {
            var registry = new ServerToolRegistry();
            _ = new McpStdioHost(registry, "full");
            var gate = new TaskCompletionSource<bool>();
            registry.RegisterRemoteTool(new ToolDescriptor { Name = "scio_ifc_batch", TargetHost = "revit", Pack = "cad_ifc", ReadOnly = false });
            registry.RevitDispatchOverride = async (pipe, req, ct) =>
            {
                await gate.Task;
                return ToolResponse.Success(req.RequestId, new JObject { ["ok"] = true });
            };

            var submit = registry.Jobs.Submit(registry, new JObject
            {
                ["tool"] = "scio_ifc_batch",
                ["arguments"] = new JObject { ["output_folder"] = Path.GetTempPath(), ["dry_run"] = false }
            });
            Assert.False(submit.Value<bool>("cancellable"));
            Assert.False(string.IsNullOrWhiteSpace(submit.Value<string>("warning")));
            string jobId = submit.Value<string>("job_id")!;

            // Wait briefly for job to enter running state
            for (int i = 0; i < 20; i++)
            {
                var st = registry.Jobs.Status(new JObject { ["job_id"] = jobId });
                if (st.Value<string>("status") == "running") break;
                await Task.Delay(20);
            }

            var cancel = await registry.Jobs.CancelAsync(registry, new JObject { ["job_id"] = jobId }, CancellationToken.None);
            Assert.False(cancel.Value<bool>("cancelled"));
            Assert.False(cancel.Value<bool>("cancellable"));
            Assert.Contains("cannot cancel", cancel.Value<string>("warning") ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            gate.TrySetResult(true);
        }

        [Fact]
        public void NavisOptimize_ReadOnlyPolicy_AllowsAudit_BlocksOptimize()
        {
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_navis_optimize", new JObject { ["operation"] = "audit" }));
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_navis_optimize", new JObject { ["operation"] = "inspect" }));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_navis_optimize", new JObject { ["operation"] = "optimize" }));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_navis_optimize", new JObject { ["operation"] = "restore" }));
        }
    }
}
