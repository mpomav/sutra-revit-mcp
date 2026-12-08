using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Scio.Server
{
    /// <summary>
    /// Built-in MCP Prompts catalog (prompts/list and prompts/get) providing guided,
    /// organisation-neutral BIM/CAD/BI workflows for Sutra MCP clients.
    /// </summary>
    internal static class McpPromptCatalog
    {
        internal sealed class PromptArgument
        {
            public string Name { get; init; } = string.Empty;
            public string Description { get; init; } = string.Empty;
            public bool Required { get; init; }
        }

        internal sealed class PromptDefinition
        {
            public string Name { get; init; } = string.Empty;
            public string Description { get; init; } = string.Empty;
            public PromptArgument[] Arguments { get; init; } = Array.Empty<PromptArgument>();
            public Func<JObject, string> BuildUserMessage { get; init; } = _ => string.Empty;
        }

        private static readonly PromptDefinition[] Prompts =
        {
            new PromptDefinition
            {
                Name = "sutra_audit_missing_params",
                Description = "Audit missing Revit parameters across elements and draft a dry_run remediation plan before committing any writes.",
                Arguments = new[]
                {
                    new PromptArgument { Name = "category", Description = "Optional Revit category filter (e.g. Walls, Structural Columns).", Required = false },
                    new PromptArgument { Name = "parameters", Description = "Comma-separated required parameter names to verify.", Required = false }
                },
                BuildUserMessage = args =>
                {
                    string cat = Arg(args, "category", "all modeled categories");
                    string parms = Arg(args, "parameters", "the project's required BIM parameters");
                    return $"Run a structured Sutra parameter QA workflow on the active Revit document:\n" +
                           $"1. Verify session health with `scio_health` and inspect model context.\n" +
                           $"2. Audit missing/empty values for {parms} scoped to {cat} using `scio_auditoria_parametros`.\n" +
                           $"3. Query `scio_query_local` on the ingested `auditoria_parametros` run to group missing counts by category and level.\n" +
                           $"4. Propose a safe remediation batch using `dry_run=true` first; do not commit mutations until I review the preview and confirm.";
                }
            },
            new PromptDefinition
            {
                Name = "sutra_takeoff_cutoff",
                Description = "End-to-end quantity takeoff cut-off workflow: extract quantities, tag cut-off date in SQLite, compare against baseline, and prepare S-curve BI output.",
                Arguments = new[]
                {
                    new PromptArgument { Name = "cutoff_date", Description = "Cut-off date in ISO format YYYY-MM-DD (default: today).", Required = false },
                    new PromptArgument { Name = "cutoff_label", Description = "Human-readable cut-off label (e.g. Corte-04, Mes-03).", Required = false },
                    new PromptArgument { Name = "model_name", Description = "Optional model name filter for historical comparison.", Required = false }
                },
                BuildUserMessage = args =>
                {
                    string date = Arg(args, "cutoff_date", DateTime.UtcNow.ToString("yyyy-MM-dd"));
                    string label = Arg(args, "cutoff_label", $"Corte-{date}");
                    string model = Arg(args, "model_name", "the active model");
                    return $"Execute a Sutra quantity takeoff cut-off cycle for {model}:\n" +
                           $"1. Run `scio_metrado_partidas` (or `scio_quantities`) on the active model so results ingest into local SQLite (`scio_local.db`).\n" +
                           $"2. Tag the new run in `scio_bi_export` (`operation=\"tag_cutoff\"`, `cutoff_date=\"{date}\"`, `cutoff_label=\"{label}\"`).\n" +
                           $"3. Run `scio_progress_takeoff` against the previous cut-off run to summarize volume/area/length/count deltas.\n" +
                           $"4. Run `scio_bi_export` (`operation=\"export_powerbi\"`) to generate star-schema CSVs, S-curve series, DAX measures, and a repeatable cut-off log.";
                }
            },
            new PromptDefinition
            {
                Name = "sutra_c3d_corridor_audit",
                Description = "Inspect a live AutoCAD / Civil 3D infrastructure drawing: surfaces, alignments, corridors, property sets, and station-offset checks.",
                Arguments = new[]
                {
                    new PromptArgument { Name = "alignment_name", Description = "Optional Civil 3D alignment name to focus on.", Required = false }
                },
                BuildUserMessage = args =>
                {
                    string alignment = Arg(args, "alignment_name", "all active alignments");
                    return $"Run a Sutra Civil 3D infrastructure inspection:\n" +
                           $"1. Pin the Civil 3D host with `scio_target` (`host=\"civil3d\"`) and read drawing context with `scio_cad_context`.\n" +
                           $"2. Inspect surfaces, alignments ({alignment}), corridors, and pipe networks using `scio_c3d_inspect`.\n" +
                           $"3. Inspect attached Property Sets using `scio_c3d_property_sets` and sample key stations if needed with `scio_c3d_station_offset`.\n" +
                           $"4. Export tabular data with `scio_c3d_export` into local SQLite and summarize key engineering metrics and anomalies.";
                }
            },
            new PromptDefinition
            {
                Name = "sutra_qa_presync",
                Description = "Pre-synchronization Revit QA checklist: health, warnings, naming compliance, parameter completeness, and executive report.",
                Arguments = new[]
                {
                    new PromptArgument { Name = "standard", Description = "Optional naming/QA standard or schema name (provided at call time).", Required = false }
                },
                BuildUserMessage = args =>
                {
                    string standard = Arg(args, "standard", "the project's active naming/QA criteria");
                    return $"Run a Sutra pre-sync QA review against {standard}:\n" +
                           $"1. Check active session and document state with `scio_health` and `scio_presync_check`.\n" +
                           $"2. Audit model warnings and health with `scio_audit_model`.\n" +
                           $"3. Validate element/file naming with `scio_naming` or `scio_naming_check` using {standard}.\n" +
                           $"4. Generate a concise executive Markdown/HTML QA summary via `scio_report` without modifying the Revit model.";
                }
            },
            new PromptDefinition
            {
                Name = "sutra_incremental_harness",
                Description = "Incremental QA-gated BIM modeling/remediation harness: enforces step-by-step dry_run, post-commit verification, warning checks, and audit dossier export.",
                Arguments = new[]
                {
                    new PromptArgument { Name = "playbook", Description = "Playbook name (incremental_modeling_qa, cad_to_bim_verified, pre_delivery_gate).", Required = false },
                    new PromptArgument { Name = "standard_profile", Description = "Optional local Firm Brain standard profile name from sutra://standards/.", Required = false }
                },
                BuildUserMessage = args =>
                {
                    string playbook = Arg(args, "playbook", "incremental_modeling_qa");
                    string profile = Arg(args, "standard_profile", "none");
                    return $"Run a Sutra incremental QA harness using playbook `{playbook}` (standard_profile: `{profile}`):\n" +
                           $"1. If a standard_profile is set, load it via `scio_standards` (`operation=\"read\"`) or MCP resource `sutra://standards/{profile}`.\n" +
                           $"2. Start the gated procedure via `scio_run_procedure` (`operation=\"start\"`, `procedure=\"{playbook}\"`, `enforce_gates=true`).\n" +
                           $"3. For each step, run `dry_run=true` first, verify post-commit state and warnings, record compact evidence with `scio_run_procedure` (`operation=\"record\"`, `gate_passed=true`), and advance only when the gate passes (or ask me for explicit signoff via `operation=\"decide\"`).\n" +
                           $"4. Finish by exporting the verifiable QA dossier (`operation=\"export_dossier\"`) and `scio_audit_log` summary.";
                }
            },
            new PromptDefinition
            {
                Name = "sutra_bi_powerbi_package",
                Description = "Export local SQLite historical takeoff runs as a Power BI Desktop star-schema package (fact/dim CSVs, S-curve, DAX measures, and JSON run log).",
                Arguments = new[]
                {
                    new PromptArgument { Name = "model_name", Description = "Optional model name filter in scio_local.db.", Required = false },
                    new PromptArgument { Name = "output_dir", Description = "Optional subfolder name under %USERPROFILE%\\.scio\\salidas\\.", Required = false }
                },
                BuildUserMessage = args =>
                {
                    string model = Arg(args, "model_name", "all ingested models");
                    string outDir = Arg(args, "output_dir", "default salidas folder");
                    return $"Build a local-first Power BI Desktop package from Sutra SQLite history for {model}:\n" +
                           $"1. Inspect available cut-offs with `scio_bi_export` (`operation=\"list_cutoffs\"`).\n" +
                           $"2. Inspect the star-schema S-curve preview with `scio_bi_export` (`operation=\"scurve\"`).\n" +
                           $"3. Export the full Power BI star-schema package (`operation=\"export_powerbi\"`, target: {outDir}) containing `fact_metrados.csv`, `dim_partidas.csv`, `dim_cortes.csv`, `curva_s.csv`, `medidas_avance.dax`, and `bitacora_corte.json`.\n" +
                           $"4. Return the exact generated file paths and explain how to load the folder into Power BI Desktop.";
                }
            }
        };

        public static JObject BuildPromptsList()
        {
            var arr = new JArray(Prompts.Select(p => new JObject
            {
                ["name"] = p.Name,
                ["description"] = p.Description,
                ["arguments"] = new JArray(p.Arguments.Select(a => new JObject
                {
                    ["name"] = a.Name,
                    ["description"] = a.Description,
                    ["required"] = a.Required
                }))
            }));
            return new JObject { ["prompts"] = arr };
        }

        public static bool TryGetPrompt(string name, JObject arguments, out JObject result, out string error)
        {
            result = new JObject();
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(name))
            {
                error = "Prompt name is required.";
                return false;
            }

            var prompt = Prompts.FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.Ordinal));
            if (prompt == null)
            {
                error = $"Prompt not found: {name}";
                return false;
            }

            var safeArgs = arguments ?? new JObject();
            foreach (var requiredArg in prompt.Arguments.Where(a => a.Required))
            {
                if (string.IsNullOrWhiteSpace(safeArgs.Value<string>(requiredArg.Name)))
                {
                    error = $"Missing required prompt argument: {requiredArg.Name}";
                    return false;
                }
            }

            string text = prompt.BuildUserMessage(safeArgs);
            result = new JObject
            {
                ["description"] = prompt.Description,
                ["messages"] = new JArray(new JObject
                {
                    ["role"] = "user",
                    ["content"] = new JObject
                    {
                        ["type"] = "text",
                        ["text"] = text
                    }
                })
            };
            return true;
        }

        private static string Arg(JObject args, string key, string fallback)
        {
            string? val = args?.Value<string>(key)?.Trim();
            return string.IsNullOrWhiteSpace(val) ? fallback : val;
        }
    }
}
