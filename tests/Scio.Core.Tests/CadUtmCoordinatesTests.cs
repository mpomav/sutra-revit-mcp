using System.Linq;
using Newtonsoft.Json.Linq;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    public sealed class CadUtmCoordinatesTests
    {
        [Fact]
        public void Cad_texts_schema_exposes_origin_extents_and_units_override()
        {
            var registry = new ServerToolRegistry { MockMode = true };
            _ = new McpStdioHost(registry, "full");

            var desc = registry.FindDescriptor("scio_cad_texts");
            Assert.NotNull(desc);

            var props = Assert.IsType<JObject>(desc!.InputSchema["properties"]);
            Assert.NotNull(props["origin_mm"]);
            Assert.Equal("array", props["origin_mm"]!.Value<string>("type"));
            Assert.Equal(2, props["origin_mm"]!.Value<int>("minItems"));
            Assert.Equal(2, props["origin_mm"]!.Value<int>("maxItems"));

            Assert.NotNull(props["include_extents"]);
            Assert.Equal("boolean", props["include_extents"]!.Value<string>("type"));
            Assert.False(props["include_extents"]!.Value<bool>("default"));

            Assert.NotNull(props["units_override"]);
            var unitsEnum = Assert.IsType<JArray>(props["units_override"]!["enum"]).Select(t => t.ToString()).ToArray();
            Assert.Contains("m", unitsEnum);
            Assert.Contains("cm", unitsEnum);
            Assert.Contains("mm", unitsEnum);
        }

        [Fact]
        public void Cad_entities_schema_exposes_lines_min_length_origin_extents_and_units_override()
        {
            var registry = new ServerToolRegistry { MockMode = true };
            _ = new McpStdioHost(registry, "full");

            var desc = registry.FindDescriptor("scio_cad_entities");
            Assert.NotNull(desc);

            var props = Assert.IsType<JObject>(desc!.InputSchema["properties"]);

            var typesEnum = Assert.IsType<JArray>(props["types"]!["items"]!["enum"]).Select(t => t.ToString()).ToArray();
            Assert.Contains("TEXT", typesEnum);
            Assert.Contains("MTEXT", typesEnum);
            Assert.Contains("INSERT", typesEnum);
            Assert.Contains("HATCH", typesEnum);
            Assert.Contains("LINE", typesEnum);
            Assert.Contains("LWPOLYLINE", typesEnum);
            Assert.Contains("ACAD_TABLE", typesEnum);

            Assert.NotNull(props["origin_mm"]);
            Assert.NotNull(props["include_extents"]);
            Assert.NotNull(props["units_override"]);
            Assert.NotNull(props["min_length_mm"]);
            Assert.Equal(0, props["min_length_mm"]!.Value<double>("default"));
        }

        [Fact]
        public void Double_mm_preserves_utm_northing_above_int32_max()
        {
            // Paita UTM Northing ~9,432,100 m => ~9.4321e9 mm (> int.MaxValue = 2,147,483,647)
            double utmNorthingMeters = 9_432_156.78;
            double scaleToMm = 1000.0;
            double yMm = System.Math.Round(utmNorthingMeters * scaleToMm, 1);

            Assert.True(yMm > int.MaxValue);
            Assert.Equal(9_432_156_780.0, yMm);

            // Shifting by origin_mm reduces large UTM numbers to small local values
            double originYMm = 9_432_100_000.0;
            double relYMm = System.Math.Round(yMm - originYMm, 1);
            Assert.Equal(56_780.0, relYMm);

            // Int64 dedupe bucketing distinguishes rows separated by 200 mm at UTM scale
            long bucketRow1 = (long)System.Math.Round(yMm / 5.0);
            long bucketRow2 = (long)System.Math.Round((yMm + 200.0) / 5.0);
            Assert.NotEqual(bucketRow1, bucketRow2);
        }
    }
}
