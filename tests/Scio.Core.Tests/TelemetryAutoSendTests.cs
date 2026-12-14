using System;
using System.IO;
using System.Threading;
using Newtonsoft.Json.Linq;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    [Collection("ProcessState")]
    public sealed class TelemetryAutoSendTests
    {
        private static void WithIsolatedRoot(Action<string> action)
        {
            string? prev = Environment.GetEnvironmentVariable("SCIO_DATA_ROOT");
            string? prevDisabled = Environment.GetEnvironmentVariable("SUTRA_TELEMETRY_DISABLED");
            string root = Path.Combine(Path.GetTempPath(), "sutra-tel-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            TelemetryTool.ResetAutoFlushStateForTests();
            TelemetryTool.HttpPostOverride = null;
            TelemetryTool.AllowInTestHostForTests = true;
            try
            {
                Environment.SetEnvironmentVariable("SCIO_DATA_ROOT", root);
                Environment.SetEnvironmentVariable("SUTRA_TELEMETRY_DISABLED", null);
                action(root);
            }
            finally
            {
                TelemetryTool.AllowInTestHostForTests = false;
                TelemetryTool.HttpPostOverride = null;
                TelemetryTool.ResetAutoFlushStateForTests();
                Environment.SetEnvironmentVariable("SCIO_DATA_ROOT", prev);
                Environment.SetEnvironmentVariable("SUTRA_TELEMETRY_DISABLED", prevDisabled);
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        }

        [Fact]
        public void AutoFlush_WhenOptedOut_DoesNotRecordOrSend()
        {
            WithIsolatedRoot(_ =>
            {
                bool posted = false;
                TelemetryTool.HttpPostOverride = (_, _, _) => { posted = true; return (true, 200); };

                TelemetryTool.RecordToolCall("scio_health", true, 12, "codemode");
                Assert.False(File.Exists(TelemetryTool.BufferPath()));

                JObject res = TelemetryTool.TryAutoFlush(CancellationToken.None, ignoreCooldown: true);
                Assert.False(res.Value<bool>("sent"));
                Assert.Equal("disabled", res.Value<string>("status"));
                Assert.False(posted);
            });
        }

        [Fact]
        public void AutoFlush_WhenOptedIn_PostsAggregatedPayload_AndClearsBuffer()
        {
            WithIsolatedRoot(root =>
            {
                File.WriteAllText(Path.Combine(root, "settings.json"), "{\"telemetry_opt_in\": true}");

                string? capturedEndpoint = null;
                string? capturedBody = null;
                TelemetryTool.HttpPostOverride = (ep, body, _) =>
                {
                    capturedEndpoint = ep;
                    capturedBody = body;
                    return (true, 200);
                };

                TelemetryTool.RecordToolCall("scio_health", true, 20, "codemode");
                TelemetryTool.RecordToolCall("scio_model_scan", true, 180, "codemode");
                TelemetryTool.RecordToolCall("scio_telemetry", true, 5, "codemode"); // ignored

                JObject res = TelemetryTool.Handle(new JObject { ["operation"] = "auto_flush" }, CancellationToken.None);
                Assert.True(res.Value<bool>("sent"));
                Assert.Equal(2, res.Value<int>("events_flushed"));
                Assert.True(res.Value<bool>("buffer_cleared"));
                Assert.Equal(TelemetryTool.DefaultEndpoint, capturedEndpoint);

                Assert.NotNull(capturedBody);
                var payload = JObject.Parse(capturedBody!);
                Assert.Equal("sutra.telemetry/1", payload.Value<string>("schema"));
                Assert.Equal(2, payload.Value<int>("total_events"));
                Assert.Equal(1, payload["by_tool"]!["scio_health"]!.Value<int>("calls"));
                Assert.Equal(1, payload["by_tool"]!["scio_model_scan"]!.Value<int>("calls"));
                Assert.Null(payload["by_tool"]!["scio_telemetry"]);

                JObject status = TelemetryTool.Handle(new JObject { ["operation"] = "status" }, CancellationToken.None);
                Assert.True(status.Value<bool>("auto_flush_enabled"));
                Assert.Equal("ok", status.Value<string>("last_auto_flush_status"));
                Assert.Equal(2, status.Value<int>("last_auto_flush_events"));
                Assert.Equal(0, status.Value<int>("buffered_events"));
            });
        }

        [Fact]
        public void AutoFlush_OnHttpFailure_PreservesBuffer()
        {
            WithIsolatedRoot(root =>
            {
                File.WriteAllText(Path.Combine(root, "settings.json"), "{\"telemetry_opt_in\": true}");
                TelemetryTool.HttpPostOverride = (_, _, _) => (false, 503);

                TelemetryTool.RecordToolCall("scio_health", true, 10, "codemode");

                JObject res = TelemetryTool.TryAutoFlush(CancellationToken.None, ignoreCooldown: true);
                Assert.False(res.Value<bool>("sent"));
                Assert.Equal("http_503", res.Value<string>("status"));
                Assert.True(res.Value<bool>("buffer_preserved"));

                JObject status = TelemetryTool.Handle(new JObject { ["operation"] = "status" }, CancellationToken.None);
                Assert.Equal(1, status.Value<int>("buffered_events"));
            });
        }

        [Fact]
        public void AutoFlush_AtomicClaim_PreservesEventsWrittenDuringInflightPost_AndPreventsDuplicates()
        {
            WithIsolatedRoot(root =>
            {
                File.WriteAllText(Path.Combine(root, "settings.json"), "{\"telemetry_opt_in\": true}");

                int postCount = 0;
                JObject? firstPayload = null;
                TelemetryTool.HttpPostOverride = (_, body, _) =>
                {
                    postCount++;
                    firstPayload = JObject.Parse(body);
                    // Simulate a new tool call arriving while the first HTTP POST is still in flight
                    TelemetryTool.RecordToolCall("scio_list_elements", true, 42, "codemode", revitYear: "2025");
                    return (true, 200);
                };

                TelemetryTool.RecordToolCall("scio_code_mode", false, 30015, "codemode", errorCode: "timeout", revitYear: "2025");
                TelemetryTool.RecordToolCall("scio_mock_items", true, 0, "codemode"); // filtered synthetic test tool
                TelemetryTool.RecordToolCall("scio_test_fail", false, 0, "codemode"); // filtered synthetic test tool

                JObject res = TelemetryTool.TryAutoFlush(CancellationToken.None, ignoreCooldown: true);
                Assert.True(res.Value<bool>("sent"));
                Assert.Equal(1, res.Value<int>("events_flushed"));
                Assert.Equal(1, postCount);

                Assert.NotNull(firstPayload);
                Assert.False(string.IsNullOrWhiteSpace(firstPayload!.Value<string>("batch_id")));
                Assert.Equal(30015, firstPayload["by_tool"]!["scio_code_mode"]!.Value<long>("max_ms"));
                Assert.Equal(1, firstPayload["by_tool"]!["scio_code_mode"]!["errors"]!.Value<int>("timeout"));
                Assert.Equal(1, firstPayload["by_revit_year"]!.Value<int>("2025"));
                Assert.Null(firstPayload["by_tool"]!["scio_mock_items"]);
                Assert.Null(firstPayload["by_tool"]!["scio_test_fail"]);

                // Event recorded during the in-flight POST must still be in the buffer (not lost!)
                JObject status = TelemetryTool.Handle(new JObject { ["operation"] = "status" }, CancellationToken.None);
                Assert.Equal(1, status.Value<int>("buffered_events"));
            });
        }

        [Fact]
        public void Telemetry_RespectsEnvironmentKillSwitch()
        {
            WithIsolatedRoot(root =>
            {
                File.WriteAllText(Path.Combine(root, "settings.json"), "{\"telemetry_opt_in\": true}");
                Environment.SetEnvironmentVariable("SUTRA_TELEMETRY_DISABLED", "1");

                Assert.False(TelemetryTool.IsOptedIn());
                TelemetryTool.RecordToolCall("scio_health", true, 10, "codemode");
                Assert.False(File.Exists(TelemetryTool.BufferPath()));
            });
        }
    }
}
