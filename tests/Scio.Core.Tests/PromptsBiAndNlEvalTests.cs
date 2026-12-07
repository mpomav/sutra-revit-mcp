using System;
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
    [Collection("ProcessState")]
    public sealed class PromptsBiAndNlEvalTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _prevDataRoot;

        public PromptsBiAndNlEvalTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "sutra-bi-prompts-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
            _prevDataRoot = Environment.GetEnvironmentVariable("SCIO_DATA_ROOT");
            Environment.SetEnvironmentVariable("SCIO_DATA_ROOT", _tempRoot);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("SCIO_DATA_ROOT", _prevDataRoot);
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, true);
            }
            catch { }
        }

        private static async Task<JObject> CallToolAsync(McpStdioHost host, int id, string name, JObject arguments)
        {
            var req = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = name,
                    ["arguments"] = arguments
                }
            };
            JObject? resp = await host.HandleJsonRpcLineAsync(req.ToString(), CancellationToken.None);
            Assert.NotNull(resp);
            JObject? structured = resp!["result"]?["structuredContent"] as JObject;
            Assert.NotNull(structured);
            Assert.True(structured!.Value<bool>("ok"), structured.ToString());
            return structured["data"] as JObject ?? new JObject();
        }

        [Fact]
        public async Task McpStdioHost_Advertises_And_Serves_BuiltIn_Prompts()
        {
            var registry = new ServerToolRegistry();
            var host = new McpStdioHost(registry, "codemode");

            JObject? init = await host.HandleJsonRpcLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}",
                CancellationToken.None);
            Assert.NotNull(init);
            Assert.NotNull(init!["result"]?["capabilities"]?["prompts"]);

            JObject? list = await host.HandleJsonRpcLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"prompts/list\",\"params\":{}}",
                CancellationToken.None);
            var prompts = list?["result"]?["prompts"] as JArray;
            Assert.NotNull(prompts);
            Assert.True(prompts!.Count >= 5);
            Assert.Contains(prompts, p => p.Value<string>("name") == "sutra_takeoff_cutoff");
            Assert.Contains(prompts, p => p.Value<string>("name") == "sutra_bi_powerbi_package");

            JObject? got = await host.HandleJsonRpcLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"prompts/get\",\"params\":{\"name\":\"sutra_takeoff_cutoff\",\"arguments\":{\"cutoff_date\":\"2026-12-01\",\"cutoff_label\":\"Corte-04\",\"model_name\":\"Puente-Vial.rvt\"}}}",
                CancellationToken.None);
            var messages = got?["result"]?["messages"] as JArray;
            Assert.NotNull(messages);
            string text = messages![0]?["content"]?["text"]?.ToString() ?? string.Empty;
            Assert.Contains("Corte-04", text);
            Assert.Contains("2026-12-01", text);
            Assert.Contains("Puente-Vial.rvt", text);

            JObject? missing = await host.HandleJsonRpcLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"prompts/get\",\"params\":{\"name\":\"non_existent_prompt\"}}",
                CancellationToken.None);
            Assert.Equal(-32602, missing?["error"]?.Value<int>("code"));
        }

        [Fact]
        public async Task BiExportTool_Tracks_Cutoffs_Computes_SCurve_And_Exports_PowerBi_Package()
        {
            var registry = new ServerToolRegistry();
            var host = new McpStdioHost(registry, "full");

            string salidas = ScioPaths.SalidasDir();
            Directory.CreateDirectory(salidas);

            string csv1 = Path.Combine(salidas, "metrado_corte1.csv");
            File.WriteAllText(csv1,
                "documento,origen,element_id,unique_id,partida,categoria,familia,tipo,nivel,volumen_m3,area_m2,longitud_m\n" +
                "ObraVial.rvt,Host,101,u-101,01.01 Concreto Cimentacion,Structural Foundations,Zapata,Z1,N1,100.0,40.0,10.0\n" +
                "ObraVial.rvt,Host,102,u-102,01.02 Muros Contencion,Walls,Muro,M1,N1,50.0,60.0,12.0\n",
                Encoding.UTF8);

            string csv2 = Path.Combine(salidas, "metrado_corte2.csv");
            File.WriteAllText(csv2,
                "documento,origen,element_id,unique_id,partida,categoria,familia,tipo,nivel,volumen_m3,area_m2,longitud_m\n" +
                "ObraVial.rvt,Host,101,u-101,01.01 Concreto Cimentacion,Structural Foundations,Zapata,Z1,N1,150.0,60.0,15.0\n" +
                "ObraVial.rvt,Host,102,u-102,01.02 Muros Contencion,Walls,Muro,M1,N1,150.0,120.0,25.0\n",
                Encoding.UTF8);

            string? run1 = SqliteIngestor.TryIngestResultSync("scio_metrado_partidas", new JObject { ["archivo_csv"] = csv1, ["documento"] = "ObraVial.rvt" }, "ObraVial.rvt");
            Thread.Sleep(50);
            string? run2 = SqliteIngestor.TryIngestResultSync("scio_metrado_partidas", new JObject { ["archivo_csv"] = csv2, ["documento"] = "ObraVial.rvt" }, "ObraVial.rvt");

            Assert.False(string.IsNullOrWhiteSpace(run1));
            Assert.False(string.IsNullOrWhiteSpace(run2));

            JObject tag1 = await CallToolAsync(host, 10, "scio_bi_export", new JObject
            {
                ["operation"] = "tag_cutoff",
                ["run_id"] = run1,
                ["cutoff_date"] = "2026-10-31",
                ["cutoff_label"] = "Corte-01",
                ["planned_pct"] = 45.0,
                ["notes"] = "Primer corte mensual"
            });
            Assert.True(tag1.Value<bool>("ok"));

            JObject tag2 = await CallToolAsync(host, 11, "scio_bi_export", new JObject
            {
                ["operation"] = "tag_cutoff",
                ["run_id"] = run2,
                ["cutoff_date"] = "2026-11-30",
                ["cutoff_label"] = "Corte-02",
                ["planned_pct"] = 95.0,
                ["notes"] = "Segundo corte mensual"
            });
            Assert.True(tag2.Value<bool>("ok"));

            JObject listed = await CallToolAsync(host, 12, "scio_bi_export", new JObject
            {
                ["operation"] = "list_cutoffs",
                ["model_name"] = "ObraVial.rvt"
            });
            Assert.Equal(2, listed.Value<int>("count"));

            JObject scurve = await CallToolAsync(host, 13, "scio_bi_export", new JObject
            {
                ["operation"] = "scurve",
                ["model_name"] = "ObraVial.rvt"
            });
            var series = scurve["series"] as JArray;
            Assert.NotNull(series);
            Assert.Equal(2, series!.Count);
            Assert.Equal("Corte-01", series[0].Value<string>("cutoff_label"));
            Assert.Equal(150.0, series[0].Value<double>("total_volume_m3"), 3);
            Assert.Equal(50.0, series[0].Value<double>("actual_pct"), 2);
            Assert.Equal(5.0, series[0].Value<double>("variance_pct"), 2);

            Assert.Equal("Corte-02", series[1].Value<string>("cutoff_label"));
            Assert.Equal(300.0, series[1].Value<double>("total_volume_m3"), 3);
            Assert.Equal(150.0, series[1].Value<double>("delta_volume_m3"), 3);
            Assert.Equal(100.0, series[1].Value<double>("actual_pct"), 2);
            Assert.Equal(5.0, series[1].Value<double>("variance_pct"), 2);

            JObject exported = await CallToolAsync(host, 14, "scio_bi_export", new JObject
            {
                ["operation"] = "export_powerbi",
                ["model_name"] = "ObraVial.rvt",
                ["folder_name"] = "test_pbi_pkg"
            });

            var files = exported["files"] as JObject;
            Assert.NotNull(files);
            foreach (string key in new[] { "dim_cortes", "dim_partidas", "fact_metrados", "curva_s", "medidas_avance_dax", "bitacora_corte" })
            {
                string? path = files!.Value<string>(key);
                Assert.False(string.IsNullOrWhiteSpace(path));
                Assert.True(File.Exists(path), $"Expected exported file for '{key}' at {path}");
            }

            string daxText = File.ReadAllText(files!.Value<string>("medidas_avance_dax")!);
            Assert.Contains("Avance Fisico (%)", daxText);
            Assert.Contains("Variacion Curva S (pp)", daxText);
        }

        [Theory]
        [InlineData("export powerbi star schema scurve cutoff", "scio_bi_export")]
        [InlineData("compare baseline current quantity takeoff delta", "scio_progress_takeoff")]
        [InlineData("inspect civil 3d surfaces alignments corridors pipe networks", "scio_c3d_inspect")]
        [InlineData("civil 3d property sets", "scio_c3d_property_sets")]
        [InlineData("progresiva desfase station offset alignment", "scio_c3d_station_offset")]
        [InlineData("validate ISO 19650 naming schema nomenclature", "scio_naming")]
        [InlineData("vectorize raster image floor plan into walls or detail lines", "scio_plan_from_image")]
        [InlineData("query local sqlite runs aggregate", "scio_query_local")]
        [InlineData("navisworks clash detective results summary", "scio_navis_clashes")]
        [InlineData("navisworks saved viewpoints activate", "scio_navis_viewpoints")]
        public async Task NaturalLanguage_ToolSelection_Eval_Routes_To_Expected_Tool(string nlPrompt, string expectedTool)
        {
            var registry = new ServerToolRegistry();
            var host = new McpStdioHost(registry, "full");

            JObject res = await CallToolAsync(host, 20, "scio_suggest_workflow", new JObject
            {
                ["goal"] = nlPrompt,
                ["limit"] = 5
            });

            var matches = res["matching_tools"] as JArray;
            Assert.NotNull(matches);
            Assert.Contains(matches!, m => string.Equals(m.Value<string>("name"), expectedTool, StringComparison.Ordinal));
        }
    }
}
