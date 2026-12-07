using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    [Collection("ProcessState")]
    public sealed class ConfigurableNamingTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _storePath;

        public ConfigurableNamingTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "sutra-naming-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _storePath = Path.Combine(_tempDir, "naming-schemas.json");
            NamingSchemaEngine.StorePathOverride = _storePath;
        }

        public void Dispose()
        {
            NamingSchemaEngine.StorePathOverride = null;
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
            }
            catch { }
        }

        [Fact]
        public void Iso19650_7_field_preset_generates_and_validates()
        {
            var schema = NamingSchemaEngine.ResolveSchema(new JObject { ["schema"] = "iso19650" });
            Assert.Equal(7, schema.Fields.Count);

            var gen = NamingSchemaEngine.Generate(schema, new JObject
            {
                ["project"] = "CARR01",
                ["originator"] = "CONS",
                ["volume"] = "TR01",
                ["level"] = "ZZ",
                ["type"] = "M3",
                ["role"] = "C",
                ["number"] = "0012"
            }, extension: "dwg");

            Assert.True(gen.Value<bool>("valid"));
            Assert.Equal("CARR01-CONS-TR01-ZZ-M3-C-0012.dwg", gen.Value<string>("code"));

            var parsed = NamingSchemaEngine.ParseAndValidate(schema, gen.Value<string>("code")!);
            Assert.True(parsed.Value<bool>("valid"));
            Assert.Equal("CARR01", parsed["fields"]!["project"]!.ToString());
            Assert.Equal("0012", parsed["fields"]!["number"]!.ToString());
        }

        [Fact]
        public void Infra10_preset_generates_10_fields_and_rejects_7_field_code()
        {
            var schema = NamingSchemaEngine.ResolveSchema(new JObject { ["schema"] = "infra_10" });
            Assert.Equal(10, schema.Fields.Count);

            var gen = NamingSchemaEngine.Generate(schema, new JObject
            {
                ["project"] = "RV01",
                ["originator"] = "CSO",
                ["functional_unit"] = "TR02",
                ["location"] = "KM010",
                ["discipline"] = "VIA",
                ["subdiscipline"] = "GEO",
                ["type"] = "M3",
                ["stage"] = "ED",
                ["number"] = "0005",
                ["revision"] = "R01"
            });

            Assert.True(gen.Value<bool>("valid"));
            Assert.Equal("RV01-CSO-TR02-KM010-VIA-GEO-M3-ED-0005-R01", gen.Value<string>("code"));

            var okCheck = NamingSchemaEngine.ParseAndValidate(schema, gen.Value<string>("code")! + ".dwg");
            Assert.True(okCheck.Value<bool>("valid"));
            Assert.Equal(10, okCheck.Value<int>("actual_fields"));

            var badCheck = NamingSchemaEngine.ParseAndValidate(schema, "RV01-CSO-TR02-ZZ-M3-C-0005.dwg");
            Assert.False(badCheck.Value<bool>("valid"));
            Assert.Equal(7, badCheck.Value<int>("actual_fields"));
            Assert.Equal(10, badCheck.Value<int>("expected_fields"));
        }

        [Fact]
        public async Task Scio_naming_tool_saves_custom_10_field_schema_and_validates_folder()
        {
            var registry = new ServerToolRegistry { MockMode = true };
            _ = new McpStdioHost(registry, "full");

            var customFields = new JArray
            {
                new JObject { ["name"] = "entidad", ["pattern"] = @"^[A-Z]{2,6}$", ["default_value"] = "ENT" },
                new JObject { ["name"] = "proyecto", ["pattern"] = @"^[A-Z0-9]{2,10}$" },
                new JObject { ["name"] = "tramo", ["pattern"] = @"^T\d{2}$" },
                new JObject { ["name"] = "sector", ["pattern"] = @"^[A-Z0-9]{2,6}$" },
                new JObject { ["name"] = "origen", ["pattern"] = @"^[A-Z0-9]{2,6}$" },
                new JObject { ["name"] = "disciplina", ["allowed_values"] = new JArray("VIA", "EST", "HID", "GEO") },
                new JObject { ["name"] = "tipo", ["allowed_values"] = new JArray("M3", "PL", "MD", "CM") },
                new JObject { ["name"] = "fase", ["allowed_values"] = new JArray("PF", "ED", "OB") },
                new JObject { ["name"] = "numero", ["pattern"] = @"^\d{4}$" },
                new JObject { ["name"] = "revision", ["pattern"] = @"^R\d{2}$" }
            };

            var saveReply = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_naming",
                Arguments = new JObject
                {
                    ["operation"] = "save_schema",
                    ["schema"] = "road_agency_10",
                    ["description"] = "Custom 10-field road agency schema",
                    ["separator"] = "-",
                    ["fields"] = customFields
                }
            }, CancellationToken.None);

            Assert.True(saveReply.Ok);
            var saveData = Assert.IsType<JObject>(saveReply.Data);
            Assert.Equal(10, saveData["schema"]!["field_count"]!.Value<int>());

            // Generate using saved schema
            var genReply = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_naming",
                Arguments = new JObject
                {
                    ["operation"] = "generate",
                    ["schema"] = "road_agency_10",
                    ["values"] = new JObject
                    {
                        ["entidad"] = "PVN",
                        ["proyecto"] = "PE3N",
                        ["tramo"] = "T01",
                        ["sector"] = "S01",
                        ["origen"] = "CONS",
                        ["disciplina"] = "VIA",
                        ["tipo"] = "M3",
                        ["fase"] = "ED",
                        ["numero"] = "0001",
                        ["revision"] = "R00"
                    },
                    ["extension"] = ".dwg"
                }
            }, CancellationToken.None);

            Assert.True(genReply.Ok);
            var genData = Assert.IsType<JObject>(genReply.Data);
            Assert.True(genData.Value<bool>("valid"));
            Assert.Equal("PVN-PE3N-T01-S01-CONS-VIA-M3-ED-0001-R00.dwg", genData.Value<string>("code"));

            // Folder validation
            string auditDir = Path.Combine(_tempDir, "deliverables");
            Directory.CreateDirectory(auditDir);
            File.WriteAllText(Path.Combine(auditDir, "PVN-PE3N-T01-S01-CONS-VIA-M3-ED-0001-R00.dwg"), "");
            File.WriteAllText(Path.Combine(auditDir, "BAD-7-FIELDS-ZZ-M3-A-0001.dwg"), "");

            var valReply = await registry.DispatchAsync(new ToolRequest
            {
                Tool = "scio_naming",
                Arguments = new JObject
                {
                    ["operation"] = "validate",
                    ["schema"] = "road_agency_10",
                    ["folder_path"] = auditDir,
                    ["extensions"] = new JArray(".dwg")
                }
            }, CancellationToken.None);

            Assert.True(valReply.Ok);
            var valData = Assert.IsType<JObject>(valReply.Data);
            Assert.Equal(2, valData.Value<int>("total_files"));
            Assert.Equal(1, valData.Value<int>("compliant_count"));
            Assert.Equal(1, valData.Value<int>("non_compliant_count"));
        }
    }
}
