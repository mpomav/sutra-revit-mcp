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
      ""enum"": [""summary"", ""results"", ""groups"", ""group_by_rule"", ""edit_group"", ""ungroup"", ""update_results_batch"", ""export_csv"", ""capture_image"", ""create_test"", ""delete_test"", ""run_test"", ""clear_results"", ""update_result"", ""focus_result""],
      ""default"": ""summary""
    },
    ""test_name"": { ""type"": ""string"", ""description"": ""Clash test name (filter or target for create/delete/run/clear/update/focus)."" },
    ""clash_name"": { ""type"": ""string"", ""description"": ""Clash result DisplayName (filter or target for update_result, focus_result, capture_image)."" },
    ""status_filter"": { ""type"": ""string"", ""enum"": [""all"", ""new"", ""active"", ""reviewed"", ""approved"", ""resolved""], ""default"": ""all"" },
    ""test_type"": { ""type"": ""string"", ""enum"": [""Hard"", ""HardConservative"", ""Clearance"", ""Duplicate"", ""hard"", ""hardconservative"", ""clearance"", ""duplicate""], ""default"": ""Hard"", ""description"": ""Used by create_test (case-insensitive)."" },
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
    ""action"": { ""type"": ""string"", ""description"": ""Alias for operation (T94)."" },
    ""all_tests"": { ""type"": ""boolean"", ""default"": false, ""description"": ""groups: include all clash tests when true."" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true, ""description"": ""update_results_batch / group_by_rule / edit_group / ungroup: preview without mutating NWF (T97)."" },
    ""offset"": { ""type"": ""integer"", ""minimum"": 0, ""default"": 0, ""description"": ""results: pagination offset (use next_offset) (T95/T97)."" },
    ""group_name"": { ""type"": ""string"", ""description"": ""edit_group / ungroup: exact group name. Optional filter in results and update_results_batch (T95/T97)."" },
    ""rule"": { ""type"": ""string"", ""enum"": [""pair"", ""item1_type"", ""item2_type"", ""model_pair"", ""level""], ""default"": ""pair"", ""description"": ""group_by_rule: grouping criterion (T95/T97)."" },
    ""only_status"": { ""type"": ""string"", ""description"": ""group_by_rule: comma-separated statuses to group (e.g. 'new,reviewed') (T95/T97)."" },
    ""min_count"": { ""type"": ""integer"", ""minimum"": 1, ""default"": 5, ""description"": ""group_by_rule: minimum group size (T95/T97)."" },
    ""prefix"": { ""type"": ""string"", ""description"": ""group_by_rule: group name prefix (T95/T97)."" },
    ""apply_to_children"": { ""type"": ""boolean"", ""default"": true, ""description"": ""edit_group: apply status/assignee/description to child results in the group (T95/T97)."" },
    ""new_assignee"": { ""type"": ""string"", ""description"": ""update_results_batch / edit_group: new assignee name (T87/T97)."" },
    ""assignee_pattern"": { ""type"": ""string"", ""description"": ""update_results_batch: regex filter on current assignee (T87)."" },
    ""assignee_contains"": { ""type"": ""string"", ""description"": ""update_results_batch: substring filter on current assignee (T97)."" },
    ""pair_contains"": { ""type"": ""string"", ""description"": ""update_results_batch: substring filter on 'item1 x item2' (T97)."" },
    ""test_names"": { ""type"": ""array"", ""items"": { ""type"": ""string"" }, ""description"": ""update_results_batch / groups: multiple clash test names in one call (T97)."" },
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
                Description = "Manage Navisworks Selection Sets, Search Sets, and Folders: list, inspect, select (with optional add_to_selection), create_folder, create_from_tree (resolves tree_paths directly without full-federated search; prefers Search Set by default via set_type='search_set' or explicit 'selection_set'), create_from_selection, create_search_set, edit_conditions, merge (OR-combine search sets), rename (set or folder), and delete (set or empty folder). Always prefer Search Sets over explicit Selection Sets whenever dynamic model updates matter.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": {
      ""type"": ""string"",
      ""enum"": [""list"", ""inspect"", ""select"", ""create_folder"", ""create_from_tree"", ""create_from_selection"", ""create_search_set"", ""edit_conditions"", ""merge"", ""rename"", ""delete""],
      ""default"": ""list""
    },
    ""name"": { ""type"": ""string"", ""description"": ""Selection/Search Set or folder leaf name (or full path)."" },
    ""folder"": { ""type"": ""string"", ""description"": ""Slash-separated target folder path, e.g. '4D TAREAS/03.20 PAIS'. Creates missing parent folders automatically."" },
    ""folder_path"": { ""type"": ""string"", ""description"": ""Alias for 'folder'."" },
    ""new_name"": { ""type"": ""string"", ""description"": ""New DisplayName for operation='rename'."" },
    ""target_name"": { ""type"": ""string"", ""description"": ""Output Search Set name for operation='merge'."" },
    ""tree_paths"": {
      ""type"": ""array"",
      ""description"": ""For create_from_tree: list of node-name paths from model root, e.g. [['TOP-002','*','Vegetación']]. Node 0 matches model DisplayName/NWC filename; '*' matches all children at that level."",
      ""items"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } }
    },
    ""set_type"": { ""type"": ""string"", ""enum"": [""search_set"", ""selection_set""], ""default"": ""search_set"", ""description"": ""For create_from_tree: defaults to 'search_set' (dynamic model-scoped Search Set, preferred over static explicit sets); pass 'selection_set' for explicit Selection Set."" },
    ""on_exists"": { ""type"": ""string"", ""enum"": [""error"", ""replace"", ""append""], ""default"": ""error"", ""description"": ""Conflict behavior for create_from_tree and create_from_selection."" },
    ""include_hidden"": { ""type"": ""boolean"", ""default"": true, ""description"": ""Include hidden nodes when resolving create_from_tree or create_from_selection."" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": false, ""description"": ""Preview create_folder, create_from_tree, or create_from_selection without mutating the document."" },
    ""max_items"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 500000, ""default"": 50000, ""description"": ""Safety cap on resolved items (returns too_many_items if exceeded)."" },
    ""timeout_ms"": { ""type"": ""integer"", ""minimum"": 500, ""maximum"": 60000, ""default"": 20000, ""description"": ""Hard wall-clock budget in ms on the Navisworks host (default 20000 ms)."" },
    ""create_folders"": { ""type"": ""boolean"", ""default"": true, ""description"": ""Automatically create missing folders when creating or merging a Search Set."" },
    ""add_to_selection"": { ""type"": ""boolean"", ""default"": false, ""description"": ""When true on operation='select', appends the set items to the current selection instead of replacing it."" },
    ""edit_mode"": { ""type"": ""string"", ""enum"": [""replace"", ""append_or_group""], ""default"": ""replace"", ""description"": ""Used by edit_conditions."" },
    ""conditions"": {
      ""type"": ""array"",
      ""description"": ""List of search conditions [{category, property, comparison, value, ignore_case, negate, or_group}]."",
      ""items"": {
        ""type"": ""object"",
        ""properties"": {
          ""category"": { ""type"": ""string"" },
          ""property"": { ""type"": ""string"" },
          ""comparison"": { ""type"": ""string"", ""enum"": [""equals"", ""not_equals"", ""contains"", ""wildcard"", ""defined"", ""undefined""], ""default"": ""contains"" },
          ""value"": { ""type"": ""string"" },
          ""ignore_case"": { ""type"": ""boolean"", ""default"": true },
          ""negate"": { ""type"": ""boolean"", ""default"": false },
          ""or_group"": { ""type"": ""boolean"", ""default"": false }
        },
        ""required"": [""category""]
      }
    },
    ""condition_groups"": {
      ""type"": ""array"",
      ""description"": ""Explicit OR-of-AND groups of conditions: [[condA1, condA2], [condB1]]."",
      ""items"": { ""type"": ""array"", ""items"": { ""type"": ""object"" } }
    },
    ""source_sets"": {
      ""type"": ""array"",
      ""items"": { ""type"": ""string"" },
      ""description"": ""Array of Search Set names/paths to OR-merge for operation='merge'.""
    },
    ""delete_sources"": { ""type"": ""boolean"", ""default"": false, ""description"": ""When true on operation='merge', deletes the source sets after creating the merged set."" },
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
                Description = "Search Navisworks model items by display name, category/property value, and optional model_filter (scoped to specific appended NWCs/models), with hard timeout_ms and max_scanned guards so large federated models never hang the bridge. Pass cancel=true to abort an active search immediately out-of-band. Read-only when select_matches is false (default).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""name_contains"": { ""type"": ""string"" },
    ""category"": { ""type"": ""string"" },
    ""property"": { ""type"": ""string"" },
    ""value_contains"": { ""type"": ""string"" },
    ""model_filter"": { ""type"": ""string"", ""description"": ""Optional appended model name/file substring (e.g. 'ADM', 'IISS.nwc') to restrict search scope instead of scanning the entire federated model."" },
    ""timeout_ms"": { ""type"": ""integer"", ""minimum"": 500, ""maximum"": 60000, ""default"": 10000, ""description"": ""Hard wall-clock search budget in milliseconds on the Navisworks side (default 10000 ms)."" },
    ""max_scanned"": { ""type"": ""integer"", ""minimum"": 100, ""maximum"": 500000, ""default"": 50000, ""description"": ""Maximum model items inspected before returning partial results."" },
    ""cancel"": { ""type"": ""boolean"", ""default"": false, ""description"": ""When true, immediately signals any running Navisworks search to cancel out-of-band without waiting on the UI thread."" },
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
                Description = "Manage Autodesk Navisworks TimeLiner (4D) schedule: summary, list tasks, export_csv to %USERPROFILE%\\.scio\\salidas\\, create/update/delete tasks, attach one or multiple Selection/Search Sets (with append mode) or current selection, select task items in viewport, recalculate summary rollups/sort, create/update task types (including Simulation Start Appearance, Early, Late), and auto_map tasks to sets with dry_run.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": {
      ""type"": ""string"",
      ""enum"": [""summary"", ""list"", ""export_csv"", ""create_task"", ""update_task"", ""delete_task"", ""attach_selection"", ""select_task_items"", ""recalculate"", ""create_task_type"", ""update_task_type"", ""auto_map""],
      ""default"": ""summary""
    },
    ""task_path"": { ""type"": ""string"", ""description"": ""Task index path (e.g. '0.2.1') or exact DisplayName to target for update/delete/attach/select."" },
    ""task_name"": { ""type"": ""string"", ""description"": ""Task DisplayName filter or target."" },
    ""sync_id"": { ""type"": ""string"", ""description"": ""Task SynchronizationId (external schedule ID) for matching or setting."" },
    ""parent_path"": { ""type"": ""string"", ""description"": ""Parent task index path or name (for list/auto_map subtree or create_task under a summary task)."" },
    ""name_filter"": { ""type"": ""string"", ""description"": ""Substring filter for list/export_csv."" },
    ""display_name"": { ""type"": ""string"", ""description"": ""Task name for create_task/update_task or task type name for create_task_type/update_task_type."" },
    ""display_id"": { ""type"": ""string"", ""description"": ""Task DisplayId / WBS code."" },
    ""task_type"": { ""type"": ""string"", ""description"": ""SimulationTaskType name (e.g. 'Construct', 'Construcción', 'Demolish', 'Temporary') for filter, assignment, or update_task_type."" },
    ""planned_start"": { ""type"": ""string"", ""description"": ""Planned start date (ISO YYYY-MM-DD or YYYY-MM-DDTHH:MM:SS, wall-clock time without timezone shift)."" },
    ""planned_end"": { ""type"": ""string"", ""description"": ""Planned end date (ISO YYYY-MM-DD or YYYY-MM-DDTHH:MM:SS, wall-clock time without timezone shift)."" },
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
    ""selection_sets"": { ""type"": ""array"", ""items"": { ""type"": ""string"" }, ""description"": ""Multiple Selection/Search Set names or paths to attach to the same task."" },
    ""append"": { ""type"": ""boolean"", ""default"": false, ""description"": ""When true on attach_selection, preserves existing attached sets/items and appends the new ones."" },
    ""use_current_selection"": { ""type"": ""boolean"", ""default"": false, ""description"": ""When true on create_task, attaches the current Navisworks viewport selection."" },
    ""search_name_contains"": { ""type"": ""string"" },
    ""search_category"": { ""type"": ""string"" },
    ""search_property"": { ""type"": ""string"" },
    ""search_value"": { ""type"": ""string"" },
    ""sort_by"": { ""type"": ""string"", ""description"": ""Optional TaskField name for recalculate (e.g. PlannedStartDate, DisplayName, DisplayId)."" },
    ""ascending"": { ""type"": ""boolean"", ""default"": true },
    ""start_appearance"": { ""type"": ""string"", ""description"": ""Appearance name or 'none'/'hidden'/'default' for StartStatus."" },
    ""end_appearance"": { ""type"": ""string"", ""description"": ""Appearance name or 'none'/'hidden'/'default' for EndStatus."" },
    ""early_appearance"": { ""type"": ""string"", ""description"": ""Appearance name or 'none'/'hidden'/'default' for Early (Underrun) status."" },
    ""late_appearance"": { ""type"": ""string"", ""description"": ""Appearance name or 'none'/'hidden'/'default' for Late (Overrun) status."" },
    ""simulation_start_appearance"": { ""type"": ""string"", ""description"": ""Appearance name or 'none'/'hidden'/'default' for Simulation Start Appearance (e.g. 'hidden' to hide elements before their task starts)."" },
    ""start_color_rgb"": { ""type"": ""array"", ""items"": { ""type"": ""number"" }, ""minItems"": 3, ""maxItems"": 3, ""description"": ""Optional [r,g,b] in 0..1 to create/update a SimulationAppearance."" },
    ""start_transparency"": { ""type"": ""number"", ""minimum"": 0, ""maximum"": 1, ""default"": 0.5 },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true, ""description"": ""Preview auto_map matches without mutating tasks when true."" },
    ""set_folder"": { ""type"": ""string"", ""description"": ""Optional Selection Set folder filter for auto_map (e.g. '4D TAREAS')."" },
    ""match_mode"": { ""type"": ""string"", ""enum"": [""user_field"", ""name"", ""rules""], ""default"": ""user_field"", ""description"": ""Matching strategy for auto_map."" },
    ""user_field_index"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 10, ""default"": 1, ""description"": ""User field index (1..10) used when match_mode='user_field'."" },
    ""include_variants"": { ""type"": ""boolean"", ""default"": true, ""description"": ""Also attach bracketed suffix variants like '[2]', '[3]' in auto_map."" },
    ""overwrite_existing"": { ""type"": ""boolean"", ""default"": false, ""description"": ""Overwrite tasks that already have an attached selection in auto_map."" },
    ""assign_task_type"": { ""type"": ""string"", ""description"": ""Optional SimulationTaskType to assign to matched tasks in auto_map."" },
    ""overwrite_task_type"": { ""type"": ""boolean"", ""default"": false },
    ""mapping_rules"": { ""type"": ""array"", ""items"": { ""type"": ""object"" }, ""description"": ""Explicit rules [{parent_contains, task_contains, set_folder_contains, set_contains, task_type}] for match_mode='rules'."" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 5000, ""default"": 200 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_timeliner_datasource",
                RemoteCommand = "navis_timeliner_datasource",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Inspect and configure Navisworks TimeLiner Data Sources (e.g. MS Project .mpp / CSV): list data sources and Field Selector mappings, edit_path (fix broken .mpp paths), field_map (assign User 1..10, Task Type, Sync ID, dates, costs), synchronize, and rebuild (with dry_run).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": {
      ""type"": ""string"",
      ""enum"": [""list"", ""edit_path"", ""field_map"", ""synchronize"", ""rebuild""],
      ""default"": ""list""
    },
    ""name"": { ""type"": ""string"", ""description"": ""Data source DisplayName (optional if only one data source exists)."" },
    ""index"": { ""type"": ""integer"", ""minimum"": 0, ""description"": ""Zero-based data source index."" },
    ""include_available_fields"": { ""type"": ""boolean"", ""default"": true, ""description"": ""Include available provider fields in list output."" },
    ""project_path"": { ""type"": ""string"", ""description"": ""New file path/ProjectIdentifier for operation='edit_path'."" },
    ""validate_exists"": { ""type"": ""boolean"", ""default"": false, ""description"": ""Fail edit_path if project_path does not exist on disk."" },
    ""fields"": { ""type"": ""object"", ""description"": ""Field Selector map for operation='field_map', e.g. {'user1':'Text1','task_type':'Text2','sync_id':'Unique ID'}."" },
    ""dry_run"": { ""type"": ""boolean"", ""description"": ""When true on synchronize/rebuild, imports and validates tasks without modifying TimeLiner (defaults true on rebuild, false on synchronize)."" },
    ""import_task_type"": { ""type"": ""boolean"", ""default"": true, ""description"": ""Import Task Type field during synchronize/rebuild."" }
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

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_synchro_export",
                RemoteCommand = "navis_synchro_export",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Orchestrate Navisworks Manage -> SYNCHRO 4D Pro (.spx) export without hanging the machine: inspect_plugin (check installed syn_plugin records), plan_chunks (split by appended models or Selection/Search Sets), isolate_chunk (hide everything except one chunk so SYNCHRO exports only visible items), reset_visibility, and trigger_export (asynchronously invoke SYNCHRO Export AddInPlugin via Navisworks API).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": {
      ""type"": ""string"",
      ""enum"": [""inspect_plugin"", ""plan_chunks"", ""isolate_chunk"", ""reset_visibility"", ""trigger_export""],
      ""default"": ""inspect_plugin""
    },
    ""chunk_by"": { ""type"": ""string"", ""enum"": [""models"", ""selection_sets""], ""default"": ""models"", ""description"": ""Chunking strategy for plan_chunks and isolate_chunk."" },
    ""target_name"": { ""type"": ""string"", ""description"": ""Appended model name or Selection/Search Set name/path to isolate for isolate_chunk."" },
    ""set_folder"": { ""type"": ""string"", ""description"": ""Optional Selection/Search Set folder filter."" },
    ""output_dir"": { ""type"": ""string"", ""description"": ""Optional output directory used by plan_chunks to compute suggested .spx paths."" },
    ""plugin_id"": { ""type"": ""string"", ""description"": ""Optional explicit Navisworks PluginRecord Id for trigger_export (auto-detects syn_plugin.CSynchroPlugin.SYN4 by default)."" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": false, ""description"": ""Preview isolate_chunk or trigger_export without mutating visibility or launching SYNCHRO."" },
    ""limit"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 1000, ""default"": 200 }
  },
  ""additionalProperties"": false
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_federate",
                RemoteCommand = "navis_federate",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Append/merge models, refresh linked NWCs, save NWF, and publish NWD (with optional password, expiry_days, embed_textures) in a live Navisworks Manage session (T69).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": { ""type"": ""string"", ""enum"": [""append"", ""merge"", ""refresh"", ""save_nwf"", ""publish_nwd"", ""all""], ""default"": ""all"" },
    ""append_files"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""merge_files"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""nwf_path"": { ""type"": ""string"" },
    ""nwd_path"": { ""type"": ""string"" },
    ""title"": { ""type"": ""string"" },
    ""author"": { ""type"": ""string"" },
    ""password"": { ""type"": ""string"" },
    ""expiry_days"": { ""type"": ""integer"" },
    ""embed_textures"": { ""type"": ""boolean"", ""default"": true },
    ""allow_resave"": { ""type"": ""boolean"", ""default"": true }
  },
  ""additionalProperties"": true
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_model_audit",
                RemoteCommand = "navis_model_audit",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = true,
                Description = "Audit all appended Navisworks models: source path, file existence, source date vs NWC cache freshness, bounding boxes, and optional duplicate-filename scan across search_root (T70).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""search_root"": { ""type"": ""string"", ""description"": ""Optional delivery root folder to scan for duplicate model filenames across subfolders."" },
    ""source_roots"": { ""type"": ""array"", ""items"": { ""type"": ""string"" }, ""description"": ""Optional delivery folders to match .rvt source files by stem when source_file_name points to another PC (T80)."" }
  },
  ""additionalProperties"": true
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_sets",
                RemoteCommand = "navis_sets",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Idempotently create/update Navisworks Search Sets from JSON rules (by model, property category/name/value, specialty, WBS) (T71).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""by_model"": { ""type"": ""boolean"", ""default"": false },
    ""rules"": { ""type"": ""array"", ""items"": { ""type"": ""object"" } }
  },
  ""additionalProperties"": true
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_appearance",
                RemoteCommand = "navis_appearance",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Apply permanent color and transparency overrides by set, model, or property rule (e.g. highlight 'COTA PROVISIONAL' in #FF0000), or reset all overrides (T72).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""reset"": { ""type"": ""boolean"", ""default"": false },
    ""rules"": { ""type"": ""array"", ""items"": { ""type"": ""object"" } }
  },
  ""additionalProperties"": true
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_qa",
                RemoteCommand = "navis_qa",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = true,
                Description = "Federated model QA: detects empty models, out-of-bounds items, missing required properties, and cross-model geometric duplicates (T73).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""project_bbox_m"": { ""type"": ""array"", ""items"": { ""type"": ""number"" } },
    ""required_properties"": { ""type"": ""array"", ""items"": { ""type"": ""object"" } },
    ""duplicate_tol_m"": { ""type"": ""number"", ""default"": 0.01 },
    ""max_items"": { ""type"": ""integer"", ""default"": 20000 }
  },
  ""additionalProperties"": true
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_viewpoints_batch",
                RemoteCommand = "navis_viewpoints_batch",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Batch-create Saved Viewpoints by model or custom bounding boxes and optionally export PNG images to ~/.scio/salidas/navis_views/ (T74).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""by_model"": { ""type"": ""boolean"", ""default"": true },
    ""boxes"": { ""type"": ""array"", ""items"": { ""type"": ""object"" } },
    ""export_png"": { ""type"": ""boolean"", ""default"": true },
    ""output_dir"": { ""type"": ""string"" },
    ""width"": { ""type"": ""integer"", ""default"": 1280 },
    ""height"": { ""type"": ""integer"", ""default"": 720 }
  },
  ""additionalProperties"": true
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_clash_matrix",
                RemoteCommand = "navis_clash_matrix",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Batch-create and run Navisworks Clash Detective tests from a discipline x discipline matrix with tolerance_mm and clash_type (T75).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""matrix"": { ""type"": ""array"", ""items"": { ""type"": ""object"" } },
    ""run"": { ""type"": ""boolean"", ""default"": true }
  },
  ""additionalProperties"": true
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_clash_triage",
                RemoteCommand = "navis_clash_triage",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = true,
                Description = "Triage Clash Detective results: filter false positives (same-model), assign owners by discipline, summarize new/active/resolved, and export CSV (T76).",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""test_name"": { ""type"": ""string"" },
    ""ignore_same_model"": { ""type"": ""boolean"", ""default"": true },
    ""assignees_by_discipline"": { ""type"": ""object"" }
  },
  ""additionalProperties"": true
}")
            });

            registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_navis_optimize",
                RemoteCommand = "navis_optimize",
                TargetHost = "navisworks",
                Pack = "navisworks",
                ReadOnly = false,
                Description = "Diagnose and optimize Navisworks session fluency. operation='audit' (read-only) scores 0-100 across RAM, native/CAD models, duplicates, heavy detail density, clash bloat, and sets; operation='optimize' (dry_run=true default) compacts clashes, hides CAD/heavy detail nodes, clears selection, and optionally resets overrides; operation='restore' unhides all.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""operation"": { ""type"": ""string"", ""enum"": [""audit"", ""optimize"", ""restore""], ""default"": ""audit"" },
    ""dry_run"": { ""type"": ""boolean"", ""default"": true },
    ""compact_clashes"": { ""type"": ""boolean"", ""default"": true },
    ""hide_cad"": { ""type"": ""boolean"", ""default"": true },
    ""hide_heavy_details"": { ""type"": ""boolean"", ""default"": false },
    ""hide_patterns"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""clear_selection"": { ""type"": ""boolean"", ""default"": true },
    ""reset_overrides"": { ""type"": ""boolean"", ""default"": false },
    ""max_scan_items"": { ""type"": ""integer"", ""default"": 50000 }
  },
  ""additionalProperties"": true
}")
            });
        }
    }
}
