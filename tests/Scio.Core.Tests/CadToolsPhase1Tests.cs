using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    public sealed class CadToolsPhase1Tests
    {
        private static ServerToolRegistry CreateFullRegistry(bool mock = false)
        {
            var registry = new ServerToolRegistry
            {
                MockMode = mock,
                ActivePacks = ToolPackResolver.ResolveActivePacks(new[] { "all" })
            };
            _ = new McpStdioHost(registry, "full");
            return registry;
        }

        [Fact]
        public void Cad_draft_schema_includes_draw_layered_dim_chain_and_compact_options()
        {
            var registry = CreateFullRegistry();
            ToolDescriptor? tool = registry.ListVisibleTools().FirstOrDefault(t => t.Name == "scio_cad_draft");
            Assert.NotNull(tool);
            Assert.Equal("cad", tool!.TargetHost);
            Assert.Equal("cad_draft", tool.RemoteCommand);

            var ops = tool.InputSchema["properties"]!["operation"]!["enum"]!.Values<string>().ToArray();
            Assert.Contains("draw_layered", ops);
            Assert.Contains("draw_batch", ops);
            Assert.Contains("setup_styles", ops);
            Assert.Contains("list_blocks", ops);

            var props = (JObject)tool.InputSchema["properties"]!;
            Assert.NotNull(props["default_layer"]);
            Assert.NotNull(props["layer_by_kind"]);
            Assert.NotNull(props["return_handles"]);
            Assert.NotNull(props["setup_layers"]);
            Assert.NotNull(props["layers"]!["oneOf"]);

            var itemKinds = props["items"]!["items"]!["properties"]!["kind"]!["enum"]!.Values<string>().ToArray();
            Assert.Contains("dim_chain", itemKinds);
        }

        [Fact]
        public void Cad_organize_layers_tool_is_registered_with_block_and_space_controls()
        {
            var registry = CreateFullRegistry();
            ToolDescriptor? tool = registry.ListVisibleTools().FirstOrDefault(t => t.Name == "scio_cad_organize_layers");
            Assert.NotNull(tool);
            Assert.Equal("cad", tool!.TargetHost);
            Assert.Equal("cad_organize_layers", tool.RemoteCommand);
            Assert.False(tool.ReadOnly);
            Assert.True(tool.Destructive);

            var props = (JObject)tool.InputSchema["properties"]!;
            var ops = props["operation"]!["enum"]!.Values<string>().ToArray();
            Assert.Equal(new[] { "audit", "organize", "merge_layers" }, ops);

            var scopes = props["scope"]!["enum"]!.Values<string>().ToArray();
            Assert.Contains("all", scopes);
            Assert.Contains("blocks", scopes);

            var blockModes = props["block_inner_mode"]!["enum"]!.Values<string>().ToArray();
            Assert.Contains("by_layer_0", blockModes);
            Assert.Contains("by_rules", blockModes);
            Assert.Contains("keep", blockModes);

            Assert.NotNull(props["layer_map"]);
            Assert.NotNull(props["rules"]);
            Assert.NotNull(props["layer_definitions"]);
            Assert.NotNull(props["sync_attributes"]);
            Assert.NotNull(props["purge_empty_layers"]);
            Assert.True(props["dry_run"]!["default"]!.Value<bool>());
        }

        [Fact]
        public void Cad_blocks_tool_is_registered_with_library_generator_and_batch_insert()
        {
            var registry = CreateFullRegistry();
            ToolDescriptor? tool = registry.ListVisibleTools().FirstOrDefault(t => t.Name == "scio_cad_blocks");
            Assert.NotNull(tool);
            Assert.Equal("cad", tool!.TargetHost);
            Assert.Equal("cad_blocks", tool.RemoteCommand);
            Assert.False(tool.ReadOnly);

            var props = (JObject)tool.InputSchema["properties"]!;
            var ops = props["operation"]!["enum"]!.Values<string>().ToArray();
            Assert.Equal(
                new[] { "list_library", "define_block", "import_from_dwg", "insert_batch", "replace_block", "schedule" },
                ops);

            Assert.NotNull(props["library_paths"]);
            Assert.NotNull(props["dwg_path"]);
            Assert.NotNull(props["placements"]);
            Assert.NotNull(props["attributes"]);
            Assert.NotNull(props["auto_import"]);
            Assert.NotNull(props["save_to_library"]);
            Assert.NotNull(props["normalize_layer_0"]);
            Assert.True(props["dry_run"]!["default"]!.Value<bool>());
        }

        [Fact]
        public async Task New_cad_tools_dispatch_cleanly_in_mock_mode()
        {
            var registry = CreateFullRegistry(mock: true);

            var r1 = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_cad_organize_layers",
                Arguments = new JObject { ["operation"] = "audit" }
            }, CancellationToken.None);
            Assert.True(r1.Ok);

            var r2 = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_cad_blocks",
                Arguments = new JObject { ["operation"] = "list_library" }
            }, CancellationToken.None);
            Assert.True(r2.Ok);
        }

        [Fact]
        public void Audit_log_handles_string_active_document_without_jvalue_crash()
        {
            var registry = CreateFullRegistry(mock: true);
            ToolDescriptor? draftDesc = registry.FindDescriptor("scio_cad_draft");
            Assert.NotNull(draftDesc);

            var req = new ToolRequest
            {
                Tool = "scio_cad_draft",
                Arguments = new JObject { ["operation"] = "list_blocks" }
            };
            var resp = ToolResponse.Success(
                req.RequestId,
                new JObject
                {
                    ["operation"] = "list_blocks",
                    ["active_document"] = "Drawing1.dwg",
                    ["count"] = 0,
                    ["blocks"] = new JArray()
                },
                "ok",
                VerificationStatus.Verified,
                hostVerified: true);

            string tempDb = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sutra-audit-jvalue-" + System.Guid.NewGuid().ToString("N") + ".db");
            try
            {
                AuditLogTool.RecordFromDispatch(registry, req, resp, draftDesc, 12, tempDb);
                var queried = SqliteIngestor.QueryAuditLog("scio_cad_draft", null, null, null, null, 5, tempDb);
                var rows = Assert.IsType<JArray>(queried["rows"]);
                Assert.Single(rows);
                Assert.Equal("Drawing1.dwg", rows[0]!["document_title"]!.Value<string>());
            }
            finally
            {
                try { if (System.IO.File.Exists(tempDb)) System.IO.File.Delete(tempDb); } catch { }
            }
        }

        [Fact]
        public async Task Code_mode_describe_and_tryCall_work_for_mutating_cad_tools()
        {
            var registry = CreateFullRegistry(mock: true);

            var descReply = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_code_mode",
                Arguments = new JObject
                {
                    ["code"] = "return scio.describe('scio_cad_write');",
                    ["read_only"] = false
                }
            }, CancellationToken.None);
            Assert.True(descReply.Ok, descReply.Error?.Message);

            var listReply = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_code_mode",
                Arguments = new JObject
                {
                    ["code"] = "return scio.tryCall('scio_cad_draft', {operation:'list_blocks'});",
                    ["read_only"] = true
                }
            }, CancellationToken.None);
            Assert.True(listReply.Ok, listReply.Error?.Message);

            var drawReply = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_code_mode",
                Arguments = new JObject
                {
                    ["code"] = "return scio.tryCall('scio_cad_draft', {operation:'draw_layered', dry_run:true, layers:{'A-WALL':{L:[[0,0,10,0]]}}});",
                    ["read_only"] = false
                }
            }, CancellationToken.None);
            Assert.True(drawReply.Ok, drawReply.Error?.Message);
        }

        [Fact]
        public void Mixed_cad_tools_allow_read_only_operations()
        {
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_cad_organize_layers", new JObject { ["operation"] = "audit" }));
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_cad_organize_layers", new JObject()));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_cad_organize_layers", new JObject { ["operation"] = "organize" }));

            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_cad_blocks", new JObject { ["operation"] = "list_library" }));
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_cad_blocks", new JObject { ["operation"] = "schedule" }));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_cad_blocks", new JObject { ["operation"] = "schedule", ["insert_table"] = true }));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_cad_blocks", new JObject { ["operation"] = "insert_batch" }));

            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_cad_solid3d", new JObject { ["operation"] = "inspect_solids" }));
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_cad_solid3d", new JObject()));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_cad_solid3d", new JObject { ["operation"] = "extrude" }));
        }

        [Fact]
        public void Cad_solid3d_tool_is_registered_with_extrude_primitives_revolve_and_boolean()
        {
            var registry = CreateFullRegistry();
            ToolDescriptor? tool = registry.ListVisibleTools().FirstOrDefault(t => t.Name == "scio_cad_solid3d");
            Assert.NotNull(tool);
            Assert.Equal("cad", tool!.TargetHost);
            Assert.Equal("cad_solid3d", tool.RemoteCommand);

            var props = (JObject)tool.InputSchema["properties"]!;
            var ops = props["operation"]!["enum"]!.Values<string>().ToArray();
            Assert.Equal(new[] { "inspect_solids", "create_primitives", "extrude", "revolve", "boolean", "section" }, ops);
            Assert.NotNull(props["polygons"]);
            Assert.NotNull(props["boolean_op"]);
            Assert.NotNull(props["booleans"]);
            Assert.NotNull(props["keep_non_intersecting"]);
            Assert.NotNull(props["plane_point"]);
            Assert.True(props["dry_run"]!["default"]!.Value<bool>());
        }

        [Fact]
        public void Cad_materials_tool_is_registered_and_list_is_read_only()
        {
            var registry = CreateFullRegistry();
            ToolDescriptor? tool = registry.ListVisibleTools().FirstOrDefault(t => t.Name == "scio_cad_materials");
            Assert.NotNull(tool);
            Assert.Equal("cad", tool!.TargetHost);
            Assert.Equal("cad_materials", tool.RemoteCommand);

            var props = (JObject)tool.InputSchema["properties"]!;
            var ops = props["operation"]!["enum"]!.Values<string>().ToArray();
            Assert.Equal(new[] { "list", "create", "assign", "remove" }, ops);
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_cad_materials", new JObject { ["operation"] = "list" }));
            Assert.True(ToolPackResolver.IsReadOnlyActionCall("scio_cad_materials", new JObject()));
            Assert.False(ToolPackResolver.IsReadOnlyActionCall("scio_cad_materials", new JObject { ["operation"] = "assign" }));
        }

        [Fact]
        public async Task Code_mode_sandbox_supports_trig_date_try_catch_and_cad_search()
        {
            var registry = CreateFullRegistry(mock: true);

            var mathReply = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_code_mode",
                Arguments = new JObject
                {
                    ["code"] = @"
                        let caught = '';
                        try { Math.notAFunction(); } catch (e) { caught = e.code; }
                        return {
                            cos0: Math.cos(0),
                            sin90: Math.round(Math.sin(Math.PI / 2) * 1000) / 1000,
                            hypot: Math.hypot(3, 4),
                            now: Date.now() > 0,
                            caught: caught
                        };
                    ",
                    ["read_only"] = true
                }
            }, CancellationToken.None);

            Assert.True(mathReply.Ok, mathReply.Error?.Message);
            var res = (JObject)mathReply.Data!["result"]!;
            Assert.Equal(1.0, res["cos0"]!.Value<double>());
            Assert.Equal(1.0, res["sin90"]!.Value<double>());
            Assert.Equal(5.0, res["hypot"]!.Value<double>());
            Assert.True(res["now"]!.Value<bool>());
            Assert.Equal("type_error", res["caught"]!.Value<string>());

            var searchReply = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_code_mode",
                Arguments = new JObject
                {
                    ["code"] = "return scio.search('cad').tools.map(t => t.name);",
                    ["read_only"] = true
                }
            }, CancellationToken.None);
            Assert.True(searchReply.Ok, searchReply.Error?.Message);
            var names = ((JArray)searchReply.Data!["result"]!).Values<string>().ToArray();
            Assert.Contains("scio_cad_solid3d", names);
            Assert.Contains("scio_cad_materials", names);
            Assert.Contains("scio_cad_organize_layers", names);
            Assert.Contains("scio_cad_blocks", names);
        }
    }
}
