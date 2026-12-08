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
                Description = "Inspect live Autodesk Navisworks Manage session context: active NWD/NWF file, units, appended models, saved viewpoints count, selection sets count, current selection, Clash Detective test summary, and TimeLiner task/data-source counts.",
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
                ReadOnly = false,
                Description = "Inspect and manage Navisworks Clash Detective: summary, results, export_csv, capture_image (PNG to %USERPROFILE%\\.scio\\salidas\\), create_test (including 4D TimeLiner clash tests), delete_test, run_test, clear_results, update_result (status/assignee/approval/priority/description/comments), and focus_result (camera + select clashing items).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": {
      ""type"": ""string"",
      ""enum"": [""summary"", ""results"", ""export_csv"", ""capture_image"", ""create_test"", ""delete_test"", ""run_test"", ""clear_results"", ""update_result"", ""focus_result""],
      ""default"": ""summary""
    },
    ""test_name"": { ""type"": ""string"", ""description"": ""Clash test name (filter or target for create/delete/run/clear/update/focus)."" },
    ""clash_name"": { ""type"": ""string"", ""description"": ""Clash result DisplayName (filter or target for update_result, focus_result, capture_image)."" },
    ""status_filter"": { ""type"": ""string"", ""enum"": [""all"", ""new"", ""active"", ""reviewed"", ""approved"", ""resolved""], ""default"": ""all"" },
    ""test_type"": { ""type"": ""string"", ""enum"": [""Hard"", ""HardConservative"", ""Clearance"", ""Duplicate""], ""default"": ""Hard"", ""description"": ""Used by create_test."" },
    ""tolerance"": { ""type"": ""number"", ""minimum"": 0, ""default"": 0.001, ""description"": ""Clash tolerance in document units for create_test."" },
    ""selection_a"": { ""type"": ""string"", ""description"": ""Selection/Search Set name, appended model name, 'current_selection', or 'all' for Selection A."" },
    ""selection_b"": { ""type"": ""string"", ""description"": ""Selection/Search Set name, appended model name, 'current_selection', or 'all' for Selection B."" },
    ""self_intersect_a"": { ""type"": ""boolean"", ""default"": false },
    ""self_intersect_b"": { ""type"": ""boolean"", ""default"": false },
    ""merge_composites"": { ""type"": ""boolean"", ""default"": true },
    ""simulation_type"": { ""type"": ""string"", ""enum"": [""none"", ""timeliner"", ""animator""], ""default"": ""none"", ""description"": ""Link clash test to 4D TimeLiner or Animator simulation."" },
    ""simulation_step"": { ""type"": ""number"", ""minimum"": 1, ""default"": 86400, ""description"": ""Time step in seconds for 4D TimeLiner clash tests (default 86400 = 1 day)."" },
    ""run_immediately"": { ""type"": ""boolean"", ""default"": false, ""description"": ""When true on create_test, runs the clash test right after creation."" },
    ""run_all"": { ""type"": ""boolean"", ""default"": false, ""description"": ""When true on run_test (or when test_name is omitted), runs all clash tests."" },
    ""compact"": { ""type"": ""boolean"", ""default"": false, ""description"": ""When true on clear_results, compacts resolved clashes instead of clearing all results."" },
    ""new_status"": { ""type"": ""string"", ""enum"": [""new"", ""active"", ""reviewed"", ""approved"", ""resolved""], ""description"": ""New status for update_result."" },
    ""assigned_to"": { ""type"": ""string"", ""description"": ""Assignee name for update_result or default assignee for create_test."" },
    ""approved_by"": { ""type"": ""string"", ""description"": ""Approver name for update_result."" },
    ""description"": { ""type"": ""string"", ""description"": ""Description text for update_result."" },
    ""priority"": { ""type"": ""integer"", ""description"": ""Numeric priority for update_result or create_test."" },
    ""comment"": { ""type"": ""string"", ""description"": ""Comment text to append on update_result."" },
    ""author"": { ""type"": ""string"", ""description"": ""Optional author name for status transitions and comments."" },
    ""select_items"": { ""type"": ""boolean"", ""default"": true, ""description"": ""When true on focus_result, also selects the two clashing items in the viewport."" },
    ""image_width"": { ""type"": ""integer"", ""minimum"": 160, ""maximum"": 3840, ""default"": 800 },
    ""image_height"": { ""type"": ""integer"", ""minimum"": 120, ""maximum"": 2160, ""default"": 600 },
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

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_timeliner",
                RemoteCommand = "navis_timeliner",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Manage Autodesk Navisworks TimeLiner (4D) schedule: summary, list tasks, export_csv to %USERPROFILE%\\.scio\\salidas\\, create/update/delete tasks, attach Selection/Search Sets or current selection to tasks, select task items in viewport, recalculate summary rollups/sort, and create custom task types/appearances.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": {
      ""type"": ""string"",
      ""enum"": [""summary"", ""list"", ""export_csv"", ""create_task"", ""update_task"", ""delete_task"", ""attach_selection"", ""select_task_items"", ""recalculate"", ""create_task_type""],
      ""default"": ""summary""
    },
    ""task_path"": { ""type"": ""string"", ""description"": ""Task index path (e.g. '0.2.1') or exact DisplayName to target for update/delete/attach/select."" },
    ""task_name"": { ""type"": ""string"", ""description"": ""Task DisplayName filter or target."" },
    ""sync_id"": { ""type"": ""string"", ""description"": ""Task SynchronizationId (external schedule ID) for matching or setting."" },
    ""parent_path"": { ""type"": ""string"", ""description"": ""Parent task index path or name (for list subtree or create_task under a summary task)."" },
    ""name_filter"": { ""type"": ""string"", ""description"": ""Substring filter for list/export_csv."" },
    ""display_name"": { ""type"": ""string"", ""description"": ""Task name for create_task/update_task or task type name for create_task_type."" },
    ""display_id"": { ""type"": ""string"", ""description"": ""Task DisplayId / WBS code."" },
    ""task_type"": { ""type"": ""string"", ""description"": ""SimulationTaskType name (e.g. 'Construct', 'Demolish', 'Temporary') for filter or assignment."" },
    ""planned_start"": { ""type"": ""string"", ""description"": ""Planned start date (ISO YYYY-MM-DD or YYYY-MM-DDTHH:MM:SS)."" },
    ""planned_end"": { ""type"": ""string"", ""description"": ""Planned end date (ISO YYYY-MM-DD or YYYY-MM-DDTHH:MM:SS)."" },
    ""actual_start"": { ""type"": ""string"", ""description"": ""Actual start date (ISO YYYY-MM-DD or YYYY-MM-DDTHH:MM:SS)."" },
    ""actual_end"": { ""type"": ""string"", ""description"": ""Actual end date (ISO YYYY-MM-DD or YYYY-MM-DDTHH:MM:SS)."" },
    ""progress_percent"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 100 },
    ""is_enabled"": { ""type"": ""boolean"" },
    ""material_cost"": { ""type"": ""number"" },
    ""labor_cost"": { ""type"": ""number"" },
    ""equipment_cost"": { ""type"": ""number"" },
    ""subcontractor_cost"": { ""type"": ""number"" },
    ""user_fields"": { ""type"": ""object"", ""description"": ""Optional map of user1..user10 string values."" },
    ""attach_mode"": { ""type"": ""string"", ""enum"": [""selection_set"", ""current_selection"", ""search"", ""clear""], ""default"": ""selection_set"" },
    ""selection_set"": { ""type"": ""string"", ""description"": ""Selection Set or Search Set name/path to attach to the task."" },
    ""use_current_selection"": { ""type"": ""boolean"", ""default"": false, ""description"": ""When true on create_task, attaches the current Navisworks viewport selection."" },
    ""search_name_contains"": { ""type"": ""string"" },
    ""search_category"": { ""type"": ""string"" },
    ""search_property"": { ""type"": ""string"" },
    ""search_value"": { ""type"": ""string"" },
    ""sort_by"": { ""type"": ""string"", ""description"": ""Optional TaskField name for recalculate (e.g. PlannedStartDate, DisplayName, DisplayId)."" },
    ""ascending"": { ""type"": ""boolean"", ""default"": true },
    ""start_appearance"": { ""type"": ""string"", ""description"": ""Appearance name for create_task_type StartStatus."" },
    ""end_appearance"": { ""type"": ""string"", ""description"": ""Appearance name or 'default'/'hidden' for create_task_type EndStatus."" },
    ""start_color_rgb"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 3, ""maxItems"": 3, ""description"": ""Optional [r,g,b] in 0..1 to create a new SimulationAppearance for create_task_type."" },
    ""start_transparency"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1, ""default"": 0.5 },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 5000, ""default"": 200 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_timeliner_simulate",
                RemoteCommand = "navis_timeliner_simulate",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Use Navisworks TimeLiner for 4D date evaluation and viewport simulation: inspect_date (read-only status/variance/cost at a date), apply_date (hide not-started items and highlight in-progress items in the viewport), select_by_date, and reset_view.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": {
      ""type"": ""string"",
      ""enum"": [""inspect_date"", ""apply_date"", ""reset_view"", ""select_by_date""],
      ""default"": ""inspect_date""
    },
    ""date"": { ""type"": ""string"", ""description"": ""Target simulation date (ISO YYYY-MM-DD or YYYY-MM-DDTHH:MM:SS). Required for inspect_date, apply_date, select_by_date."" },
    ""date_mode"": { ""type"": ""string"", ""enum"": [""planned"", ""actual"", ""planned_vs_actual""], ""default"": ""planned"" },
    ""state_filter"": { ""type"": ""string"", ""enum"": [""in_progress"", ""completed"", ""not_started"", ""all""], ""default"": ""in_progress"", ""description"": ""Used by select_by_date."" },
    ""reset_first"": { ""type"": ""boolean"", ""default"": true, ""description"": ""When true on apply_date, resets previous hidden/temporary material overrides first."" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 2000, ""default"": 200 }
  },
  ""additionalProperties"": false
}")
            });
        }
    }
}
