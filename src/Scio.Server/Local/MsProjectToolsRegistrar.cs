using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    /// <summary>
    /// Registers Microsoft Project (.mpp via COM late-binding, .xml via MSPDI XML)
    /// server-side tools in the 'msproject' pack (MSP-01 through MSP-04).
    /// </summary>
    internal static class MsProjectToolsRegistrar
    {
        public static void RegisterAll(ServerToolRegistry registry)
        {
            Register(
                registry,
                name: "scio_msp_read",
                description: "Read tasks, WBS, outline hierarchy, dates, UniqueID (Sync ID), Text1–Text30 (or Texto1–Texto30) custom fields, costs, and resources from a Microsoft Project file (.mpp via version-independent COM or .xml via native MSPDI parser).",
                readOnly: true,
                destructive: false,
                schema: @"{
  ""type"": ""object"",
  ""properties"": {
    ""file_path"": { ""type"": ""string"", ""description"": ""Absolute path to the .mpp or MSPDI .xml file."" },
    ""name_filter"": { ""type"": ""string"", ""description"": ""Optional substring filter on task name or WBS."" },
    ""wbs_prefix"": { ""type"": ""string"", ""description"": ""Optional WBS / OutlineNumber prefix filter (e.g. '0.3')."" },
    ""leaf_only"": { ""type"": ""boolean"", ""default"": false, ""description"": ""Return only non-summary leaf tasks."" },
    ""text_fields"": { ""type"": ""array"", ""items"": { ""type"": [""string"", ""integer""] }, ""description"": ""Optional list of Text/Texto fields to read (e.g. ['Text1','Text2'] or [1,2]). Defaults to Text1..Text10 for .mpp and all present for .xml."" },
    ""include_resources"": { ""type"": ""boolean"", ""default"": true },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 10000, ""default"": 500 }
  },
  ""required"": [""file_path""],
  ""additionalProperties"": false
}",
                handler: MsProjectService.Read);

            Register(
                registry,
                name: "scio_msp_write_fields",
                description: "Write Text1–Text30 (or Texto1–Texto30, name, notes, wbs, percent_complete) fields by task UniqueID in a Microsoft Project .mpp or MSPDI .xml file. Enforces dry_run=true -> confirmation_token -> dry_run=false, optional .bak backup, and post-commit read-back.",
                readOnly: false,
                destructive: true,
                schema: @"{
  ""type"": ""object"",
  ""properties"": {
    ""file_path"": { ""type"": ""string"", ""description"": ""Absolute path to the .mpp or MSPDI .xml file."" },
    ""updates"": {
      ""type"": ""array"",
      ""description"": ""Array of {unique_id, fields: {text1, text2, ...}} entries to write."",
      ""items"": {
        ""type"": ""object"",
        ""properties"": {
          ""unique_id"": { ""type"": ""integer"", ""minimum"": 1 },
          ""fields"": { ""type"": ""object"" }
        },
        ""required"": [""unique_id""]
      }
    },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"", ""description"": ""Token returned by dry_run=true, required when dry_run=false."" },
    ""create_backup"": { ""type"": ""boolean"", ""default"": true, ""description"": ""Write a .bak copy next to the file before saving."" }
  },
  ""required"": [""file_path"", ""updates""],
  ""additionalProperties"": false
}",
                handler: MsProjectService.WriteFields);

            Register(
                registry,
                name: "scio_msp_add_tasks",
                description: "Add new tasks (e.g. discipline variants [2]/[3]) into a Microsoft Project .mpp or MSPDI .xml file, optionally copying dates and outline level from an existing task (after_unique_id / copy_dates_from_unique_id). Enforces dry_run=true -> confirmation_token -> dry_run=false.",
                readOnly: false,
                destructive: true,
                schema: @"{
  ""type"": ""object"",
  ""properties"": {
    ""file_path"": { ""type"": ""string"", ""description"": ""Absolute path to the .mpp or MSPDI .xml file."" },
    ""tasks"": {
      ""type"": ""array"",
      ""description"": ""Array of task specs {name, after_unique_id?, copy_dates_from_unique_id?, start?, finish?, outline_level?, fields?: {text1, text2}}."",
      ""items"": {
        ""type"": ""object"",
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""after_unique_id"": { ""type"": ""integer"", ""minimum"": 1 },
          ""copy_dates_from_unique_id"": { ""type"": ""integer"", ""minimum"": 1 },
          ""start"": { ""type"": ""string"" },
          ""finish"": { ""type"": ""string"" },
          ""outline_level"": { ""type"": ""integer"", ""minimum"": 1 },
          ""fields"": { ""type"": ""object"" }
        },
        ""required"": [""name""]
      }
    },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"", ""description"": ""Token returned by dry_run=true, required when dry_run=false."" },
    ""create_backup"": { ""type"": ""boolean"", ""default"": true }
  },
  ""required"": [""file_path"", ""tasks""],
  ""additionalProperties"": false
}",
                handler: MsProjectService.AddTasks);

            Register(
                registry,
                name: "scio_msp_export",
                description: "Export a Microsoft Project (.mpp or .xml) schedule to CSV or MSPDI XML in %USERPROFILE%\\.scio\\salidas\\, with optional automatic ingestion into local SQLite (scio_query_local) for 4D/5D analysis and S-curves.",
                readOnly: false,
                destructive: false,
                schema: @"{
  ""type"": ""object"",
  ""properties"": {
    ""file_path"": { ""type"": ""string"", ""description"": ""Absolute path to the .mpp or MSPDI .xml file."" },
    ""format"": { ""type"": ""string"", ""enum"": [""csv"", ""xml"", ""mspdi""], ""default"": ""csv"" },
    ""load_to_sqlite"": { ""type"": ""boolean"", ""default"": true, ""description"": ""Ingest exported CSV into local SQLite for scio_query_local."" },
    ""leaf_only"": { ""type"": ""boolean"", ""default"": false },
    ""text_fields"": { ""type"": ""array"", ""items"": { ""type"": [""string"", ""integer""] }, ""description"": ""Text fields to include in CSV export (defaults to Text1..Text5)."" }
  },
  ""required"": [""file_path""],
  ""additionalProperties"": false
}",
                handler: MsProjectService.Export);
        }

        private static void Register(
            ServerToolRegistry registry,
            string name,
            string description,
            bool readOnly,
            bool destructive,
            string schema,
            Func<JObject, JObject> handler)
        {
            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = name,
                    Pack = "msproject",
                    Description = description,
                    ReadOnly = readOnly,
                    Destructive = destructive,
                    OpenWorld = true,
                    ServerSide = true,
                    InputSchema = JObject.Parse(schema)
                },
                (req, ct) =>
                {
                    try
                    {
                        JObject data = handler(req.Arguments ?? new JObject());
                        return Task.FromResult(ToolResponse.Success(
                            req.RequestId,
                            data,
                            $"{name} completed."));
                    }
                    catch (ToolRefusalException tre)
                    {
                        return Task.FromResult(ToolResponse.Refusal(req.RequestId, "msp_refused", tre.Message, details: tre.Details));
                    }
                    catch (Exception ex)
                    {
                        return Task.FromResult(ToolResponse.Failure(req.RequestId, "msp_error", ex.Message));
                    }
                });
        }
    }
}
