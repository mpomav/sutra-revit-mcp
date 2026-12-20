using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Scio.Abstractions
{
    /// <summary>
    /// Resolves active tool packs, their transitive dependencies, and argument-aware read-only eligibility.
    /// </summary>
    public static class ToolPackResolver
    {
        private static readonly Dictionary<string, HashSet<string>> MixedToolReadOnlyActions =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["scio_manage_links"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list", "status", "inspect" },
                ["scio_manage_images"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list", "inspect" },
                ["scio_purge_unused"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list", "inspect" },
                ["scio_document_session"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list", "status" },
                ["scio_manage_tags"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "audit", "list" },
                ["scio_manage_scope_boxes"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_revision_clouds"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_view_crop"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "read", "get", "inspect" },
                ["scio_toposolid_ops"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inspect" },
                ["scio_family_apply"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inspect", "list" },
                ["scio_manage_curtain"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inspect" },
                ["scio_slab_shape"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inspect" },
                ["scio_manage_assemblies_parts"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_manage_groups"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_manage_worksets"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_manage_phases"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_manage_revisions"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_manage_materials"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list", "inspect" },
                ["scio_manage_styles"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_manage_units"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inspect", "list" },
                ["scio_manage_system_types"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list", "inspect" },
                ["scio_rebar_cover"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_cad_point_cloud"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inspect" },
                ["scio_cad_draft"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list_blocks" },
                ["scio_cad_organize_layers"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "audit" },
                ["scio_cad_blocks"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list_library" },
                ["scio_cad_solid3d"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inspect_solids" },
                ["scio_cad_materials"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_cad_criteria"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list_packs", "query", "get_assembly", "validate_values", "get_export_prompt" },
                ["scio_selection_exchange"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "read", "get" },
                ["scio_navis_clashes"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "summary", "results", "groups", "export_csv", "capture_image" },
                ["scio_navis_viewpoints"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_navis_selection_sets"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list", "inspect" },
                ["scio_navis_timeliner"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "summary", "list", "export_csv" },
                ["scio_navis_timeliner_simulate"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inspect_date" },
                ["scio_navis_timeliner_datasource"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" },
                ["scio_navis_optimize"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "audit", "inspect", "diagnose" },
                ["scio_file_ops"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list", "hash" }
            };

        /// <summary>
        /// Mixed read/write tools whose default action/operation when omitted is strictly read-only.
        /// </summary>
        private static readonly HashSet<string> DefaultReadOnlyActionTools =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "scio_document_session",
                "scio_cad_organize_layers",
                "scio_cad_blocks",
                "scio_cad_solid3d",
                "scio_cad_materials",
                "scio_navis_clashes",
                "scio_navis_viewpoints",
                "scio_navis_selection_sets",
                "scio_navis_timeliner",
                "scio_navis_timeliner_simulate",
                "scio_navis_timeliner_datasource",
                "scio_navis_optimize",
                "scio_file_ops"
            };

        /// <summary>
        /// Returns true when a call to a mixed read/write tool is strictly read-only based on its arguments.
        /// </summary>
        public static bool IsReadOnlyActionCall(string? toolName, JObject? callArgs)
        {
            if (string.IsNullOrWhiteSpace(toolName))
                return false;

            if (string.Equals(toolName, "scio_navis_search", StringComparison.OrdinalIgnoreCase))
            {
                // scio_navis_search only mutates the viewport selection when select_matches is explicitly true.
                return callArgs?.Value<bool?>("select_matches") != true;
            }

            // Explicit dry_run=true calls on tools with guaranteed side-effect-free previews are read-only.
            bool? dryRunArg = callArgs?.Value<bool?>("dry_run");
            string actionRaw = (callArgs?.Value<string>("action") ?? callArgs?.Value<string>("operation") ?? string.Empty).Trim().ToLowerInvariant();
            if (string.Equals(toolName, "scio_navis_selection_sets", StringComparison.OrdinalIgnoreCase) &&
                dryRunArg == true &&
                (actionRaw == "create_folder" || actionRaw == "create_from_tree" || actionRaw == "create_from_selection"))
            {
                return true;
            }
            if (string.Equals(toolName, "scio_navis_timeliner", StringComparison.OrdinalIgnoreCase) &&
                actionRaw == "auto_map" &&
                dryRunArg != false)
            {
                return true;
            }
            if (string.Equals(toolName, "scio_navis_timeliner_datasource", StringComparison.OrdinalIgnoreCase) &&
                ((actionRaw == "rebuild" && dryRunArg != false) || (actionRaw == "synchronize" && dryRunArg == true)))
            {
                return true;
            }
            if (string.Equals(toolName, "scio_cad_blocks", StringComparison.OrdinalIgnoreCase) &&
                actionRaw == "schedule" &&
                callArgs?.Value<bool?>("insert_table") != true)
            {
                return true;
            }
            if ((string.Equals(toolName, "scio_msp_write_fields", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(toolName, "scio_msp_add_tasks", StringComparison.OrdinalIgnoreCase)) &&
                dryRunArg != false)
            {
                return true;
            }
            if (string.Equals(toolName, "scio_file_ops", StringComparison.OrdinalIgnoreCase) &&
                actionRaw == "copy" &&
                dryRunArg == true)
            {
                return true;
            }

            if (!MixedToolReadOnlyActions.TryGetValue(toolName!, out var allowed))
                return false;

            string action = (callArgs?.Value<string>("action") ?? callArgs?.Value<string>("operation") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(action))
                return DefaultReadOnlyActionTools.Contains(toolName!);

            return allowed.Contains(action);
        }

        public static bool IsCallPermitted(ToolDescriptor tool, JObject? callArgs, HashSet<string> activePacks, PermissionProfile profile)
        {
            if (tool == null) return false;
            if (!activePacks.Contains(tool.Pack)) return false;

            if (profile == PermissionProfile.ReadOnly && !tool.ReadOnly && !IsReadOnlyActionCall(tool.Name, callArgs))
                return false;

            if (profile != PermissionProfile.UnsafeCode &&
                string.Equals(tool.Pack, "unsafe_code", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        public static readonly IReadOnlyDictionary<string, string[]> Dependencies =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["core"] = Array.Empty<string>(),
                ["read"] = Array.Empty<string>(),
                ["local"] = Array.Empty<string>(),
                ["administration"] = Array.Empty<string>(),
                ["unsafe_code"] = Array.Empty<string>(),
                ["model"] = new[] { "read" },
                ["modeling"] = new[] { "read" },
                ["architecture"] = new[] { "model" },
                ["structure"] = new[] { "model" },
                ["mep"] = new[] { "model" },
                ["documentation"] = new[] { "read" },
                ["planimetry"] = new[] { "documentation" },
                ["audit"] = new[] { "read" },
                ["coordination"] = new[] { "read" },
                ["schedules"] = new[] { "read" },
                ["family"] = new[] { "read" },
                ["interoperability"] = new[] { "read" },
                ["interop"] = new[] { "read" },
                ["iso19650"] = new[] { "read" },
                ["powerbi"] = new[] { "interoperability" },
                ["cad"] = new[] { "read" },
                ["cad_ifc"] = new[] { "read" },
                ["navisworks"] = new[] { "read" },
                ["msproject"] = new[] { "local" },
                ["legacy_recipes"] = new[] { "read" }
            };

        public static HashSet<string> ResolveActivePacks(IEnumerable<string>? requestedPacks)
        {
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "core" };

            if (requestedPacks == null)
            {
                foreach (string key in Dependencies.Keys)
                    active.Add(key);
                return active;
            }

            var queue = new Queue<string>();
            foreach (string raw in requestedPacks)
            {
                string trimmed = (raw ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string key in Dependencies.Keys)
                        active.Add(key);
                    return active;
                }
                if (Dependencies.ContainsKey(trimmed) && active.Add(trimmed))
                    queue.Enqueue(trimmed);
            }

            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                if (!Dependencies.TryGetValue(current, out string[]? deps)) continue;
                foreach (string dep in deps)
                {
                    if (active.Add(dep))
                        queue.Enqueue(dep);
                }
            }

            return active;
        }

        public static bool IsToolVisible(ToolDescriptor tool, HashSet<string> activePacks, PermissionProfile profile)
        {
            if (tool == null) return false;
            if (!activePacks.Contains(tool.Pack)) return false;

            if (profile == PermissionProfile.ReadOnly && !tool.ReadOnly)
                return false;

            if (profile != PermissionProfile.UnsafeCode &&
                string.Equals(tool.Pack, "unsafe_code", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }
    }
}
