using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Server.Local;

namespace Scio.Server
{
    /// <summary>
    /// Registers SCIO's local-first SQLite, reporting, batch-audit, and progress-takeoff tools on Scio.Server.
    /// </summary>
    internal static class LocalToolsRegistrar
    {
        public static void RegisterAll(ServerToolRegistry registry)
        {
            Register(
                registry,
                name: "scio_query_local",
                pack: "local",
                description: "Query local SQLite runs ingested from Revit (list_runs, sql, aggregate, get_ids) with zero Revit UI-thread cost.",
                readOnly: true,
                openWorld: false,
                executor: (args, ct) => QueryLocalTool.Handle(args, ct));

            Register(
                registry,
                name: "scio_report",
                pack: "local",
                description: "Generate executive HTML or Markdown reports from local SCIO SQLite runs.",
                readOnly: false,
                openWorld: true,
                executor: (args, ct) => ReportTool.Handle(args, ct));

            Register(
                registry,
                name: "scio_batch_audit",
                pack: "local",
                description: "Cross-model audit comparing multiple local SQLite runs across projects/disciplines.",
                readOnly: false,
                openWorld: true,
                executor: (args, ct) => BatchAuditTool.Handle(args, ct));

            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_batch_queue",
                    Pack = "local",
                    Description = "Fault-tolerant unattended multi-model batch orchestrator (operation: plan, run, status) with optional background auto_open/auto_close and minimized Revit launch.",
                    ReadOnly = false,
                    OpenWorld = true,
                    InputSchema = new JObject { ["type"] = "object", ["additionalProperties"] = true }
                },
                async (req, ct) =>
                {
                    try
                    {
                        var data = await BatchQueueOrchestrator.HandleAsync(registry, req.Arguments, ct).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, data, "scio_batch_queue completed.");
                    }
                    catch (ToolRefusalException ex)
                    {
                        return ToolResponse.Refusal(req.RequestId, "refused", ex.Message);
                    }
                    catch (Exception ex)
                    {
                        return ToolResponse.Failure(req.RequestId, "batch_queue_error", ex.Message);
                    }
                });

            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_cad_headless_extract",
                    Pack = "local",
                    Description = "True headless DWG extractor via AutoCAD Core Console (accoreconsole.exe, zero UI): extract layers, lines/polylines, blocks+attributes, texts, and dimensions in mm from single DWGs or folders.",
                    ReadOnly = true,
                    OpenWorld = true,
                    InputSchema = new JObject { ["type"] = "object", ["additionalProperties"] = true }
                },
                async (req, ct) =>
                {
                    try
                    {
                        var data = await HeadlessCadTool.HandleAsync(req.Arguments, ct).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, data, "scio_cad_headless_extract completed.");
                    }
                    catch (ToolRefusalException ex)
                    {
                        return ToolResponse.Refusal(req.RequestId, "refused", ex.Message);
                    }
                    catch (Exception ex)
                    {
                        return ToolResponse.Failure(req.RequestId, "headless_cad_error", ex.Message);
                    }
                });

            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_cad_match_to_model",
                    Pack = "local",
                    Description = "Cross-match a DWG floor plan (column rectangles, beam axes, or points) against Revit model elements by fitting a 2D rigid/similarity transformation from 3+ control_pairs. Reports transformation, RMS/max residual, matched elements with offsets, missing-in-Revit, extra-in-Revit, and writes full CSV to %USERPROFILE%\\.scio\\salidas\\.",
                    ReadOnly = true,
                    OpenWorld = true,
                    InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""required"": [""control_pairs""],
  ""properties"": {
    ""control_pairs"": { ""type"": ""array"", ""minItems"": 2, ""items"": { ""type"": ""object"" } },
    ""mode"": { ""type"": ""string"", ""enum"": [""columns"", ""beams"", ""points""], ""default"": ""columns"" },
    ""cad_layers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""column_layers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""beam_layers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""cad_entities_csv"": { ""type"": ""string"" },
    ""cad_points"": { ""type"": ""array"", ""items"": {} },
    ""cad_lines"": { ""type"": ""array"", ""items"": {} },
    ""revit_category"": { ""type"": ""string"", ""default"": ""Structural Columns"" },
    ""revit_level"": { ""type"": ""string"" },
    ""revit_type"": { ""type"": ""string"" },
    ""revit_points"": { ""type"": ""array"", ""items"": {} },
    ""match_tolerance_mm"": { ""type"": ""number"", ""default"": 150 },
    ""allow_scale"": { ""type"": ""boolean"", ""default"": false },
    ""max_items"": { ""type"": ""integer"", ""minimum"": 0, ""maximum"": 500, ""default"": 50 },
    ""document"": { ""type"": ""string"" },
    ""units_override"": { ""type"": ""string"", ""enum"": [""m"", ""mm"", ""cm""] },
    ""session_pid"": { ""type"": ""integer"" },
    ""target_document"": { ""type"": ""string"" }
  },
  ""additionalProperties"": true
}")
                },
                async (req, ct) =>
                {
                    try
                    {
                        var data = await CadMatchToModelTool.HandleAsync(registry, req.Arguments, ct).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, data, "scio_cad_match_to_model completed.");
                    }
                    catch (ToolRefusalException ex)
                    {
                        return ToolResponse.Refusal(req.RequestId, "refused", ex.Message);
                    }
                    catch (Exception ex)
                    {
                        return ToolResponse.Failure(req.RequestId, "cad_match_error", ex.Message);
                    }
                });

            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_cad_beams_from_lines",
                    Pack = "local",
                    Description = "Pair parallel 2D CAD lines into structural beam spans (axis centerline, width_mm, length_mm, angle_deg, nearest text label). Reads from a live AutoCAD/Civil 3D session, headless .dwg, exported CSVs, or inline lines/texts, and writes full beam schedule CSV to %USERPROFILE%\\.scio\\salidas\\.",
                    ReadOnly = true,
                    OpenWorld = true,
                    InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""dwg_path"": { ""type"": ""string"" },
    ""entities_csv"": { ""type"": ""string"" },
    ""texts_csv"": { ""type"": ""string"" },
    ""lines"": { ""type"": ""array"", ""items"": {} },
    ""texts"": { ""type"": ""array"", ""items"": {} },
    ""layer_filter"": { ""type"": ""string"" },
    ""text_layer"": { ""type"": ""string"" },
    ""label_regex"": { ""type"": ""string"" },
    ""min_width_mm"": { ""type"": ""number"", ""default"": 120 },
    ""max_width_mm"": { ""type"": ""number"", ""default"": 1000 },
    ""min_length_mm"": { ""type"": ""number"", ""default"": 300 },
    ""min_overlap_mm"": { ""type"": ""number"", ""default"": 300 },
    ""angle_tolerance_deg"": { ""type"": ""number"", ""default"": 3 },
    ""label_search_radius_mm"": { ""type"": ""number"", ""default"": 1500 },
    ""max_items"": { ""type"": ""integer"", ""minimum"": 10, ""maximum"": 2000, ""default"": 300 },
    ""session_pid"": { ""type"": ""integer"" },
    ""session_host"": { ""type"": ""string"", ""enum"": [""autocad"", ""civil3d""] }
  },
  ""additionalProperties"": true
}")
                },
                async (req, ct) =>
                {
                    try
                    {
                        var data = await CadBeamsFromLinesTool.HandleAsync(registry, req.Arguments, ct).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, data, "scio_cad_beams_from_lines completed.");
                    }
                    catch (ToolRefusalException ex)
                    {
                        return ToolResponse.Refusal(req.RequestId, "refused", ex.Message);
                    }
                    catch (Exception ex)
                    {
                        return ToolResponse.Failure(req.RequestId, "cad_beams_error", ex.Message);
                    }
                });

            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_cad_diff",
                    Pack = "local",
                    Description = "Compare two CAD versions (two .dwg files via accoreconsole, two exported CSVs/JSON snapshots, or two live AutoCAD/Civil 3D sessions via baseline_pid/revised_pid) by normalized text content (Ø/%%C) and layer. Detects duplicate sheets and writes full diff CSV + JSON to %USERPROFILE%\\.scio\\salidas\\cad_diff\\.",
                    ReadOnly = true,
                    OpenWorld = true,
                    InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""path_a"": { ""type"": ""string"" },
    ""path_b"": { ""type"": ""string"" },
    ""space"": { ""type"": ""string"", ""enum"": [""model"", ""paper"", ""all""], ""default"": ""model"" },
    ""layers_ignore"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""move_tolerance_mm"": { ""type"": ""number"", ""default"": 5 },
    ""position_tolerance_m"": { ""type"": ""number"", ""description"": ""Position/move tolerance in meters (overrides move_tolerance_mm; T39)."" },
    ""position_tolerance_mm"": { ""type"": ""number"", ""description"": ""Position/move tolerance in mm (overrides move_tolerance_mm; T39)."" },
    ""normalize_xref_prefix"": { ""type"": ""boolean"", ""default"": false, ""description"": ""Strip AutoCAD XREF prefixes (e.g. 'XREF-IEG 0611$0$' or 'XREF|') from layer and block names and pair rebound entities by geometry (T39)."" },
    ""units_override_a"": { ""type"": ""string"", ""enum"": [""m"", ""mm"", ""cm""] },
    ""units_override_b"": { ""type"": ""string"", ""enum"": [""m"", ""mm"", ""cm""] },
    ""detail_csv"": { ""type"": ""boolean"", ""default"": true },
    ""baseline_dwg"": { ""type"": ""string"" },
    ""revised_dwg"": { ""type"": ""string"" },
    ""baseline_path"": { ""type"": ""string"" },
    ""revised_path"": { ""type"": ""string"" },
    ""baseline_csv"": { ""type"": ""string"" },
    ""revised_csv"": { ""type"": ""string"" },
    ""baseline_pid"": { ""type"": ""integer"" },
    ""revised_pid"": { ""type"": ""integer"" },
    ""layers"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
    ""layer_match"": { ""type"": ""string"", ""enum"": [""contains"", ""exact""], ""default"": ""contains"" },
    ""normalize_symbols"": { ""type"": ""boolean"", ""default"": true },
    ""ignore_case"": { ""type"": ""boolean"", ""default"": true },
    ""dedupe_within_file"": { ""type"": ""boolean"", ""default"": true },
    ""duplicate_min_distance_mm"": { ""type"": ""number"", ""default"": 5000 },
    ""max_items"": { ""type"": ""integer"", ""minimum"": 10, ""maximum"": 2000, ""default"": 200 }
  },
  ""additionalProperties"": true
}")
                },
                async (req, ct) =>
                {
                    try
                    {
                        var data = await CadDiffTool.HandleAsync(registry, req.Arguments, ct).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, data, "scio_cad_diff completed.");
                    }
                    catch (ToolRefusalException ex)
                    {
                        return ToolResponse.Refusal(req.RequestId, "refused", ex.Message);
                    }
                    catch (Exception ex)
                    {
                        return ToolResponse.Failure(req.RequestId, "cad_diff_error", ex.Message);
                    }
                });

            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_cad_revit_diff",
                    Pack = "local",
                    Description = "End-to-end CAD-vs-Revit audit and governed background Revit update engine (operation: status, audit, plan_update, apply_update). Extracts DWGs headlessly, opens Revit models in background (activate:false), reports diffs, and updates deliverables with dry-run confirmation token.",
                    ReadOnly = false,
                    OpenWorld = true,
                    InputSchema = new JObject { ["type"] = "object", ["additionalProperties"] = true }
                },
                async (req, ct) =>
                {
                    try
                    {
                        var data = await CadRevitDiffTool.HandleAsync(registry, req.Arguments, ct).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, data, "scio_cad_revit_diff completed.");
                    }
                    catch (ToolRefusalException ex)
                    {
                        return ToolResponse.Refusal(req.RequestId, "refused", ex.Message);
                    }
                    catch (Exception ex)
                    {
                        return ToolResponse.Failure(req.RequestId, "cad_revit_diff_error", ex.Message);
                    }
                });

            Register(
                registry,
                name: "scio_progress_takeoff",
                pack: "local",
                description: "Compare baseline vs current quantity takeoff runs in local SQLite and compute volumetric/area/count deltas.",
                readOnly: false,
                openWorld: true,
                executor: (args, ct) => ProgressTakeoffTool.Handle(args, ct));

            Register(
                registry,
                name: "scio_bi_export",
                pack: "local",
                description: "Local-first BI star-schema, cut-off history, Power BI & Web Bundle engine over scio_local.db: tag_cutoff, list_cutoffs, scurve, export_powerbi, and export_web_bundle.",
                readOnly: false,
                openWorld: true,
                executor: (args, ct) => BiExportTool.Handle(args, ct));

            Register(
                registry,
                name: "scio_suggest_workflow",
                pack: "core",
                description: "Recommend Sutra v1.0.0 tools and workflow steps for a natural-language BIM goal (ES/EN).",
                readOnly: true,
                openWorld: false,
                executor: (args, ct) => SuggestWorkflowTool.Handle(registry, args));

            Register(
                registry,
                name: "scio_telemetry",
                pack: "local",
                description: "Strictly opt-in anonymous usage telemetry (OFF by default) with automatic periodic/shutdown sending plus local usage insights: status, preview, insights, auto_flush, flush (refused when OFF), or clear.",
                readOnly: false,
                openWorld: true,
                executor: (args, ct) => TelemetryTool.Handle(args, ct));

            Register(
                registry,
                name: "scio_repair_memory",
                pack: "local",
                description: "Local redacted failure-and-remedy memory (list, advice, observe, remedy, quarantine, release).",
                readOnly: false,
                openWorld: false,
                executor: (args, ct) => RepairMemoryTool.Handle(args, ct));

            Register(
                registry,
                name: "scio_promote_script",
                pack: "local",
                description: "Governed script promotion ladder (list, show, propose, review, approve, activate, deactivate, source, resolve, invocation, export_pyrevit).",
                readOnly: false,
                openWorld: true,
                executor: (args, ct) => PromoteScriptTool.Handle(args, ct));

            Register(
                registry,
                name: "scio_distill",
                pack: "local",
                description: "Distill repeated MCP sessions into zero-LLM pyRevit buttons and inspect tool usage/polish insights (sessions, insights, plan, generate_pyrevit).",
                readOnly: true,
                openWorld: false,
                executor: (args, ct) => DistillTool.Handle(args, ct));

            Register(
                registry,
                name: "scio_submit_job",
                pack: "core",
                description: "Submit a long-running tool call asynchronously and receive a job_id to poll with scio_job_status. Pass 'tool', 'arguments' (object; alias 'args' also accepted), and optional 'job_timeout_sec' (30-10800; per-tool defaults apply, e.g. scio_ifc_batch=5400s). Non-cancellable Revit API jobs remain 'running' until Revit finishes.",
                readOnly: false,
                openWorld: false,
                executor: (args, ct) => registry.Jobs.Submit(registry, args));

            Register(
                registry,
                name: "scio_file_ops",
                pack: "local",
                description: "Server-side file operations (copy, hash, list) with zero Revit dependency. Streams large multi-GB BIM files (RVT/IFC/NWD/NWC) with 1-4 MB buffers, SHA-256/SHA-1/MD5 verification, dry_run preview, and directory listing.",
                readOnly: false,
                openWorld: true,
                executor: (args, ct) => FileOpsTool.Handle(args, ct));

            Register(
                registry,
                name: "scio_job_status",
                pack: "core",
                description: "Poll status/result, completed_utc, and output file sizes of an asynchronous job submitted via scio_submit_job or auto-promoted from scio_code_mode (or list recent jobs).",
                readOnly: true,
                openWorld: false,
                executor: (args, ct) => registry.Jobs.Status(args));

            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_job_cancel",
                    Pack = "core",
                    Description = "Cancel a queued or cancellable running background job by job_id (F11). Reports cancellable=false with guidance for non-cancellable Revit API exports.",
                    ReadOnly = false,
                    OpenWorld = false,
                    InputSchema = JObject.Parse(@"{""type"":""object"",""required"":[""job_id""],""properties"":{""job_id"":{""type"":""string"",""description"":""Job ID returned by scio_submit_job or scio_code_mode.""}}} ")
                },
                async (req, ct) =>
                {
                    try
                    {
                        var data = await registry.Jobs.CancelAsync(registry, req.Arguments ?? new JObject(), ct).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, data, data.Value<bool?>("cancelled") == true
                            ? $"Cancellation requested for job '{data.Value<string>("job_id")}'."
                            : (data.Value<string>("warning") ?? data.Value<string>("note") ?? "Job not cancelled."));
                    }
                    catch (ToolRefusalException ex)
                    {
                        return ToolResponse.Refusal(req.RequestId, "refused", ex.Message);
                    }
                    catch (Exception ex)
                    {
                        return ToolResponse.Failure(req.RequestId, "job_cancel_error", ex.Message);
                    }
                });

            Register(
                registry,
                name: "scio_run_procedure",
                pack: "local",
                description: "Stateful guided BIM procedure & QA harness runner (start, advance, decide, record, reconcile, export_dossier, status, abandon) with optional enforce_gates checkpoints.",
                readOnly: false,
                openWorld: false,
                executor: (args, ct) => ProcedureRunnerTool.Handle(args, ct, registry: registry));

            Register(
                registry,
                name: "scio_audit_access",
                pack: "core",
                description: "Inspect active permission profile, tool packs, schema mode, mock mode, Python authorization, and telemetry state.",
                readOnly: true,
                openWorld: false,
                executor: (args, ct) => AuditAccessTool.HandleAuditAccess(registry));

            Register(
                registry,
                name: "scio_audit_log",
                pack: "local",
                description: "Query, summarize, or export the user-attributable SQLite audit trail of mutating BIM operations (operation: query, summary, export) with SHA-256 integrity hashes.",
                readOnly: true,
                openWorld: false,
                executor: (args, ct) => AuditLogTool.Handle(args, ct));

            Register(
                registry,
                name: "scio_standards",
                pack: "local",
                description: "List, read, or validate local BIM standard / BEP profiles (Firm Brain) from ~/.scio/standards or .sutra/standards (operation: list, read, validate).",
                readOnly: true,
                openWorld: false,
                executor: (args, ct) => FirmBrainResourceProvider.HandleTool(args));

            Register(
                registry,
                name: "scio_request_python_access",
                pack: "core",
                description: "Check Python execution authorization status or log an owner-approval request (never self-approves).",
                readOnly: false,
                openWorld: false,
                executor: (args, ct) => AuditAccessTool.HandleRequestPythonAccess(args, ct));

            Register(
                registry,
                name: "scio_naming",
                pack: "local",
                description: "Configurable N-field nomenclature engine (host-agnostic: Civil 3D, AutoCAD, Revit, or local folders). Supports ISO 19650 7-field, 9-field extended, 10-field linear infrastructure, or arbitrary custom schemas saved in %USERPROFILE%\\.scio\\naming-schemas.json: generate, validate (name/names/folder_path), parse, list_schemas, get_schema, save_schema, delete_schema.",
                readOnly: false,
                openWorld: true,
                executor: (args, ct) => NamingTool.Handle(args, ct));

            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_plan_from_image",
                    Pack = "local",
                    Description = "Host-resident read-only raster-to-vector planner (Otsu + Zhang-Suen thinning + Douglas-Peucker) with explicit scale calibration producing segments for scio_create_detail_lines or wall candidates for scio_create_elements.",
                    ReadOnly = true,
                    OpenWorld = false,
                    InputSchema = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["image_path"] = new JObject { ["type"] = "string", ["description"] = "Absolute path to PNG/JPG/BMP/TIFF image file." },
                            ["mm_per_pixel"] = new JObject { ["type"] = "number", ["description"] = "Explicit scale calibration in millimeters per pixel." },
                            ["calibration_point_1_px"] = new JObject { ["type"] = "array", ["description"] = "First calibration point [x, y] in pixels." },
                            ["calibration_point_2_px"] = new JObject { ["type"] = "array", ["description"] = "Second calibration point [x, y] in pixels." },
                            ["known_distance_mm"] = new JObject { ["type"] = "number", ["description"] = "Known real-world distance in mm between the two calibration points." },
                            ["origin_x_mm"] = new JObject { ["type"] = "number", ["description"] = "Optional model X origin in mm (default 0)." },
                            ["origin_y_mm"] = new JObject { ["type"] = "number", ["description"] = "Optional model Y origin in mm (default 0)." },
                            ["threshold_mode"] = new JObject { ["type"] = "string", ["enum"] = new JArray("otsu", "manual"), ["description"] = "Binarization mode (default otsu)." },
                            ["manual_threshold"] = new JObject { ["type"] = "integer", ["description"] = "Manual grayscale threshold 0..255 (default 128)." },
                            ["dark_foreground"] = new JObject { ["type"] = "boolean", ["description"] = "True if lines/walls are dark on light background (default true)." },
                            ["min_segment_mm"] = new JObject { ["type"] = "number", ["description"] = "Minimum vectorized segment length in mm (default 150)." },
                            ["simplify_tolerance_mm"] = new JObject { ["type"] = "number", ["description"] = "Douglas-Peucker tolerance in mm (default 25)." },
                            ["min_wall_thickness_mm"] = new JObject { ["type"] = "number", ["description"] = "Minimum parallel wall thickness in mm (default 80)." },
                            ["max_wall_thickness_mm"] = new JObject { ["type"] = "number", ["description"] = "Maximum parallel wall thickness in mm (default 450)." },
                            ["max_segments"] = new JObject { ["type"] = "integer", ["description"] = "Maximum segments to return (default 300)." },
                            ["target"] = new JObject { ["type"] = "string", ["enum"] = new JArray("detail_lines", "walls"), ["description"] = "Intended downstream target (default detail_lines)." }
                        },
                        ["required"] = new JArray("image_path"),
                        ["additionalProperties"] = false
                    }
                },
                (req, ct) =>
                {
                    var argsCopy = (req.Arguments?.DeepClone() as JObject) ?? new JObject();
                    argsCopy["_request_id"] = req.RequestId;
                    return PlanFromImageTool.Handle(argsCopy, ct);
                });

            // T66: scio_cad_diff_to_model
            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_cad_diff_to_model",
                    Pack = "local",
                    Description = "Diff INSERT blocks between two DWG versions (or CSVs) and cross-match against a live Revit category to produce ready-to-run to_move, to_delete, and to_add action lists (T66).",
                    ReadOnly = true,
                    OpenWorld = true,
                    ServerSide = true,
                    InputSchema = new JObject { ["type"] = "object", ["additionalProperties"] = true }
                },
                async (req, ct) =>
                {
                    try
                    {
                        var data = await CadDiffToModelTool.HandleAsync(registry, req.Arguments ?? new JObject(), ct).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, data, "scio_cad_diff_to_model completed.");
                    }
                    catch (ToolRefusalException ex) { return ToolResponse.Refusal(req.RequestId, "refused", ex.Message); }
                    catch (Exception ex) { return ToolResponse.Failure(req.RequestId, "cad_diff_to_model_error", ex.Message); }
                });

            // T67: scio_navis_batch (headless NWD/NWF via FiletoolsTaskRunner.exe)
            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_navis_batch",
                    Pack = "navisworks",
                    Description = "Headless Navisworks federation without GUI via FiletoolsTaskRunner.exe (Batch Utility): builds a .nwd or .nwf from a file list or folder scan (T67).",
                    ReadOnly = false,
                    OpenWorld = true,
                    ServerSide = true,
                    InputSchema = new JObject { ["type"] = "object", ["additionalProperties"] = true }
                },
                async (req, ct) =>
                {
                    try
                    {
                        var data = await NavisBatchTool.HandleAsync(req.Arguments ?? new JObject(), ct).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, data, "scio_navis_batch completed.");
                    }
                    catch (ToolRefusalException ex) { return ToolResponse.Refusal(req.RequestId, "refused", ex.Message); }
                    catch (Exception ex) { return ToolResponse.Failure(req.RequestId, "navis_batch_error", ex.Message); }
                });

            // T78: scio_coord_report
            Register(
                registry,
                name: "scio_coord_report",
                pack: "navisworks",
                description: "Generate a SCIO DC branded BIM Coordination Report (print-ready HTML + Markdown) with model audit, clash KPIs, viewpoint PNG gallery, 4D notes, RFIs, and pendings (T78).",
                readOnly: false,
                openWorld: true,
                executor: (args, ct) => CoordReportTool.Handle(args));

            // T79: scio_navis_pipeline
            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_navis_pipeline",
                    Pack = "navisworks",
                    Description = "Execute a JSON coordination recipe chaining NWC export -> batch NWD -> federate -> model audit -> sets -> appearance -> QA -> clash matrix -> triage -> viewpoints -> coordination report (T79).",
                    ReadOnly = false,
                    OpenWorld = true,
                    ServerSide = true,
                    InputSchema = new JObject { ["type"] = "object", ["additionalProperties"] = true }
                },
                async (req, ct) =>
                {
                    try
                    {
                        var data = await NavisPipelineTool.HandleAsync(registry, req.Arguments ?? new JObject(), ct).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, data, "scio_navis_pipeline completed.");
                    }
                    catch (ToolRefusalException ex) { return ToolResponse.Refusal(req.RequestId, "refused", ex.Message); }
                    catch (Exception ex) { return ToolResponse.Failure(req.RequestId, "navis_pipeline_error", ex.Message); }
                });
        }

        private static void Register(
            ServerToolRegistry registry,
            string name,
            string pack,
            string description,
            bool readOnly,
            bool openWorld,
            Func<JObject, CancellationToken, JObject> executor)
        {
            registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = name,
                    Pack = pack,
                    Description = description,
                    ReadOnly = readOnly,
                    OpenWorld = openWorld,
                    ServerSide = true,
                    InputSchema = new JObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = true
                    }
                },
                (req, ct) =>
                {
                    try
                    {
                        JObject data = executor(req.Arguments ?? new JObject(), ct);
                        return Task.FromResult(ToolResponse.Success(
                            req.RequestId,
                            data,
                            $"{name} completed.",
                            readOnly ? VerificationStatus.ReadOnly : VerificationStatus.Verified,
                            hostVerified: true));
                    }
                    catch (ToolRefusalException tre)
                    {
                        return Task.FromResult(ToolResponse.Refusal(req.RequestId, "refused", tre.Message, details: tre.Details));
                    }
                    catch (Exception ex)
                    {
                        return Task.FromResult(ToolResponse.Failure(req.RequestId, "local_tool_error", ex.Message));
                    }
                });
        }
    }
}
