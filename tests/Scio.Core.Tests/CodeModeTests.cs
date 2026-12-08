using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    public sealed class CodeModeTests
    {
        [Fact]
        public async Task CodeMode_OrchestratesToolsAndEnforcesSafetyGates()
        {
            var registry = new ServerToolRegistry();
            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_mock_items", Pack = "read", ReadOnly = true, Description = "Returns mock BIM items" },
                (req, ct) => Task.FromResult(ToolResponse.Success(req.RequestId, new JArray(
                    new JObject { ["id"] = 1, ["vol"] = 10.5 },
                    new JObject { ["id"] = 2, ["vol"] = 24.5 }
                ))));

            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_mock_write", Pack = "model", ReadOnly = false, Description = "Mutates model" },
                (req, ct) => Task.FromResult(ToolResponse.Success(req.RequestId, new JObject { ["written"] = true })));

            var host = new McpStdioHost(registry, schemaMode: "codemode");

            // 1. In codemode, tools/list stays compact (4 tools)
            var listResp = await host.HandleJsonRpcLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}",
                CancellationToken.None);
            Assert.Equal(4, ((JArray)listResp!["result"]!["tools"]!).Count);

            // 2. Orchestrate loop + aggregation in one turn
            var runResp = await host.HandleJsonRpcLineAsync(
                new JObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 2,
                    ["method"] = "tools/call",
                    ["params"] = new JObject
                    {
                        ["name"] = "scio_code_mode",
                        ["arguments"] = new JObject
                        {
                            ["read_only"] = true,
                            ["code"] = "const items = scio.mock_items({}); let total = 0; for (const it of items) { total += it.vol; } return { count: items.length, total };"
                        }
                    }
                }.ToString(),
                CancellationToken.None);

            Assert.False(runResp!["result"]!["isError"]!.Value<bool>());
            var res = runResp["result"]!["structuredContent"]!["data"]!["result"]!;
            Assert.Equal(2, res["count"]!.Value<int>());
            Assert.Equal(35.0, res["total"]!.Value<double>());

            // 3. read_only=true blocks mutating tool
            var blockedResp = await host.HandleJsonRpcLineAsync(
                new JObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 3,
                    ["method"] = "tools/call",
                    ["params"] = new JObject
                    {
                        ["name"] = "scio_code_mode",
                        ["arguments"] = new JObject
                        {
                            ["read_only"] = true,
                            ["code"] = "return scio.mock_write({});"
                        }
                    }
                }.ToString(),
                CancellationToken.None);

            Assert.True(blockedResp!["result"]!["isError"]!.Value<bool>());

            // 4. Trace preserves verification & host_verified verdict
            var trace = runResp["result"]!["structuredContent"]!["data"]!["trace"] as JArray;
            Assert.NotNull(trace);
            Assert.Equal("read_only", trace![0]!["verification"]!.Value<string>());
            Assert.False(trace[0]!["host_verified"]!.Value<bool>());
        }

        [Fact]
        public async Task CodeMode_SecurityHardening_FailClosed_BlocksCallTool_MemoryCap_AndFacadeGate()
        {
            var registry = new ServerToolRegistry();
            registry.RegisterServerTool(
                new ToolDescriptor { Name = "scio_mock_write", Pack = "model", ReadOnly = false, Description = "Mutates model" },
                (req, ct) => Task.FromResult(ToolResponse.Success(req.RequestId, new JObject { ["written"] = true })));

            var codeHost = new McpStdioHost(registry, schemaMode: "codemode");

            // A. read_only defaults to true -> mutating tool is blocked even when read_only is omitted
            var defaultRo = await codeHost.HandleJsonRpcLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 10,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "scio_code_mode",
                    ["arguments"] = new JObject { ["code"] = "return scio.mock_write({});" }
                }
            }.ToString(), CancellationToken.None);
            Assert.True(defaultRo!["result"]!["isError"]!.Value<bool>());

            // B. read_only=true is fail-closed for tools with no registered descriptor/contract
            var missingContract = await codeHost.HandleJsonRpcLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 11,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "scio_code_mode",
                    ["arguments"] = new JObject
                    {
                        ["read_only"] = true,
                        ["code"] = "return call('scio_unregistered_mystery_tool', {});"
                    }
                }
            }.ToString(), CancellationToken.None);
            Assert.True(missingContract!["result"]!["isError"]!.Value<bool>());

            // C. scio_call_tool is always blocked inside Code Mode (even with read_only=false)
            var callToolBypass = await codeHost.HandleJsonRpcLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 12,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "scio_code_mode",
                    ["arguments"] = new JObject
                    {
                        ["read_only"] = false,
                        ["code"] = "return call('scio_call_tool', { tool: 'scio_execute_python', arguments: {} });"
                    }
                }
            }.ToString(), CancellationToken.None);
            Assert.True(callToolBypass!["result"]!["isError"]!.Value<bool>());

            // D. String doubling (s = s + s) hits memory_limit cleanly instead of exhausting RAM
            var memBomb = await codeHost.HandleJsonRpcLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 13,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "scio_code_mode",
                    ["arguments"] = new JObject
                    {
                        ["code"] = "let s = 'abcdefgh'; for (let i = 0; i < 30; i++) { s = s + s; } return s.length;"
                    }
                }
            }.ToString(), CancellationToken.None);
            Assert.True(memBomb!["result"]!["isError"]!.Value<bool>());

            // E. In facade mode, scio_code_mode is refused
            var facadeHost = new McpStdioHost(new ServerToolRegistry(), schemaMode: "facade");
            var facadeResp = await facadeHost.HandleJsonRpcLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 14,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "scio_code_mode",
                    ["arguments"] = new JObject { ["code"] = "return 1;" }
                }
            }.ToString(), CancellationToken.None);
            Assert.True(facadeResp!["result"]!["isError"]!.Value<bool>());
        }

        [Fact]
        public async Task LazyHydration_RecoversAfterRevitStartsLate_AndSupportsBilingualSearch()
        {
            var registry = new ServerToolRegistry
            {
                PinnedPipeName = "scio-test-late-revit"
            };

            bool revitReady = false;
            int fetchCount = 0;
            registry.RemoteCatalogFetcher = (pipe, ct) =>
            {
                fetchCount++;
                if (!revitReady)
                {
                    return Task.FromResult(ToolResponse.Failure("req", "pipe_timeout", "Revit not ready yet"));
                }

                var catalog = new JObject
                {
                    ["contract_hash"] = "hash-late-v4",
                    ["tools"] = new JArray
                    {
                        JObject.FromObject(new ToolDescriptor
                        {
                            Name = "scio_create_elements",
                            Pack = "core",
                            ReadOnly = false,
                            Description = "Create walls, floors, furniture instances and other Revit model elements."
                        }),
                        JObject.FromObject(new ToolDescriptor
                        {
                            Name = "scio_list_elements",
                            Pack = "core",
                            ReadOnly = true,
                            Description = "List and filter Revit elements by category, level, or family."
                        })
                    }
                };
                return Task.FromResult(ToolResponse.Success("req", catalog, "ok"));
            };

            var host = new McpStdioHost(registry, schemaMode: "codemode");

            // 1. Client starts before Revit is ready -> tools/list sees 0 remote tools
            var initialList = await host.HandleJsonRpcLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}",
                CancellationToken.None);
            Assert.NotNull(initialList);
            Assert.Null(registry.FindDescriptor("scio_create_elements"));

            // 2. Revit finishes starting up; force next attempt (clear cooldown via new pipe name simulating new Revit PID)
            revitReady = true;
            registry.PinnedPipeName = "scio-test-late-revit-2";

            // 3. Code Mode search in Spanish ("mobiliario") hydrates automatically and finds scio_create_elements
            var codeResp = await host.HandleJsonRpcLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "scio_code_mode",
                    ["arguments"] = new JObject
                    {
                        ["code"] = "const s = scio.search('mobiliario'); const d = scio.describe('scio_list_elements'); return { found: s.tools.map(t => t.name), descName: d.name };"
                    }
                }
            }.ToString(), CancellationToken.None);

            Assert.False(codeResp!["result"]!["isError"]!.Value<bool>());
            var resultObj = codeResp["result"]!["structuredContent"]!["data"]!["result"]!;
            var foundNames = resultObj["found"]!.ToObject<string[]>()!;
            Assert.Contains("scio_create_elements", foundNames);
            Assert.Equal("scio_list_elements", resultObj["descName"]!.Value<string>());

            // 4. Subsequent calls hit cached hydration (no redundant IPC calls)
            int fetchesAfterHydration = fetchCount;
            var listResp = await host.HandleJsonRpcLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "scio_list_tools",
                    ["arguments"] = new JObject { ["query"] = "level" }
                }
            }.ToString(), CancellationToken.None);
            Assert.False(listResp!["result"]!["isError"]!.Value<bool>());
            Assert.Equal(fetchesAfterHydration, fetchCount);
        }

        [Fact]
        public void ToolPackResolver_IncludesAllModulePacksByDefault()
        {
            var active = ToolPackResolver.ResolveActivePacks(null);
            Assert.Contains("modeling", active);
            Assert.Contains("interop", active);
            Assert.Contains("cad_ifc", active);
            Assert.Contains("iso19650", active);
            Assert.Contains("documentation", active);
            Assert.Contains("audit", active);
            Assert.Contains("structure", active);
            Assert.Contains("mep", active);
        }

        [Fact]
        public async Task CodeMode_TraceModeNoneAndErrors_OmitsOrFiltersTraceAndPreservesSec01()
        {
            var registry = new ServerToolRegistry { MockMode = true };
            var host = new McpStdioHost(registry, schemaMode: "codemode");

            var noneResp = await host.HandleJsonRpcLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 10,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "scio_code_mode",
                    ["arguments"] = new JObject
                    {
                        ["trace_mode"] = "none",
                        ["code"] = "const h = scio.call('scio_health', {}); return { ok: true, h };"
                    }
                }
            }.ToString(), CancellationToken.None);

            var noneData = noneResp!["result"]!["structuredContent"]!["data"] as JObject;
            Assert.NotNull(noneData);
            Assert.Null(noneData!["trace"]);
            Assert.Equal("none", noneData["stats"]!["trace_mode"]!.Value<string>());

            var errResp = await host.HandleJsonRpcLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 11,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "scio_code_mode",
                    ["arguments"] = new JObject
                    {
                        ["trace_mode"] = "errors",
                        ["code"] = "scio.call('scio_health', {}); return { done: 1 };"
                    }
                }
            }.ToString(), CancellationToken.None);

            var errData = errResp!["result"]!["structuredContent"]!["data"] as JObject;
            Assert.NotNull(errData);
            var errTrace = errData!["trace"] as JArray;
            Assert.NotNull(errTrace);
            Assert.Empty(errTrace!);

            // SEC-01: when trace_mode='none', stats.captured_view=true stamped by CodeModeTool still authorizes inline image
            string fakePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sutra-trace-none.png");
            var cmAuthorized = new JObject
            {
                ["result"] = new JObject { ["image_path"] = fakePath },
                ["stats"] = new JObject { ["captured_view"] = true, ["trace_mode"] = "none" }
            };
            Assert.Equal(fakePath, McpStdioHost.ExtractCapturedImagePath(CodeModeTool.ToolName, new JObject(), cmAuthorized));
        }

        [Fact]
        public async Task ResourcesList_IsConstantSizeInCodeMode_AndExposesResourceTemplates()
        {
            var cmRegistry = new ServerToolRegistry { MockMode = true };
            var cmHost = new McpStdioHost(cmRegistry, schemaMode: "codemode");

            // 1. resources/list in codemode omits per-tool contract entries (O(1))
            var cmResResp = await cmHost.HandleJsonRpcLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"resources/list\",\"params\":{}}",
                CancellationToken.None);
            var cmResources = cmResResp!["result"]!["resources"] as JArray;
            Assert.NotNull(cmResources);
            Assert.DoesNotContain(cmResources!, r => (r.Value<string>("uri") ?? "").StartsWith("scio://contract/tools/"));
            Assert.Contains(cmResources!, r => r.Value<string>("uri") == "sutra://standards/index");

            // 2. resources/templates/list advertises the tool-contract and standard-profile templates
            var tmplResp = await cmHost.HandleJsonRpcLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"resources/templates/list\",\"params\":{}}",
                CancellationToken.None);
            var templates = tmplResp!["result"]!["resourceTemplates"] as JArray;
            Assert.NotNull(templates);
            Assert.Contains(templates!, t => t.Value<string>("uriTemplate") == "scio://contract/tools/{name}");
            Assert.Contains(templates!, t => t.Value<string>("uriTemplate") == "sutra://standards/{name}");

            // 3. resources/read still resolves any tool contract on demand in codemode
            var readResp = await cmHost.HandleJsonRpcLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"resources/read\",\"params\":{\"uri\":\"scio://contract/tools/scio_health\"}}",
                CancellationToken.None);
            var contents = readResp!["result"]!["contents"] as JArray;
            Assert.NotNull(contents);
            Assert.Single(contents!);
            Assert.Contains("scio_health", contents![0]!.Value<string>("text") ?? "");

            // 4. full mode preserves per-tool contract enumeration in resources/list
            var fullRegistry = new ServerToolRegistry { MockMode = true };
            var fullHost = new McpStdioHost(fullRegistry, schemaMode: "full");
            var fullResResp = await fullHost.HandleJsonRpcLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"resources/list\",\"params\":{}}",
                CancellationToken.None);
            var fullResources = fullResResp!["result"]!["resources"] as JArray;
            Assert.NotNull(fullResources);
            Assert.Contains(fullResources!, r => r.Value<string>("uri") == "scio://contract/tools/scio_health");
        }

        [Fact]
        public async Task CodeMode_SupportsBitwiseExponentiationAndRegexLiterals()
        {
            var registry = new ServerToolRegistry { MockMode = true };
            var host = new McpStdioHost(registry, schemaMode: "codemode");

            string script = @"
var x = (123.7 | 0);
var mask = (1 | 4) & 5;
var xr = 6 ^ 3;
var neg = ~0;
var sh = (1 << 4) >> 2;
var ush = (-1 >>> 24);
var pw = 2 ** 3;
var acc = 3; acc |= 4; acc &= 5; acc ^= 1; acc %= 3;
var divCheck = (10 + 20) / 2;
var matched = /SS\.HH|BAÑO/i.test('Nivel 1 | ss.hh');
var parts = 'Walls | Nivel 1 | 200'.split(/\s*\|\s*/);
var cleaned = 'a|b|c'.replace(/a|c/g, 'X');
return { x, mask, xr, neg, sh, ush, pw, acc, divCheck, matched, parts, cleaned };
";

            var resp = await host.HandleJsonRpcLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 20,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "scio_code_mode",
                    ["arguments"] = new JObject { ["code"] = script }
                }
            }.ToString(), CancellationToken.None);

            Assert.NotNull(resp);
            Assert.False(resp!["result"]!["isError"]!.Value<bool>());
            var res = resp["result"]!["structuredContent"]!["data"]!["result"]!;
            Assert.Equal(123, res["x"]!.Value<int>());
            Assert.Equal(5, res["mask"]!.Value<int>());
            Assert.Equal(5, res["xr"]!.Value<int>());
            Assert.Equal(-1, res["neg"]!.Value<int>());
            Assert.Equal(4, res["sh"]!.Value<int>());
            Assert.Equal(255, res["ush"]!.Value<int>());
            Assert.Equal(8, res["pw"]!.Value<int>());
            Assert.Equal(1, res["acc"]!.Value<int>());
            Assert.Equal(15, res["divCheck"]!.Value<int>());
            Assert.True(res["matched"]!.Value<bool>());
            Assert.Equal(new[] { "Walls", "Nivel 1", "200" }, res["parts"]!.ToObject<string[]>());
            Assert.Equal("X|b|X", res["cleaned"]!.Value<string>());
        }
    }
}
