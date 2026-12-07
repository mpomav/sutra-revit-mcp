using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    /// <summary>
    /// Registers Autodesk Navisworks Manage (Scio.Navisworks) remote tools routed via CadPipeClient.
    /// </summary>
    internal static class NavisToolsRegistrar
    {
        public static void RegisterAll(ServerToolRegistry registry)
        {
            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_context",
                RemoteCommand = "navis_context",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = true,
                Description = "Inspect live Autodesk Navisworks Manage session context: active NWD/NWF file, units, appended models, saved viewpoints count, selection sets count, current selection, and Clash Detective test summary.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""include_models"": { ""type"": ""boolean"", ""default"": true }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_clashes",
                RemoteCommand = "navis_clashes",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = true,
                Description = "Inspect Navisworks Clash Detective tests and clash results (summary, results, export_csv to %USERPROFILE%\\.scio\\salidas\\ for scio_query_local SQLite).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": { ""type"": ""string"", ""enum"": [""summary"", ""results"", ""export_csv""], ""default"": ""summary"" },
    ""test_name"": { ""type"": ""string"", ""description"": ""Optional clash test name filter."" },
    ""status_filter"": { ""type"": ""string"", ""enum"": [""all"", ""new"", ""active"", ""reviewed"", ""approved"", ""resolved""], ""default"": ""all"" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 5000, ""default"": 200 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_viewpoints",
                RemoteCommand = "navis_viewpoints",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "List saved Navisworks viewpoints/folders or activate a saved viewpoint by name.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": { ""type"": ""string"", ""enum"": [""list"", ""activate""], ""default"": ""list"" },
    ""name"": { ""type"": ""string"", ""description"": ""Viewpoint name to activate or filter."" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 1000, ""default"": 200 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_selection_sets",
                RemoteCommand = "navis_selection_sets",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "List Navisworks Selection Sets and Search Sets, or highlight/select a set in the active viewport.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": { ""type"": ""string"", ""enum"": [""list"", ""select""], ""default"": ""list"" },
    ""name"": { ""type"": ""string"", ""description"": ""Selection/Search Set name to filter or select."" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 1000, ""default"": 200 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_properties",
                RemoteCommand = "navis_properties",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = true,
                Description = "Read Navisworks PropertyCategories and DataProperties from currently selected model items (or first matching items by name).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""name_filter"": { ""type"": ""string"", ""description"": ""Optional item DisplayName substring when nothing is selected."" },
    ""category_filter"": { ""type"": ""string"", ""description"": ""Optional PropertyCategory DisplayName substring."" },
    ""property_filter"": { ""type"": ""string"", ""description"": ""Optional DataProperty DisplayName substring."" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 200, ""default"": 25 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_search",
                RemoteCommand = "navis_search",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Search Navisworks model items by display name, category/property value, and optionally select matches in the active viewport. Read-only when select_matches is false (default).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""name_contains"": { ""type"": ""string"" },
    ""category"": { ""type"": ""string"" },
    ""property"": { ""type"": ""string"" },
    ""value_contains"": { ""type"": ""string"" },
    ""select_matches"": { ""type"": ""boolean"", ""default"": false },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""default"": 100 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_bbox",
                RemoteCommand = "navis_bbox",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = true,
                Description = "Compute 3D bounding boxes (min, max, center, size) and units for appended Navisworks models, current selection, or items matching name_filter.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""scope"": { ""type"": ""string"", ""enum"": [""auto"", ""models"", ""selection"", ""search""], ""default"": ""auto"", ""description"": ""Target scope: 'auto' uses search if name_filter is set, selection if active, else all appended models."" },
    ""name_filter"": { ""type"": ""string"", ""description"": ""Optional model/item DisplayName substring (matches model roots first)."" },
    ""ignore_hidden"": { ""type"": ""boolean"", ""default"": true, ""description"": ""Exclude hidden items from BoundingBox calculation."" },
    ""units"": { ""type"": ""string"", ""enum"": [""document"", ""meters"", ""millimeters"", ""feet""], ""default"": ""document"", ""description"": ""Output coordinate units."" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""default"": 50 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_model_transform",
                RemoteCommand = "navis_model_transform",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = true,
                Description = "Inspect each appended Navisworks model's 3D transform (translation, rotation in Euler/axis-angle/quaternion, scale, reflection, units, and up/north vectors).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""name_filter"": { ""type"": ""string"", ""description"": ""Optional model file/root DisplayName substring."" },
    ""units"": { ""type"": ""string"", ""enum"": [""document"", ""meters"", ""millimeters"", ""feet""], ""default"": ""document"", ""description"": ""Output translation units."" }
  },
  ""additionalProperties"": false
}")
            });
        }
    }
}
