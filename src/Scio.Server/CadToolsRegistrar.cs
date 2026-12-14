using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    /// <summary>
    /// Registers AutoCAD / Civil 3D (Scio.Cad) remote tools routed via CadPipeClient.
    /// </summary>
    internal static class CadToolsRegistrar
    {
        public static void RegisterAll(ServerToolRegistry registry)
        {
            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_context",
                RemoteCommand = "cad_context",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = true,
                Description = "Live AutoCAD / Civil 3D drawing context: active DWG, units, coordinate system, space/layout, current layer, selection summary, XREFs, and Civil 3D status.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""include_layers"": { ""type"": ""boolean"", ""default"": false },
    ""include_xrefs"": { ""type"": ""boolean"", ""default"": true },
    ""max_items"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""default"": 50 },
    ""document"": { ""type"": ""string"" },
    ""path"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_censo",
                RemoteCommand = "cad_censo",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = true,
                Description = "In-process AutoCAD/Civil 3D entity census grouped by type, layer, block and space. Streams full CSV to %USERPROFILE%\\.scio\\salidas\\ for scio_query_local SQLite.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""space"": { ""type"": ""string"", ""enum"": [""model"", ""paper"", ""all""], ""default"": ""model"" },
    ""layer_filter"": { ""type"": ""string"" },
    ""include_block_attributes"": { ""type"": ""boolean"", ""default"": false },
    ""max_groups"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""default"": 50 },
    ""units_override"": { ""type"": ""string"", ""enum"": [""m"", ""mm"", ""cm""] },
    ""document"": { ""type"": ""string"" },
    ""path"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_texts",
                RemoteCommand = "cad_texts",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = true,
                Description = "Read DBText, format-stripped MText, and BlockReference attribute texts from AutoCAD/Civil 3D with 64-bit double coordinates in mm (rounded to 0.1 mm, UTM-safe). Defaults to compact [x_mm, y_mm, height_mm, text, layer] rows (with optional [x1, y1, x2, y2] extents when include_extents=true), optional origin_mm relative shift (defaults to lower-left of bbox_mm when bbox_mm is set), and units_override.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""space"": { ""type"": ""string"", ""enum"": [""model"", ""paper"", ""all""], ""default"": ""model"" },
    ""layer_filter"": { ""type"": ""string"" },
    ""text_filter"": { ""type"": ""string"" },
    ""include_mtext"": { ""type"": ""boolean"", ""default"": true },
    ""include_attributes"": { ""type"": ""boolean"", ""default"": true },
    ""include_extents"": { ""type"": ""boolean"", ""default"": false },
    ""compact"": { ""type"": ""boolean"", ""default"": true },
    ""bbox_mm"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 4, ""maxItems"": 4 },
    ""bbox"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 4, ""maxItems"": 4 },
    ""origin_mm"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 2 },
    ""units_override"": { ""type"": ""string"", ""enum"": [""m"", ""mm"", ""cm""] },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 5000, ""default"": 500 },
    ""document"": { ""type"": ""string"" },
    ""path"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_export_texts",
                RemoteCommand = "cad_export_texts",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = true,
                OpenWorld = true,
                Description = "Export all matching texts and/or entities (TEXT, MTEXT, ATTRIB, INSERT, LINE, LWPOLYLINE, HATCH, ACAD_TABLE) from AutoCAD/Civil 3D (active or non-active 'document') directly to UTF-8 BOM CSV in %USERPROFILE%\\.scio\\salidas\\ with SHA-256 hash and scio_local.db ingestion (< 2 KB response).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""types"": { ""type"": ""array"", ""items"": { ""type"": ""string"", ""enum"": [""TEXT"", ""MTEXT"", ""ATTRIB"", ""INSERT"", ""LINE"", ""LWPOLYLINE"", ""POLYLINE"", ""CIRCLE"", ""ARC"", ""DIMENSION"", ""HATCH"", ""ACAD_TABLE""] } },
    ""layers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""space"": { ""type"": ""string"", ""enum"": [""model"", ""paper"", ""all""], ""default"": ""model"" },
    ""include_texts"": { ""type"": ""boolean"", ""default"": true },
    ""include_entities"": { ""type"": ""boolean"", ""default"": false },
    ""include_mtext"": { ""type"": ""boolean"", ""default"": true },
    ""include_attributes"": { ""type"": ""boolean"", ""default"": true },
    ""include_table_cells"": { ""type"": ""boolean"", ""default"": true },
    ""explode_nested"": { ""type"": ""boolean"", ""default"": true },
    ""layer_filter"": { ""type"": ""string"" },
    ""text_filter"": { ""type"": ""string"" },
    ""bbox_mm"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 4, ""maxItems"": 4 },
    ""units_override"": { ""type"": ""string"", ""enum"": [""m"", ""mm"", ""cm""] },
    ""output_path"": { ""type"": ""string"" },
    ""document"": { ""type"": ""string"" },
    ""path"": { ""type"": ""string"" },
    ""session_pid"": { ""type"": ""integer"" },
    ""session_host"": { ""type"": ""string"", ""enum"": [""autocad"", ""civil3d""] }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_open",
                RemoteCommand = "cad_open",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Open, activate, close, or list DWG documents inside a running AutoCAD / Civil 3D session, with optional per-call session_pid / session_host selection.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""action"": { ""type"": ""string"", ""enum"": [""list"", ""open"", ""activate"", ""close""] },
    ""path"": { ""type"": ""string"" },
    ""dwg_path"": { ""type"": ""string"" },
    ""title"": { ""type"": ""string"" },
    ""document_name"": { ""type"": ""string"" },
    ""read_only"": { ""type"": ""boolean"", ""default"": true },
    ""activate"": { ""type"": ""boolean"", ""default"": true },
    ""save"": { ""type"": ""boolean"", ""default"": false },
    ""session_pid"": { ""type"": ""integer"" },
    ""session_host"": { ""type"": ""string"", ""enum"": [""autocad"", ""civil3d""] }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_close",
                RemoteCommand = "cad_close",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Close an open DWG document in AutoCAD / Civil 3D by title or path (default save=false, discards unsaved changes).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""title"": { ""type"": ""string"" },
    ""document_name"": { ""type"": ""string"" },
    ""path"": { ""type"": ""string"" },
    ""dwg_path"": { ""type"": ""string"" },
    ""save"": { ""type"": ""boolean"", ""default"": false },
    ""session_pid"": { ""type"": ""integer"" },
    ""session_host"": { ""type"": ""string"", ""enum"": [""autocad"", ""civil3d""] }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_entities",
                RemoteCommand = "cad_entities",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = true,
                Description = "Compact high-density AutoCAD/Civil 3D reader for TEXT, MTEXT, INSERT (dynamic block effective name & attributes), HATCH (outer boundary polygon <= 100mm chord), LINE, LWPOLYLINE (segments [x1, y1, x2, y2, layer] with min_length_mm filter), and ACAD_TABLE (structured cells [row, col, text]). Uses 64-bit double mm rounded to 0.1 mm (UTM-safe), optional origin_mm relative shift (defaults to lower-left of bbox_mm when bbox_mm is set), include_extents, units_override, nested block traversal, spatial deduplication, bbox_mm filter, and offset/max_items pagination.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""types""],
  ""properties"": {
    ""types"": { ""type"": ""array"", ""minItems"": 1, ""items"": { ""type"": ""string"", ""enum"": [""TEXT"", ""MTEXT"", ""INSERT"", ""HATCH"", ""LINE"", ""LWPOLYLINE"", ""POLYLINE"", ""CIRCLE"", ""ARC"", ""DIMENSION"", ""ACAD_TABLE""] } },
    ""layers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""layer_match"": { ""type"": ""string"", ""enum"": [""exact"", ""contains""], ""default"": ""exact"" },
    ""bbox_mm"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 4, ""maxItems"": 4 },
    ""origin_mm"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 2 },
    ""units_override"": { ""type"": ""string"", ""enum"": [""m"", ""mm"", ""cm""] },
    ""space"": { ""type"": ""string"", ""enum"": [""model"", ""paper"", ""all""], ""default"": ""model"" },
    ""explode_nested"": { ""type"": ""boolean"", ""default"": true },
    ""include_attributes"": { ""type"": ""boolean"", ""default"": true },
    ""include_hatch_boundary"": { ""type"": ""boolean"", ""default"": true },
    ""include_extents"": { ""type"": ""boolean"", ""default"": false },
    ""include_handles"": { ""type"": ""boolean"", ""default"": false },
    ""text_contains"": { ""type"": [""string"", ""null""] },
    ""min_length_mm"": { ""type"": ""number"", ""minimum"": 0, ""default"": 0 },
    ""dedupe_tolerance_mm"": { ""type"": ""number"", ""minimum"": 0, ""default"": 5 },
    ""max_items"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 5000, ""default"": 2000 },
    ""offset"": { ""type"": ""integer"", ""minimum"": 0, ""default"": 0 },
    ""document"": { ""type"": ""string"" },
    ""path"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_c3d_inspect",
                RemoteCommand = "c3d_inspect",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = true,
                Description = "Inspect live Civil 3D domain objects in the active DWG: summary, TIN/Grid surfaces, alignments, COGO points, pipe networks, and corridors.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": { ""type"": ""string"", ""enum"": [""summary"", ""surfaces"", ""alignments"", ""cogo_points"", ""pipe_networks"", ""corridors""], ""default"": ""summary"" },
    ""name_filter"": { ""type"": ""string"" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""default"": 100 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_write",
                RemoteCommand = "cad_write",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Destructive = true,
                Description = "Transactional AutoCAD/Civil 3D write (ensure_layers, create_entities, or delete_entities by handles and/or filter_layers/types/bbox) with dry_run=true default, confirmation_token, Transaction commit, and post-commit Handle re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""operation""],
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""ensure_layers"", ""create_entities"", ""delete_entities""] },
    ""layers"": { ""type"": ""array"", ""items"": {} },
    ""filter_layers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""types"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""bbox"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 4, ""maxItems"": 4 },
    ""bbox_mm"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 4, ""maxItems"": 4 },
    ""entities"": { ""type"": ""array"", ""items"": { ""type"": ""object"", ""required"": [""kind""], ""properties"": { ""kind"": { ""type"": ""string"", ""enum"": [""line"", ""polyline"", ""circle"", ""text"", ""point""] }, ""layer"": { ""type"": ""string"" }, ""start"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 }, ""end"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 }, ""points"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 } }, ""closed"": { ""type"": ""boolean"", ""default"": false }, ""center"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 }, ""radius"": { ""type"": ""number"" }, ""position"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 }, ""text"": { ""type"": ""string"" }, ""height"": { ""type"": ""number"" } }, ""additionalProperties"": false } },
    ""handles"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_c3d_write",
                RemoteCommand = "c3d_write",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Transactional Civil 3D creation/editing (create_cogo_points, create_tin_surface, add_surface_data, create_alignment, edit_pipe_network) with dry_run=true default, confirmation_token, Transaction commit, and post-commit re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""operation""],
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""create_cogo_points"", ""create_tin_surface"", ""add_surface_data"", ""create_alignment"", ""edit_pipe_network""] },
    ""name"": { ""type"": ""string"" },
    ""layer"": { ""type"": ""string"" },
    ""points"": { ""type"": ""array"", ""items"": { ""type"": ""object"", ""required"": [""easting"", ""northing""], ""properties"": { ""easting"": { ""type"": ""number"" }, ""northing"": { ""type"": ""number"" }, ""elevation"": { ""type"": ""number"", ""default"": 0 }, ""description"": { ""type"": ""string"" }, ""name"": { ""type"": ""string"" } }, ""additionalProperties"": false } },
    ""surface_name"": { ""type"": ""string"" },
    ""breakline_handles"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""polyline_handle"": { ""type"": ""string"" },
    ""alignment_points"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 } },
    ""pipe_edits"": { ""type"": ""array"", ""items"": { ""type"": ""object"", ""required"": [""handle""], ""properties"": { ""handle"": { ""type"": ""string"" }, ""start_invert"": { ""type"": ""number"" }, ""end_invert"": { ""type"": ""number"" }, ""rim_elevation"": { ""type"": ""number"" }, ""sump_elevation"": { ""type"": ""number"" }, ""description"": { ""type"": ""string"" } }, ""additionalProperties"": false } },
    ""rebuild"": { ""type"": ""boolean"", ""default"": true },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_c3d_export",
                RemoteCommand = "c3d_export",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = true,
                OpenWorld = true,
                Description = "Generate and export Civil 3D engineering data (cogo_csv, surfaces_csv, alignments_csv, profiles_csv, corridors_csv, pipe_network_csv, surface_grid_csv, landxml) into %USERPROFILE%\\.scio\\salidas\\ with automatic SQLite ingestion for scio_query_local.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""operation""],
  ""properties"": {
    ""operation"": { ""type"": ""string"", ""enum"": [""cogo_csv"", ""surfaces_csv"", ""alignments_csv"", ""profiles_csv"", ""corridors_csv"", ""pipe_network_csv"", ""surface_grid_csv"", ""landxml""] },
    ""name_filter"": { ""type"": ""string"" },
    ""surface_name"": { ""type"": ""string"" },
    ""station_interval"": { ""type"": ""number"", ""minimum"": 0.5, ""maximum"": 1000, ""default"": 20 },
    ""grid_spacing"": { ""type"": ""number"", ""minimum"": 0.5, ""maximum"": 1000, ""default"": 10 },
    ""max_rows"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 100000, ""default"": 20000 },
    ""include_surfaces"": { ""type"": ""boolean"", ""default"": true },
    ""include_alignments"": { ""type"": ""boolean"", ""default"": true },
    ""include_cogo_points"": { ""type"": ""boolean"", ""default"": true },
    ""include_pipe_networks"": { ""type"": ""boolean"", ""default"": true }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_cleanup",
                RemoteCommand = "cad_cleanup",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Destructive = true,
                Description = "Audit and clean an AutoCAD/Civil 3D drawing: flatten to Z=0, PEDIT/join lines and arcs into polylines, sort entities by layer, detect/fix large blocks (explode/purge), and remove degenerate zero-length/empty entities. Defaults to dry_run=true with confirmation_token and post-commit verification.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""flatten"": { ""type"": ""boolean"", ""default"": true },
    ""pedit_join"": { ""type"": ""boolean"", ""default"": true },
    ""join_tolerance"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 10, ""default"": 0.001 },
    ""sort_by_layer"": { ""type"": ""boolean"", ""default"": true },
    ""normalize_bylayer"": { ""type"": ""boolean"", ""default"": true },
    ""layer_map"": { ""type"": ""object"", ""additionalProperties"": { ""type"": ""string"" } },
    ""fix_large_blocks"": { ""type"": ""boolean"", ""default"": true },
    ""max_block_entities"": { ""type"": ""integer"", ""minimum"": 10, ""maximum"": 100000, ""default"": 500 },
    ""max_block_extent"": { ""type"": ""number"", ""minimum"": 1, ""maximum"": 10000000, ""default"": 10000 },
    ""large_block_action"": { ""type"": ""string"", ""enum"": [""explode"", ""report_only""], ""default"": ""explode"" },
    ""purge_unused"": { ""type"": ""boolean"", ""default"": true },
    ""remove_degenerate"": { ""type"": ""boolean"", ""default"": true },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_point_cloud",
                RemoteCommand = "cad_point_cloud",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "AutoCAD / Civil 3D Scan-to-BIM point cloud (.rcp/.rcs) tool: inspect linked PointCloudEx entities, attach .rcp/.rcs to ModelSpace, apply/clear rectangular crop_box boundaries, or stylize (rgb, elevation, intensity, normal, classification, object_color). Mutations default to dry_run=true with confirmation_token and post-commit Handle re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": { ""type"": ""string"", ""enum"": [""inspect"", ""attach"", ""crop_box"", ""stylize""], ""default"": ""inspect"" },
    ""target_document"": { ""type"": ""string"" },
    ""path"": { ""type"": ""string"", ""description"": ""attach: absolute path to .rcp or .rcs file."" },
    ""location"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""scale"": { ""type"": ""number"", ""default"": 1 },
    ""rotation_deg"": { ""type"": ""number"", ""default"": 0 },
    ""layer"": { ""type"": ""string"" },
    ""handle"": { ""type"": ""string"", ""description"": ""crop_box/stylize: hex handle of PointCloudEx."" },
    ""min"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""max"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""clear"": { ""type"": ""boolean"", ""default"": false },
    ""invert"": { ""type"": ""boolean"", ""default"": false },
    ""replace_existing"": { ""type"": ""boolean"", ""default"": true },
    ""stylization"": { ""type"": ""string"", ""enum"": [""rgb"", ""elevation"", ""intensity"", ""normal"", ""classification"", ""object_color""] },
    ""color_scheme"": { ""type"": ""string"" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_draft",
                RemoteCommand = "cad_draft",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Atomic AutoCAD / Civil 3D automatic drafting engine: setup_styles (layers, linetypes, lineweights, TextStyle, DimStyle), draw_layered (ultra-compact token-saving drafting grouped by layer with inline layer styles and tuple primitives L/R/P/C/A/H/T/DC/DA/B in 1 transaction), draw_batch (line, rectangle, polyline with bulge/width, circle, arc, hatch, mtext, callout, dim_linear, dim_aligned, dim_radial, dim_chain, insert_block with attributes, native table; supports default_layer, layer_by_kind, inline setup_layers, and compact return_handles), or list_blocks. Mutations default to dry_run=true with confirmation_token and post-commit Handle re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""operation""],
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""setup_styles"", ""draw_batch"", ""draw_layered"", ""list_blocks""] },
    ""name_filter"": { ""type"": ""string"" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""default"": 100 },
    ""dim_style"": { ""type"": ""string"" },
    ""default_layer"": { ""type"": ""string"" },
    ""layer_by_kind"": { ""type"": ""object"", ""additionalProperties"": { ""type"": ""string"" } },
    ""return_handles"": { ""type"": ""boolean"" },
    ""setup_layers"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""name""],
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
          ""color"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
          ""linetype"": { ""type"": ""string"" },
          ""lt"": { ""type"": ""string"" },
          ""lineweight_mm"": { ""type"": ""number"" },
          ""lw"": { ""type"": ""number"" },
          ""description"": { ""type"": ""string"" },
          ""desc"": { ""type"": ""string"" },
          ""is_plottable"": { ""type"": ""boolean"" },
          ""plot"": { ""type"": ""boolean"" }
        },
        ""additionalProperties"": false
      }
    },
    ""layers"": {
      ""description"": ""For setup_styles: array of layer objects. For draw_layered: object keyed by layer name with optional style (color/linetype/lw/desc/plot) and compact primitive arrays (L, R, P, C, A, H, T, DC, DA, B)."",
      ""oneOf"": [
        {
          ""type"": ""array"",
          ""items"": {
            ""type"": ""object"",
            ""required"": [""name""],
            ""properties"": {
              ""name"": { ""type"": ""string"" },
              ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
              ""linetype"": { ""type"": ""string"" },
              ""lineweight_mm"": { ""type"": ""number"" },
              ""description"": { ""type"": ""string"" },
              ""is_plottable"": { ""type"": ""boolean"" }
            },
            ""additionalProperties"": false
          }
        },
        {
          ""type"": ""object"",
          ""additionalProperties"": {
            ""type"": ""object"",
            ""properties"": {
              ""color"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
              ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
              ""linetype"": { ""type"": ""string"" },
              ""lt"": { ""type"": ""string"" },
              ""lw"": { ""type"": ""number"" },
              ""lineweight_mm"": { ""type"": ""number"" },
              ""desc"": { ""type"": ""string"" },
              ""description"": { ""type"": ""string"" },
              ""plot"": { ""type"": ""boolean"" },
              ""is_plottable"": { ""type"": ""boolean"" },
              ""L"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 4, ""maxItems"": 4 } },
              ""R"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 4, ""maxItems"": 5 } },
              ""P"": { ""type"": ""array"", ""items"": {} },
              ""C"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 3, ""maxItems"": 3 } },
              ""A"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 5, ""maxItems"": 5 } },
              ""H"": { ""type"": ""array"", ""items"": {} },
              ""T"": { ""type"": ""array"", ""description"": ""Compact mtext tuples: [x, y, text_string, height?, align?, rot_deg?, width?]."", ""items"": { ""type"": ""array"", ""minItems"": 3 } },
              ""DC"": { ""type"": ""array"", ""items"": {} },
              ""DA"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""minItems"": 6 } },
              ""B"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""minItems"": 3 } }
            },
            ""additionalProperties"": false
          }
        }
      ]
    },
    ""text_styles"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""name""],
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""font"": { ""type"": ""string"" },
          ""height"": { ""type"": ""number"" }
        },
        ""additionalProperties"": false
      }
    },
    ""dim_styles"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""name""],
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""text_height"": { ""type"": ""number"" },
          ""arrow_size"": { ""type"": ""number"" },
          ""overall_scale"": { ""type"": ""number"" },
          ""precision"": { ""type"": ""integer"", ""minimum"": 0, ""maximum"": 8 }
        },
        ""additionalProperties"": false
      }
    },
    ""items"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""kind""],
        ""properties"": {
          ""kind"": { ""type"": ""string"", ""enum"": [""line"", ""rectangle"", ""polyline"", ""circle"", ""arc"", ""hatch"", ""mtext"", ""callout"", ""dim_linear"", ""dim_aligned"", ""dim_radial"", ""dim_chain"", ""insert_block"", ""table""] },
          ""layer"": { ""type"": ""string"" },
          ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
          ""offset"": { ""type"": ""number"" },
          ""include_total"": { ""type"": ""boolean"" },
          ""start"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""end"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""origin"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""position"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""center"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""points"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 } },
          ""bulges"": { ""type"": ""array"", ""items"": { ""type"": ""number"" } },
          ""boundary"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 } },
          ""closed"": { ""type"": ""boolean"" },
          ""width"": { ""type"": ""number"" },
          ""height"": { ""type"": ""number"" },
          ""constant_width"": { ""type"": ""number"" },
          ""radius"": { ""type"": ""number"" },
          ""start_angle_deg"": { ""type"": ""number"" },
          ""end_angle_deg"": { ""type"": ""number"" },
          ""pattern"": { ""type"": ""string"" },
          ""pattern_scale"": { ""type"": ""number"" },
          ""pattern_angle_deg"": { ""type"": ""number"" },
          ""text"": { ""type"": ""string"" },
          ""alignment"": { ""type"": ""string"" },
          ""rotation_deg"": { ""type"": ""number"" },
          ""background_mask"": { ""type"": ""boolean"" },
          ""arrow"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""landing"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""landing_length"": { ""type"": ""number"" },
          ""dim_line_point"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""chord_point"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""leader_length"": { ""type"": ""number"" },
          ""text_override"": { ""type"": ""string"" },
          ""block_name"": { ""type"": ""string"" },
          ""scale"": { ""type"": ""number"" },
          ""scale_x"": { ""type"": ""number"" },
          ""scale_y"": { ""type"": ""number"" },
          ""scale_z"": { ""type"": ""number"" },
          ""attributes"": { ""type"": ""object"" },
          ""title"": { ""type"": ""string"" },
          ""headers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
          ""rows"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } } },
          ""col_widths"": { ""type"": ""array"", ""items"": { ""type"": ""number"" } }
        },
        ""additionalProperties"": false
      }
    },
    ""criteria_ref"": { ""type"": ""object"" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_arch_plan",
                RemoteCommand = "cad_arch_plan",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Parametric AutoCAD architectural floor-plan drafting: draw_grid (axes, bubbles, partial+total dimensions), draw_walls (double-line walls with optional hatch & dimensions), draw_openings (parametric doors with swing arc & windows with glazing/tags), and draw_room_tags (area calculation, level/finish tags, optional room schedule table). Defaults to dry_run=true with confirmation_token and post-commit verification.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""operation""],
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""draw_grid"", ""draw_walls"", ""draw_openings"", ""draw_room_tags""] },
    ""origin"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""x_spacings"": { ""type"": ""array"", ""items"": { ""type"": ""number"" } },
    ""y_spacings"": { ""type"": ""array"", ""items"": { ""type"": ""number"" } },
    ""x_labels"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""y_labels"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""overhang"": { ""type"": ""number"" },
    ""bubble_radius"": { ""type"": ""number"" },
    ""text_height"": { ""type"": ""number"" },
    ""include_dimensions"": { ""type"": ""boolean"" },
    ""grid_layer"": { ""type"": ""string"" },
    ""bubble_layer"": { ""type"": ""string"" },
    ""dim_layer"": { ""type"": ""string"" },
    ""wall_layer"": { ""type"": ""string"" },
    ""hatch_layer"": { ""type"": ""string"" },
    ""door_layer"": { ""type"": ""string"" },
    ""window_layer"": { ""type"": ""string"" },
    ""tag_layer"": { ""type"": ""string"" },
    ""default_thickness"": { ""type"": ""number"" },
    ""hatch_pattern"": { ""type"": ""string"" },
    ""hatch_scale"": { ""type"": ""number"" },
    ""walls"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""start"", ""end""],
        ""properties"": {
          ""start"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""end"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""thickness"": { ""type"": ""number"" },
          ""justification"": { ""type"": ""string"", ""enum"": [""center"", ""left"", ""right""] },
          ""layer"": { ""type"": ""string"" },
          ""hatch_pattern"": { ""type"": ""string"" }
        },
        ""additionalProperties"": false
      }
    },
    ""openings"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""kind"", ""position""],
        ""properties"": {
          ""kind"": { ""type"": ""string"", ""enum"": [""door"", ""window""] },
          ""position"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""width"": { ""type"": ""number"" },
          ""wall_thickness"": { ""type"": ""number"" },
          ""rotation_deg"": { ""type"": ""number"" },
          ""swing"": { ""type"": ""string"", ""enum"": [""left"", ""right""] },
          ""tag"": { ""type"": ""string"" }
        },
        ""additionalProperties"": false
      }
    },
    ""rooms"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""name""],
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""position"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""polygon"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 } },
          ""area_m2"": { ""type"": ""number"" },
          ""level_text"": { ""type"": ""string"" },
          ""finish"": { ""type"": ""string"" }
        },
        ""additionalProperties"": false
      }
    },
    ""include_schedule_table"": { ""type"": ""boolean"" },
    ""table_position"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""table_title"": { ""type"": ""string"" },
    ""criteria_ref"": { ""type"": ""object"" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_detail",
                RemoteCommand = "cad_detail",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Parametric AutoCAD construction-detail generator: wall_section (vertical multi-layer wall detail), layer_buildup (horizontal floor/roof/pavement assembly), and spec_legend (material hatch swatch legend). Automatically generates hatches, non-overlapping callouts, partial+total dimensions, titles, and normative/book citations. Defaults to dry_run=true with confirmation_token and post-commit verification.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""operation""],
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""wall_section"", ""layer_buildup"", ""spec_legend""] },
    ""origin"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""title"": { ""type"": ""string"" },
    ""scale_label"": { ""type"": ""string"" },
    ""section_height"": { ""type"": ""number"" },
    ""section_width"": { ""type"": ""number"" },
    ""text_height"": { ""type"": ""number"" },
    ""cut_layer"": { ""type"": ""string"" },
    ""hatch_layer"": { ""type"": ""string"" },
    ""dim_layer"": { ""type"": ""string"" },
    ""note_layer"": { ""type"": ""string"" },
    ""layers_stack"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""name"", ""thickness""],
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""thickness"": { ""type"": ""number"" },
          ""spec"": { ""type"": ""string"" },
          ""hatch_pattern"": { ""type"": ""string"" },
          ""hatch_scale"": { ""type"": ""number"" },
          ""hatch_angle_deg"": { ""type"": ""number"" },
          ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 }
        },
        ""additionalProperties"": false
      }
    },
    ""items"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""name""],
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""description"": { ""type"": ""string"" },
          ""citation"": { ""type"": ""string"" },
          ""hatch_pattern"": { ""type"": ""string"" },
          ""hatch_scale"": { ""type"": ""number"" },
          ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 }
        },
        ""additionalProperties"": false
      }
    },
    ""citations"": {
      ""type"": ""array"",
      ""items"": {}
    },
    ""criteria_ref"": { ""type"": ""object"" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_mep",
                RemoteCommand = "cad_mep",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Parametric AutoCAD MEP automatic drafting: draw_pipe_run (cold/hot water, sanitary, storm, fire, gas with flow arrows, fittings, slopes & computed invert elevations), draw_duct_run (double-line HVAC supply/return/exhaust/fresh_air with centerlines & size labels), draw_electrical_layout (circuits with arcs/wire ticks, panels/luminaires/outlets/switches/detectors, and runged cable trays), and draw_mep_legend. Defaults to dry_run=true with confirmation_token and post-commit Handle re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""operation""],
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""draw_pipe_run"", ""draw_duct_run"", ""draw_electrical_layout"", ""draw_mep_legend""] },
    ""system"": { ""type"": ""string"" },
    ""layer"": { ""type"": ""string"" },
    ""center_layer"": { ""type"": ""string"" },
    ""note_layer"": { ""type"": ""string"" },
    ""circuit_layer"": { ""type"": ""string"" },
    ""fixture_layer"": { ""type"": ""string"" },
    ""tray_layer"": { ""type"": ""string"" },
    ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
    ""linetype"": { ""type"": ""string"" },
    ""points"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 } },
    ""diameter_label"": { ""type"": ""string"" },
    ""slope_percent"": { ""type"": ""number"" },
    ""start_elevation"": { ""type"": ""number"" },
    ""line_width"": { ""type"": ""number"" },
    ""width"": { ""type"": ""number"" },
    ""height"": { ""type"": ""number"" },
    ""size_label"": { ""type"": ""string"" },
    ""text_height"": { ""type"": ""number"" },
    ""flow_arrows"": { ""type"": ""boolean"" },
    ""draw_fittings"": { ""type"": ""boolean"" },
    ""include_centerline"": { ""type"": ""boolean"" },
    ""origin"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""title"": { ""type"": ""string"" },
    ""circuits"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""points""],
        ""properties"": {
          ""points"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 } },
          ""bulge"": { ""type"": ""number"" },
          ""tag"": { ""type"": ""string"" },
          ""wire_spec"": { ""type"": ""string"" },
          ""wires"": { ""type"": ""integer"", ""minimum"": 0, ""maximum"": 12 },
          ""layer"": { ""type"": ""string"" }
        },
        ""additionalProperties"": false
      }
    },
    ""fixtures"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""kind"", ""position""],
        ""properties"": {
          ""kind"": { ""type"": ""string"", ""enum"": [""panel"", ""luminaire"", ""outlet"", ""switch"", ""detector"", ""junction_box""] },
          ""position"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""size"": { ""type"": ""number"" },
          ""width"": { ""type"": ""number"" },
          ""height"": { ""type"": ""number"" },
          ""tag"": { ""type"": ""string"" },
          ""layer"": { ""type"": ""string"" }
        },
        ""additionalProperties"": false
      }
    },
    ""trays"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""points""],
        ""properties"": {
          ""points"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 } },
          ""width"": { ""type"": ""number"" },
          ""rung_spacing"": { ""type"": ""number"" },
          ""layer"": { ""type"": ""string"" }
        },
        ""additionalProperties"": false
      }
    },
    ""items"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""label""],
        ""properties"": {
          ""label"": { ""type"": ""string"" },
          ""spec"": { ""type"": ""string"" },
          ""citation"": { ""type"": ""string"" },
          ""layer"": { ""type"": ""string"" },
          ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
          ""linetype"": { ""type"": ""string"" }
        },
        ""additionalProperties"": false
      }
    },
    ""criteria_ref"": { ""type"": ""object"" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_criteria",
                RemoteCommand = "cad_criteria",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Manage and query local Sutra design-criteria JSON packs (sutra.design_criteria.v1) exported from Gemini Notebook / books and loaded via the SUTRACRITERIA AutoCAD Ribbon button: list_packs, query (by discipline/category/tags/text with resolved book citations), get_assembly, validate_values (min/max compliance check), import_pack, and get_export_prompt.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": { ""type"": ""string"", ""enum"": [""list_packs"", ""query"", ""get_assembly"", ""validate_values"", ""import_pack"", ""get_export_prompt""], ""default"": ""list_packs"" },
    ""discipline"": { ""type"": ""string"" },
    ""category"": { ""type"": ""string"" },
    ""text"": { ""type"": ""string"" },
    ""tags"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""include_assemblies"": { ""type"": ""boolean"", ""default"": true },
    ""include_cad_defaults"": { ""type"": ""boolean"", ""default"": false },
    ""active_only"": { ""type"": ""boolean"", ""default"": true },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 100, ""default"": 20 },
    ""assembly_id"": { ""type"": ""string"" },
    ""rule_id"": { ""type"": ""string"" },
    ""proposed_values"": { ""type"": ""object"" },
    ""file_path"": { ""type"": ""string"" },
    ""pack_json"": { ""type"": ""object"" },
    ""activate"": { ""type"": ""boolean"", ""default"": true }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_struct",
                RemoteCommand = "cad_struct",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Parametric AutoCAD structural drafting: draw_column_section (concrete hatch, stirrups with 135-deg hook, longitudinal bars, dims & callouts), draw_beam_section (top/bottom bars, stirrups, optional slab flange), draw_footing_detail (plan + elevation section with solado, mat rebar, Df & dims), and draw_rebar_schedule (native AutoCAD table). Supports normative citations and defaults to dry_run=true with confirmation_token and post-commit Handle re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""operation""],
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""draw_column_section"", ""draw_beam_section"", ""draw_footing_detail"", ""draw_rebar_schedule""] },
    ""origin"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""tag"": { ""type"": ""string"" },
    ""title"": { ""type"": ""string"" },
    ""scale_label"": { ""type"": ""string"" },
    ""width"": { ""type"": ""number"" },
    ""depth"": { ""type"": ""number"" },
    ""height"": { ""type"": ""number"" },
    ""cover"": { ""type"": ""number"" },
    ""bars_x"": { ""type"": ""integer"", ""minimum"": 2, ""maximum"": 20 },
    ""bars_y"": { ""type"": ""integer"", ""minimum"": 2, ""maximum"": 20 },
    ""top_bars_count"": { ""type"": ""integer"", ""minimum"": 2, ""maximum"": 20 },
    ""bottom_bars_count"": { ""type"": ""integer"", ""minimum"": 2, ""maximum"": 20 },
    ""bar_diameter_mm"": { ""type"": ""number"" },
    ""slab_thickness"": { ""type"": ""number"" },
    ""bar_label"": { ""type"": ""string"" },
    ""top_bar_label"": { ""type"": ""string"" },
    ""bottom_bar_label"": { ""type"": ""string"" },
    ""stirrup_label"": { ""type"": ""string"" },
    ""concrete_fc"": { ""type"": ""string"" },
    ""width_x"": { ""type"": ""number"" },
    ""width_y"": { ""type"": ""number"" },
    ""footing_height"": { ""type"": ""number"" },
    ""col_width"": { ""type"": ""number"" },
    ""col_depth"": { ""type"": ""number"" },
    ""df_depth"": { ""type"": ""number"" },
    ""subbase_thickness"": { ""type"": ""number"" },
    ""rebar_x_label"": { ""type"": ""string"" },
    ""rebar_y_label"": { ""type"": ""string"" },
    ""text_height"": { ""type"": ""number"" },
    ""concrete_layer"": { ""type"": ""string"" },
    ""rebar_layer"": { ""type"": ""string"" },
    ""stirrup_layer"": { ""type"": ""string"" },
    ""dim_layer"": { ""type"": ""string"" },
    ""note_layer"": { ""type"": ""string"" },
    ""headers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""rows"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } } },
    ""col_widths"": { ""type"": ""array"", ""items"": { ""type"": ""number"" } },
    ""citations"": { ""type"": ""array"", ""items"": {} },
    ""criteria_ref"": { ""type"": ""object"" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_civil_draft",
                RemoteCommand = "cad_civil_draft",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Parametric AutoCAD / Civil 3D roads & civil engineering drafting: draw_road_section (typical cross-section with lanes, crossfall, shoulders, ditches/sidewalks, hatched pavement layers, CL & dimensions), draw_culvert_section (box_culvert or pipe_culvert with solado & dims), and draw_profile_grid (longitudinal profile grid with stationing, vertical exaggeration, EG and FG curves). Supports normative citations and defaults to dry_run=true with confirmation_token and post-commit Handle re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""operation""],
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""draw_road_section"", ""draw_culvert_section"", ""draw_profile_grid""] },
    ""origin"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""title"": { ""type"": ""string"" },
    ""scale_label"": { ""type"": ""string"" },
    ""text_height"": { ""type"": ""number"" },
    ""lanes_left"": { ""type"": ""integer"", ""minimum"": 0, ""maximum"": 8 },
    ""lanes_right"": { ""type"": ""integer"", ""minimum"": 0, ""maximum"": 8 },
    ""lane_width"": { ""type"": ""number"" },
    ""crossfall_percent"": { ""type"": ""number"" },
    ""shoulder_left"": { ""type"": ""number"" },
    ""shoulder_right"": { ""type"": ""number"" },
    ""shoulder_slope_percent"": { ""type"": ""number"" },
    ""ditch_width"": { ""type"": ""number"" },
    ""ditch_depth"": { ""type"": ""number"" },
    ""sidewalk_left"": { ""type"": ""number"" },
    ""sidewalk_right"": { ""type"": ""number"" },
    ""curb_height"": { ""type"": ""number"" },
    ""pavement_layers"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""thickness""],
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""thickness"": { ""type"": ""number"" },
          ""hatch_pattern"": { ""type"": ""string"" },
          ""hatch_scale"": { ""type"": ""number"" }
        },
        ""additionalProperties"": false
      }
    },
    ""kind"": { ""type"": ""string"", ""enum"": [""box_culvert"", ""pipe_culvert""] },
    ""inner_width"": { ""type"": ""number"" },
    ""inner_height"": { ""type"": ""number"" },
    ""wall_thickness"": { ""type"": ""number"" },
    ""subbase_thickness"": { ""type"": ""number"" },
    ""start_station"": { ""type"": ""number"" },
    ""end_station"": { ""type"": ""number"" },
    ""station_interval"": { ""type"": ""number"" },
    ""min_elev"": { ""type"": ""number"" },
    ""max_elev"": { ""type"": ""number"" },
    ""elev_interval"": { ""type"": ""number"" },
    ""vertical_exaggeration"": { ""type"": ""number"" },
    ""ground_points"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 2 } },
    ""grade_points"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 2 } },
    ""road_layer"": { ""type"": ""string"" },
    ""cl_layer"": { ""type"": ""string"" },
    ""pavement_layer"": { ""type"": ""string"" },
    ""struct_layer"": { ""type"": ""string"" },
    ""grid_layer"": { ""type"": ""string"" },
    ""ground_layer"": { ""type"": ""string"" },
    ""grade_layer"": { ""type"": ""string"" },
    ""dim_layer"": { ""type"": ""string"" },
    ""note_layer"": { ""type"": ""string"" },
    ""citations"": { ""type"": ""array"", ""items"": {} },
    ""criteria_ref"": { ""type"": ""object"" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_c3d_property_sets",
                RemoteCommand = "c3d_property_sets",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Read and write Civil 3D / AEC Property Sets (AecPropDataMgd): list_definitions, read (by handles or layer_filter), create_definition, attach, write (single or batch with auto_attach & type coercion), and detach. Write operations default to dry_run=true with confirmation_token, Transaction commit, and post-commit re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""list_definitions"", ""read"", ""create_definition"", ""attach"", ""write"", ""detach""], ""default"": ""list_definitions"" },
    ""property_set_name"": { ""type"": ""string"" },
    ""name_filter"": { ""type"": ""string"" },
    ""layer_filter"": { ""type"": ""string"" },
    ""description"": { ""type"": ""string"" },
    ""applies_to_all"": { ""type"": ""boolean"", ""default"": true },
    ""applies_to"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""properties"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""name""],
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""data_type"": { ""type"": ""string"", ""enum"": [""text"", ""integer"", ""real"", ""boolean""], ""default"": ""text"" },
          ""default_value"": {},
          ""description"": { ""type"": ""string"" }
        },
        ""additionalProperties"": false
      }
    },
    ""handles"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""values"": { ""type"": ""object"" },
    ""batch"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""handle"", ""values""],
        ""properties"": {
          ""handle"": { ""type"": ""string"" },
          ""property_set_name"": { ""type"": ""string"" },
          ""values"": { ""type"": ""object"" }
        },
        ""additionalProperties"": false
      }
    },
    ""auto_attach"": { ""type"": ""boolean"", ""default"": true },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 1000, ""default"": 200 },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_c3d_station_offset",
                RemoteCommand = "c3d_station_offset",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = true,
                Description = "Civil 3D Alignment station & offset calculator (progresiva y desfase): point_to_station (from coordinates or entity handles to station, PK format, signed offset, L/R/CL side, projected point, bearing), station_to_point (from numeric or PK stations + offset to Easting/Northing), and sample_stations.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": { ""type"": ""string"", ""enum"": [""point_to_station"", ""station_to_point"", ""sample_stations""], ""default"": ""point_to_station"" },
    ""alignment_name"": { ""type"": ""string"" },
    ""alignment_handle"": { ""type"": ""string"" },
    ""points"": {
      ""type"": ""array"",
      ""items"": {}
    },
    ""handles"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""stations"": {
      ""type"": ""array"",
      ""items"": {}
    },
    ""start_station"": {},
    ""end_station"": {},
    ""interval"": { ""type"": ""number"", ""minimum"": 0.1, ""maximum"": 10000, ""default"": 20 },
    ""offsets"": { ""type"": ""array"", ""items"": { ""type"": ""number"" } },
    ""station_precision"": { ""type"": ""integer"", ""minimum"": 0, ""maximum"": 6, ""default"": 3 },
    ""centerline_tolerance"": { ""type"": ""number"", ""minimum"": 0, ""default"": 0.005 },
    ""tolerance"": { ""type"": ""number"", ""minimum"": 0, ""default"": 0.001 },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 2000, ""default"": 500 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_organize_layers",
                RemoteCommand = "cad_organize_layers",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Destructive = true,
                Description = "Organize and standardize AutoCAD/Civil 3D elements into layers BOTH outside blocks (ModelSpace/PaperSpace) AND inside BlockTableRecord definitions: audit (read-only layer & block diagnostic), organize (wildcard layer_map, entity/text/block rules, block_inner_mode by_layer_0 or by_rules, ByLayer/ByBlock normalization, attribute sync, optional purge_empty_layers), and merge_layers. Mutations default to dry_run=true with confirmation_token and post-commit re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""audit"", ""organize"", ""merge_layers""], ""default"": ""audit"" },
    ""scope"": { ""type"": ""string"", ""enum"": [""all"", ""model"", ""paper"", ""blocks""], ""default"": ""all"" },
    ""block_inner_mode"": { ""type"": ""string"", ""enum"": [""by_layer_0"", ""by_rules"", ""keep""], ""default"": ""by_layer_0"" },
    ""block_inner_props"": { ""type"": ""string"", ""enum"": [""byblock"", ""bylayer"", ""keep""] },
    ""block_filter"": { ""type"": ""string"" },
    ""exclude_blocks"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""include_anonymous"": { ""type"": ""boolean"", ""default"": false },
    ""normalize_bylayer"": { ""type"": ""boolean"", ""default"": true },
    ""sync_attributes"": { ""type"": ""boolean"", ""default"": true },
    ""unlock_layers"": { ""type"": ""boolean"", ""default"": false },
    ""purge_empty_layers"": { ""type"": ""boolean"", ""default"": false },
    ""layer_definitions"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""name""],
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
          ""color"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
          ""linetype"": { ""type"": ""string"" },
          ""lt"": { ""type"": ""string"" },
          ""lineweight_mm"": { ""type"": ""number"" },
          ""lw"": { ""type"": ""number"" },
          ""description"": { ""type"": ""string"" },
          ""desc"": { ""type"": ""string"" },
          ""is_plottable"": { ""type"": ""boolean"" },
          ""plot"": { ""type"": ""boolean"" }
        },
        ""additionalProperties"": false
      }
    },
    ""layer_map"": { ""type"": ""object"", ""additionalProperties"": { ""type"": ""string"" } },
    ""rules"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""target_layer""],
        ""properties"": {
          ""entity_types"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
          ""source_layer_pattern"": { ""type"": ""string"" },
          ""block_name_pattern"": { ""type"": ""string"" },
          ""text_pattern"": { ""type"": ""string"" },
          ""target_layer"": { ""type"": ""string"" },
          ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
          ""linetype"": { ""type"": ""string"" },
          ""lineweight_mm"": { ""type"": ""number"" }
        },
        ""additionalProperties"": false
      }
    },
    ""source_layers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""target_layer"": { ""type"": ""string"" },
    ""target_layer_def"": {
      ""type"": ""object"",
      ""properties"": {
        ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
        ""linetype"": { ""type"": ""string"" },
        ""lineweight_mm"": { ""type"": ""number"" },
        ""description"": { ""type"": ""string"" },
        ""is_plottable"": { ""type"": ""boolean"" }
      },
      ""additionalProperties"": false
    },
    ""include_blocks"": { ""type"": ""boolean"", ""default"": true },
    ""delete_source_layers"": { ""type"": ""boolean"", ""default"": true },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""default"": 100 },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_blocks",
                RemoteCommand = "cad_blocks",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "AutoCAD/Civil 3D block library manager, procedural generator, DWG importer, and compact batch inserter: list_library (search active DWG + %USERPROFILE%\\.scio\\block_library\\ and extra library_paths for .dwg and .block.json recipes), define_block (create BlockTableRecord from compact primitives L/R/P/C/A/H/T + attributes and optionally save_to_library), import_from_dwg (single DWG or multi-block catalog via WblockCloneObjects), insert_batch (auto_import from library + compact placements), replace_block (swap block preserving attributes), and schedule (count + optional native Table). Mutations default to dry_run=true with confirmation_token and post-commit re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""list_library"", ""define_block"", ""import_from_dwg"", ""insert_batch"", ""replace_block"", ""schedule""], ""default"": ""list_library"" },
    ""source"": { ""type"": ""string"", ""enum"": [""all"", ""drawing"", ""library""], ""default"": ""all"" },
    ""query"": { ""type"": ""string"" },
    ""name_filter"": { ""type"": ""string"" },
    ""layer_filter"": { ""type"": ""string"" },
    ""category"": { ""type"": ""string"" },
    ""description"": { ""type"": ""string"" },
    ""tags"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""library_paths"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""block_name"": { ""type"": ""string"" },
    ""source_block_name"": { ""type"": ""string"" },
    ""dwg_path"": { ""type"": ""string"" },
    ""base_point"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""layer"": { ""type"": ""string"" },
    ""default_layer"": { ""type"": ""string"" },
    ""layer_def"": {
      ""type"": ""object"",
      ""properties"": {
        ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
        ""color"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
        ""linetype"": { ""type"": ""string"" },
        ""lt"": { ""type"": ""string"" },
        ""lineweight_mm"": { ""type"": ""number"" },
        ""lw"": { ""type"": ""number"" },
        ""description"": { ""type"": ""string"" },
        ""desc"": { ""type"": ""string"" },
        ""is_plottable"": { ""type"": ""boolean"" },
        ""plot"": { ""type"": ""boolean"" }
      },
      ""additionalProperties"": false
    },
    ""L"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 4, ""maxItems"": 4 } },
    ""R"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 4, ""maxItems"": 5 } },
    ""P"": { ""type"": ""array"", ""items"": {} },
    ""C"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 3, ""maxItems"": 3 } },
    ""A"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 5, ""maxItems"": 5 } },
    ""H"": { ""type"": ""array"", ""items"": {} },
    ""T"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""minItems"": 3 } },
    ""attributes"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""tag""],
        ""properties"": {
          ""tag"": { ""type"": ""string"" },
          ""prompt"": { ""type"": ""string"" },
          ""default"": { ""type"": ""string"" },
          ""pos"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""position"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""height"": { ""type"": ""number"" },
          ""rot_deg"": { ""type"": ""number"" },
          ""rotation_deg"": { ""type"": ""number"" },
          ""layer"": { ""type"": ""string"" }
        },
        ""additionalProperties"": false
      }
    },
    ""placements"": { ""type"": ""array"", ""items"": {} },
    ""source_block"": { ""type"": ""string"" },
    ""target_block"": { ""type"": ""string"" },
    ""handles"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""overwrite"": { ""type"": ""boolean"", ""default"": false },
    ""normalize_layer_0"": { ""type"": ""boolean"", ""default"": true },
    ""save_to_library"": { ""type"": ""boolean"", ""default"": false },
    ""auto_import"": { ""type"": ""boolean"", ""default"": true },
    ""preserve_attributes"": { ""type"": ""boolean"", ""default"": true },
    ""return_handles"": { ""type"": ""boolean"" },
    ""space"": { ""type"": ""string"", ""enum"": [""model"", ""paper"", ""all""], ""default"": ""model"" },
    ""attribute_tags"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""insert_table"": { ""type"": ""boolean"", ""default"": false },
    ""table_position"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""table_title"": { ""type"": ""string"" },
    ""table_layer"": { ""type"": ""string"" },
    ""text_height"": { ""type"": ""number"" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""default"": 100 },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_solid3d",
                RemoteCommand = "cad_solid3d",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Native AutoCAD / Civil 3D 3D solid modeling: inspect_solids (read-only volume, centroid, 3D bbox), create_primitives (batch box, cylinder, cone, sphere, wedge, torus, pyramid; note pyramid rotation_deg=0 aligns flat face normal to +X), extrude (existing closed curve handles or inline 2D polygon/polygons with height, base_z, taper_angle_deg), revolve (closed profile around 3D axis), boolean (single or batch booleans[] union/subtract/intersect with non-intersection guard), and section (native Solid3d.GetSection cutting plane with optional 2D projection to XY at target_origin). Mutations default to dry_run=true with confirmation_token and post-commit Handle re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""inspect_solids"", ""create_primitives"", ""extrude"", ""revolve"", ""boolean"", ""section""], ""default"": ""inspect_solids"" },
    ""layer"": { ""type"": ""string"" },
    ""default_layer"": { ""type"": ""string"" },
    ""output_layer"": { ""type"": ""string"" },
    ""layer_filter"": { ""type"": ""string"" },
    ""layer_def"": {
      ""type"": ""object"",
      ""properties"": {
        ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
        ""color"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 },
        ""linetype"": { ""type"": ""string"" },
        ""lt"": { ""type"": ""string"" },
        ""lineweight_mm"": { ""type"": ""number"" },
        ""lw"": { ""type"": ""number"" },
        ""description"": { ""type"": ""string"" },
        ""desc"": { ""type"": ""string"" },
        ""is_plottable"": { ""type"": ""boolean"" },
        ""plot"": { ""type"": ""boolean"" }
      },
      ""additionalProperties"": false
    },
    ""items"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""kind""],
        ""properties"": {
          ""kind"": { ""type"": ""string"", ""enum"": [""box"", ""cylinder"", ""cone"", ""sphere"", ""wedge"", ""torus"", ""pyramid""] },
          ""origin"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""center"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""base_center"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
          ""length_x"": { ""type"": ""number"" },
          ""dx"": { ""type"": ""number"" },
          ""width"": { ""type"": ""number"" },
          ""width_y"": { ""type"": ""number"" },
          ""dy"": { ""type"": ""number"" },
          ""depth"": { ""type"": ""number"" },
          ""height_z"": { ""type"": ""number"" },
          ""dz"": { ""type"": ""number"" },
          ""height"": { ""type"": ""number"" },
          ""radius"": { ""type"": ""number"" },
          ""base_radius"": { ""type"": ""number"" },
          ""top_radius"": { ""type"": ""number"" },
          ""major_radius"": { ""type"": ""number"" },
          ""tube_radius"": { ""type"": ""number"" },
          ""sides"": { ""type"": ""integer"", ""minimum"": 3, ""maximum"": 32 },
          ""rotation_deg"": { ""type"": ""number"", ""description"": ""Rotation around Z in degrees. For pyramid, 0 deg aligns flat face normal to +X."" },
          ""layer"": { ""type"": ""string"" },
          ""color_aci"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 255 }
        },
        ""additionalProperties"": false
      }
    },
    ""handles"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""handle"": { ""type"": ""string"" },
    ""polygons"": { ""type"": ""array"", ""items"": {} },
    ""polygon"": { ""type"": ""array"", ""items"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 } },
    ""height"": { ""type"": ""number"" },
    ""base_z"": { ""type"": ""number"" },
    ""taper_angle_deg"": { ""type"": ""number"" },
    ""delete_source"": { ""type"": ""boolean"", ""default"": false },
    ""axis_point"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""axis_dir"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""angle_deg"": { ""type"": ""number"", ""default"": 360 },
    ""boolean_op"": { ""type"": ""string"", ""enum"": [""union"", ""subtract"", ""intersect""] },
    ""target_handle"": { ""type"": ""string"" },
    ""tool_handles"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""booleans"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""boolean_op"", ""target_handle"", ""tool_handles""],
        ""properties"": {
          ""boolean_op"": { ""type"": ""string"", ""enum"": [""union"", ""subtract"", ""intersect""] },
          ""target_handle"": { ""type"": ""string"" },
          ""tool_handles"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } }
        },
        ""additionalProperties"": false
      }
    },
    ""keep_non_intersecting"": { ""type"": ""boolean"", ""default"": true },
    ""plane_point"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""plane_normal"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""axis"": { ""type"": ""string"", ""enum"": [""xy"", ""xz"", ""yz""] },
    ""offset"": { ""type"": ""number"" },
    ""project_to_2d"": { ""type"": ""boolean"" },
    ""center_at_target"": { ""type"": ""boolean"", ""default"": true },
    ""target_origin"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 2, ""maxItems"": 3 },
    ""explode_to_curves"": { ""type"": ""boolean"", ""default"": true },
    ""return_handles"": { ""type"": ""boolean"" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""default"": 100 },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_materials",
                RemoteCommand = "cad_materials",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Description = "Native AutoCAD / Civil 3D material library and assignment tool: list (read-only ACAD_MATERIAL catalog), create (create/update materials with diffuse_rgb, optional image texture_path, scale_u/scale_v, opacity, reflectivity, shininess), assign (assign material to entity handles and/or layers via LayerTableRecord.MaterialId, with optional inline material_def and reset_entities_to_bylayer), and remove (reset handles to ByLayer / layers to Global). Mutations default to dry_run=true with confirmation_token and post-commit re-read.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""target_document"": { ""type"": ""string"" },
    ""operation"": { ""type"": ""string"", ""enum"": [""list"", ""create"", ""assign"", ""remove""], ""default"": ""list"" },
    ""name_filter"": { ""type"": ""string"" },
    ""name"": { ""type"": ""string"" },
    ""material_name"": { ""type"": ""string"" },
    ""description"": { ""type"": ""string"" },
    ""diffuse_rgb"": { ""type"": ""array"", ""items"": { ""type"": ""integer"", ""minimum"": 0, ""maximum"": 255 }, ""minItems"": 3, ""maxItems"": 3 },
    ""texture_path"": { ""type"": ""string"" },
    ""texture_scale"": { ""type"": ""number"" },
    ""scale_u"": { ""type"": ""number"" },
    ""scale_v"": { ""type"": ""number"" },
    ""opacity"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1 },
    ""reflectivity"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1 },
    ""shininess"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1 },
    ""materials"": {
      ""type"": ""array"",
      ""items"": {
        ""type"": ""object"",
        ""required"": [""name""],
        ""properties"": {
          ""name"": { ""type"": ""string"" },
          ""description"": { ""type"": ""string"" },
          ""diffuse_rgb"": { ""type"": ""array"", ""items"": { ""type"": ""integer"", ""minimum"": 0, ""maximum"": 255 }, ""minItems"": 3, ""maxItems"": 3 },
          ""texture_path"": { ""type"": ""string"" },
          ""texture_scale"": { ""type"": ""number"" },
          ""scale_u"": { ""type"": ""number"" },
          ""scale_v"": { ""type"": ""number"" },
          ""opacity"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1 },
          ""reflectivity"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1 },
          ""shininess"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1 }
        },
        ""additionalProperties"": false
      }
    },
    ""material_def"": {
      ""type"": ""object"",
      ""properties"": {
        ""name"": { ""type"": ""string"" },
        ""description"": { ""type"": ""string"" },
        ""diffuse_rgb"": { ""type"": ""array"", ""items"": { ""type"": ""integer"", ""minimum"": 0, ""maximum"": 255 }, ""minItems"": 3, ""maxItems"": 3 },
        ""texture_path"": { ""type"": ""string"" },
        ""texture_scale"": { ""type"": ""number"" },
        ""scale_u"": { ""type"": ""number"" },
        ""scale_v"": { ""type"": ""number"" },
        ""opacity"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1 },
        ""reflectivity"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1 },
        ""shininess"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1 }
      },
      ""additionalProperties"": false
    },
    ""handles"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""layers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""reset_entities_to_bylayer"": { ""type"": ""boolean"", ""default"": false },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500, ""default"": 100 },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""confirmation_token"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_cad_run_lisp",
                RemoteCommand = "cad_run_lisp",
                TargetHost = "cad",
                Pack = "cad",
                ReadOnly = false,
                Destructive = true,
                OpenWorld = true,
                Description = "Synchronously invoke an authorized non-interactive AutoLISP function (registered via vl-acad-defun) inside the active AutoCAD / Civil 3D drawing using Application.Invoke(ResultBuffer) with DocumentLock. Requires lisp_authorized=true and lisp_path under allowed_lisp_roots in settings.json; optional allowed_lisp_functions whitelist. Rejects interactive c: commands, active AutoCAD commands (CMDACTIVE<>0), and free LISP expressions. Defaults to dry_run=true.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""lisp_path"", ""function""],
  ""properties"": {
    ""lisp_path"": { ""type"": ""string"", ""description"": ""Absolute path to a local .lsp, .fas, or .vlx file under allowed_lisp_roots."" },
    ""function"": { ""type"": ""string"", ""description"": ""Non-interactive AutoLISP function name registered with (vl-acad-defun). Interactive c: functions are rejected."" },
    ""args"": { ""type"": ""array"", ""description"": ""Typed arguments: finite numbers, strings (not starting with '('), or lists of finite numbers."", ""items"": {} },
    ""target_document"": { ""type"": ""string"", ""description"": ""Optional expected active DWG filename or full path; fails if active drawing does not match."" },
    ""timeout_s"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 300, ""default"": 60 },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true, ""description"": ""When true (default), validates path, function, args, and active document without loading or executing LISP."" }
  },
  ""additionalProperties"": false
}")
            });
        }
    }
}
