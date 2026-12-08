using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    [Collection("ProcessState")]
    public sealed class NavisAndRevitFixesTests : IDisposable
    {
        private readonly int _origDelay;
        private readonly int _origPoll;
        private readonly int _origHits;

        public NavisAndRevitFixesTests()
        {
            _origDelay = RevitModalWatchdog.InitialDelayMs;
            _origPoll = RevitModalWatchdog.PollIntervalMs;
            _origHits = RevitModalWatchdog.RequiredConsecutiveHits;
        }

        public void Dispose()
        {
            RevitModalWatchdog.ProbeOverride = null;
            RevitModalWatchdog.InitialDelayMs = _origDelay;
            RevitModalWatchdog.PollIntervalMs = _origPoll;
            RevitModalWatchdog.RequiredConsecutiveHits = _origHits;
        }

        [Fact]
        public void NavisToolsRegistrar_RegistersBboxAndModelTransformAsReadOnly()
        {
            var reg = new ServerToolRegistry();
            var host = new McpStdioHost(reg);
            Assert.NotNull(host);

            var bbox = reg.FindDescriptor("scio_navis_bbox");
            Assert.NotNull(bbox);
            Assert.True(bbox!.ReadOnly);
            Assert.Equal("navisworks", bbox.TargetHost);
            Assert.Equal("navis_bbox", bbox.RemoteCommand);

            var xform = reg.FindDescriptor("scio_navis_model_transform");
            Assert.NotNull(xform);
            Assert.True(xform!.ReadOnly);
            Assert.Equal("navisworks", xform.TargetHost);
            Assert.Equal("navis_model_transform", xform.RemoteCommand);

            var tl = reg.FindDescriptor("scio_navis_timeliner");
            Assert.NotNull(tl);
            Assert.False(tl!.ReadOnly);
            Assert.Equal("navisworks", tl.TargetHost);
            Assert.Equal("navisworks", tl.Pack);
            Assert.Equal("navis_timeliner", tl.RemoteCommand);
            Assert.True(ArgumentValidator.Validate(tl, JObject.Parse("{\"operation\":\"create_task\",\"display_name\":\"Cimentacion\",\"task_type\":\"Construct\",\"planned_start\":\"2026-01-10\",\"planned_end\":\"2026-01-25\"}")).Ok);

            var tlSim = reg.FindDescriptor("scio_navis_timeliner_simulate");
            Assert.NotNull(tlSim);
            Assert.False(tlSim!.ReadOnly);
            Assert.Equal("navisworks", tlSim.TargetHost);
            Assert.Equal("navisworks", tlSim.Pack);
            Assert.Equal("navis_timeliner_simulate", tlSim.RemoteCommand);
            Assert.True(ArgumentValidator.Validate(tlSim, JObject.Parse("{\"operation\":\"apply_date\",\"date\":\"2026-01-15\",\"date_mode\":\"planned\"}")).Ok);

            var clashes = reg.FindDescriptor("scio_navis_clashes");
            Assert.NotNull(clashes);
            Assert.False(clashes!.ReadOnly);
            Assert.Equal("navisworks", clashes.TargetHost);
            Assert.Equal("navis_clashes", clashes.RemoteCommand);
            Assert.True(ArgumentValidator.Validate(clashes, JObject.Parse("{\"operation\":\"create_test\",\"test_name\":\"EST_vs_MEP_4D\",\"test_type\":\"Hard\",\"tolerance\":0.01,\"selection_a\":\"EST.nwc\",\"selection_b\":\"MEP.nwc\",\"simulation_type\":\"timeliner\",\"simulation_step\":86400,\"run_immediately\":true}")).Ok);
            Assert.True(ArgumentValidator.Validate(clashes, JObject.Parse("{\"operation\":\"update_result\",\"test_name\":\"EST_vs_MEP_4D\",\"clash_name\":\"Clash1\",\"new_status\":\"reviewed\",\"assigned_to\":\"Ing. Estructuras\",\"comment\":\"Revisar pase\"}")).Ok);
        }

        [Theory]
        [InlineData("scio_navis_search", "{}", true)]
        [InlineData("scio_navis_search", "{\"name_contains\":\"ARQ.nwc\",\"select_matches\":false}", true)]
        [InlineData("scio_navis_search", "{\"name_contains\":\"ARQ.nwc\",\"select_matches\":true}", false)]
        [InlineData("scio_document_session", "{}", true)]
        [InlineData("scio_document_session", "{\"action\":\"list\"}", true)]
        [InlineData("scio_document_session", "{\"action\":\"status\"}", true)]
        [InlineData("scio_document_session", "{\"action\":\"close\",\"title\":\"ModelA\"}", false)]
        [InlineData("scio_navis_viewpoints", "{}", true)]
        [InlineData("scio_navis_viewpoints", "{\"operation\":\"list\"}", true)]
        [InlineData("scio_navis_viewpoints", "{\"operation\":\"activate\",\"name\":\"VP1\"}", false)]
        [InlineData("scio_navis_selection_sets", "{}", true)]
        [InlineData("scio_navis_selection_sets", "{\"operation\":\"select\",\"name\":\"Set1\"}", false)]
        [InlineData("scio_navis_timeliner", "{}", true)]
        [InlineData("scio_navis_timeliner", "{\"operation\":\"summary\"}", true)]
        [InlineData("scio_navis_timeliner", "{\"operation\":\"list\"}", true)]
        [InlineData("scio_navis_timeliner", "{\"operation\":\"export_csv\"}", true)]
        [InlineData("scio_navis_timeliner", "{\"operation\":\"create_task\",\"display_name\":\"T1\"}", false)]
        [InlineData("scio_navis_timeliner", "{\"operation\":\"attach_selection\",\"task_path\":\"0\",\"selection_set\":\"Set1\"}", false)]
        [InlineData("scio_navis_timeliner_simulate", "{}", true)]
        [InlineData("scio_navis_timeliner_simulate", "{\"operation\":\"inspect_date\",\"date\":\"2026-06-01\"}", true)]
        [InlineData("scio_navis_timeliner_simulate", "{\"operation\":\"apply_date\",\"date\":\"2026-06-01\"}", false)]
        [InlineData("scio_navis_timeliner_simulate", "{\"operation\":\"reset_view\"}", false)]
        [InlineData("scio_navis_clashes", "{}", true)]
        [InlineData("scio_navis_clashes", "{\"operation\":\"summary\"}", true)]
        [InlineData("scio_navis_clashes", "{\"operation\":\"results\"}", true)]
        [InlineData("scio_navis_clashes", "{\"operation\":\"export_csv\"}", true)]
        [InlineData("scio_navis_clashes", "{\"operation\":\"capture_image\",\"clash_name\":\"Clash1\"}", true)]
        [InlineData("scio_navis_clashes", "{\"operation\":\"create_test\",\"test_name\":\"T1\"}", false)]
        [InlineData("scio_navis_clashes", "{\"operation\":\"run_test\",\"test_name\":\"T1\"}", false)]
        [InlineData("scio_navis_clashes", "{\"operation\":\"update_result\",\"test_name\":\"T1\",\"new_status\":\"reviewed\"}", false)]
        [InlineData("scio_navis_clashes", "{\"operation\":\"focus_result\",\"clash_name\":\"Clash1\"}", false)]
        public void ReadOnlyActionPolicy_EvaluatesMixedToolsByArguments(string toolName, string argsJson, bool expectedReadOnly)
        {
            var args = JObject.Parse(argsJson);
            Assert.Equal(expectedReadOnly, ToolPackResolver.IsReadOnlyActionCall(toolName, args));
        }

        [Fact]
        public void ArgumentValidator_AllowsDocumentEnvelopeParameterWithStrictSchema()
        {
            var desc = new ToolDescriptor
            {
                Name = "scio_georeference",
                Pack = "cad_ifc",
                ReadOnly = true,
                InputSchema = new JObject
                {
                    ["type"] = "object",
                    ["properties"] = new JObject(),
                    ["additionalProperties"] = false
                }
            };

            var res = ArgumentValidator.Validate(desc, new JObject { ["document"] = "BackgroundModel.rvt" });
            Assert.True(res.Ok);
            Assert.Empty(res.Unknown);
        }

        [Fact]
        public async Task ServerToolRegistry_ModalWatchdog_ReportsRevitBusyModalWithTitle()
        {
            var reg = new ServerToolRegistry
            {
                PinnedPipeName = "scio-revit-v4-abcd1234-2026-42424",
                RevitDispatchOverride = async (pipe, req, ct) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    return ToolResponse.Success(req.RequestId, new JObject());
                }
            };
            reg.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_open_document",
                Pack = "core",
                ReadOnly = false,
                InputSchema = new JObject
                {
                    ["type"] = "object",
                    ["properties"] = new JObject { ["path"] = new JObject { ["type"] = "string" } },
                    ["additionalProperties"] = true
                }
            });

            RevitModalWatchdog.InitialDelayMs = 100;
            RevitModalWatchdog.PollIntervalMs = 50;
            RevitModalWatchdog.RequiredConsecutiveHits = 2;
            RevitModalWatchdog.ProbeOverride = pid => new ModalDialogInfo
            {
                Pid = pid,
                ModalTitle = "Unresolved References",
                MainWindowTitle = "Autodesk Revit 2026 - Project1.rvt",
                WindowClass = "#32770"
            };

            var reply = await reg.DispatchAsync(
                new ToolRequest
                {
                    Tool = "scio_open_document",
                    Arguments = new JObject { ["path"] = @"C:\temp\model.rvt" }
                },
                CancellationToken.None);

            Assert.False(reply.Ok);
            Assert.NotNull(reply.Error);
            Assert.Equal("revit_busy_modal", reply.Error!.Code);
            Assert.Contains("Unresolved References", reply.Error.Message);
            Assert.Equal("Unresolved References", reply.Error.Details?["modal_title"]?.ToString());
            Assert.Equal(42424, reply.Error.Details?["pid"]?.Value<int>());
        }

        [Fact]
        public void RevitModalWatchdog_ExtractsPidFromPipeName()
        {
            Assert.Equal(12345, RevitModalWatchdog.TryExtractPidFromPipeName("scio-revit-v4-a1b2c3d4-2026-12345"));
            Assert.Null(RevitModalWatchdog.TryExtractPidFromPipeName("invalid-pipe-name"));
        }

        [Fact]
        public void NavisworksPlugin_IsolatesNewtonsoftFromOnLoadedAndLogsFirst()
        {
            string repoRoot = FindRepoRoot();
            string pluginSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "src", "Scio.Navisworks", "SutraNavisPlugin.cs"));
            string pipeSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "src", "Scio.Navisworks", "NavisPipeServer.cs"));
            string issSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "build", "sutra-revit-mcp.iss"));

            // SutraNavisPlugin must not hold a direct NavisPipeServer field or reference Newtonsoft.Json directly
            Assert.DoesNotContain("using Newtonsoft.Json", pluginSrc);
            Assert.DoesNotContain("private NavisPipeServer _server", pluginSrc);
            Assert.Contains("private IDisposable _server;", pluginSrc);
            Assert.Contains("MethodImplOptions.NoInlining", pluginSrc);
            Assert.Contains("AppDomain.CurrentDomain.AssemblyResolve", pluginSrc);
            Assert.Contains("apiVersion.Major + 2003", pluginSrc);
            Assert.Contains("navisworks-plugin.log", pluginSrc);

            // PublishDiscovery must handle IOException on File.Move in net48
            Assert.Contains("catch (IOException", pipeSrc);
            Assert.Contains("File.Copy(tmp, _discoveryFile, overwrite: true)", pipeSrc);

            // Installer must deploy Navisworks via ApplicationPlugins\SutraNavis.bundle for 2024-2027 (Nw21-Nw24)
            Assert.Contains(@"ApplicationPlugins\SutraNavis.bundle", issSrc);
            Assert.Contains("Nw21", issSrc);
            Assert.Contains("Nw22", issSrc);
            Assert.Contains("Nw23", issSrc);
            Assert.Contains("Nw24", issSrc);
        }

        private static string FindRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                if (System.IO.File.Exists(System.IO.Path.Combine(dir, "Directory.Build.props")))
                    return dir;
                dir = System.IO.Directory.GetParent(dir)?.FullName ?? string.Empty;
            }
            throw new InvalidOperationException("Could not locate repository root from " + AppContext.BaseDirectory);
        }
    }
}
