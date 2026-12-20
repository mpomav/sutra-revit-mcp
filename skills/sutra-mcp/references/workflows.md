# Sutra — Standard BIM/CAD Workflows

Use these playbooks for common multi-step BIM, CAD, 4D, and BI workflows. Always inspect exact parameter schemas with `scio_describe_tool` before executing unfamiliar tools.

---

## 1. Revit Parameter QA & Safe Remediation
1. Check session with `scio_target` + `scio_health`.
2. Run `scio_auditoria_parametros` scoped to target categories and required parameter names (results auto-ingest into `scio_local.db`).
3. Summarize missing counts by category/level using `scio_query_local`.
4. Draft a batch fix using `scio_execute_plan` or parameter write tool with `dry_run: true`.
5. Present the preview and `confirmation_token` to the user. Commit (`dry_run: false`) only after explicit approval, then re-read affected elements.

---

## 2. Quantity Takeoff, Cut-Off History & S-Curve BI
1. Extract quantities from Revit using `scio_progress_takeoff` or category/structure takeoff tools (`scio_query_structure`, etc.).
2. Tag the cut-off date in local SQLite via `scio_bi_export` (`operation: "tag_cutoff"`).
3. Compare against previous cut-offs (`operation: "list_cutoffs"`, `"scurve"`) or query custom SQL rollups via `scio_query_local`.
4. Export deliverables:
   - Power BI star schema: `scio_bi_export` (`operation: "export_powerbi"`)
   - Interactive Web Bundle: `scio_bi_export` (`operation: "export_web_bundle"`)
   - Formatted report: `scio_report`

---

## 3. Structural Rebar Detailing & QA Audit
1. Inspect concrete hosts and existing rebar with `scio_query_structure` and `scio_rebar_inspect` (supports batched `host_ids`).
2. Verify bar types (`scio_rebar_bar_types`) and cover types (`scio_rebar_cover`).
3. Rehearse rebar placement with `scio_rebar_column` or `scio_rebar_beam` using `dry_run: true`.
4. After user approval, commit with `dry_run: false`.
5. Run `scio_rebar_audit` to verify zero orphans, zero out-of-host sets, no duplicates, and steel ratio (`kg/m3`) within expected bounds.

---

## 4. AutoCAD / Civil 3D Inspection & CAD-to-BIM
1. Pin the AutoCAD/Civil 3D session with `scio_target`.
2. Inspect layers, texts, tables, and geometry using `scio_cad_texts` and `scio_cad_entities` (supports 64-bit UTM coordinates, `origin_mm`, `bbox_mm`, `units_override: "m"|"mm"|"cm"`, `ACAD_TABLE`, `LINE`/`LWPOLYLINE`, and `HATCH`).
3. For Revit-linked DWGs, use `scio_cad_inspect` and `scio_capture_view` for visual QA.
4. For comparing CAD revisions or CAD vs Revit model, use `scio_cad_diff`, `scio_cad_revit_diff`, or `scio_cad_match_to_model`.
5. For authorized non-interactive AutoLISP functions registered with `(vl-acad-defun)`, check `scio_audit_access` (`lisp_authorized: true`), then test `scio_cad_run_lisp` with `dry_run: true` first.

---

## 5. Navisworks 4D TimeLiner, Clash Detective & MS Project Sync
1. Pin Navisworks with `scio_target` and inspect `scio_navis_context`.
2. **Search Sets:** Prefer dynamic Search Sets (`scio_navis_sets`) over static Selection Sets so model updates stay synchronized.
3. **MS Project ↔ TimeLiner:**
   - Read `.mpp` or MSPDI `.xml` with `scio_msp_read`; export/ingest to SQLite with `scio_msp_export`.
   - Manage TimeLiner Data Sources and Field Selector mappings via `scio_navis_timeliner_datasource`.
   - Create/update/attach TimeLiner tasks via `scio_navis_timeliner` (`dry_run` supported for `auto_map`).
   - Evaluate 4D progress at any date with `scio_navis_timeliner_simulate` (`inspect_date`, `apply_date`, `select_by_date`, `reset_view`).
4. **Clash Detective:** Use `scio_navis_clashes` to create/run tests (including 4D `simulation_type: "timeliner"`), triage statuses/assignees, focus results, and capture PNG evidence (`capture_image`).

---

## 6. Multi-Host & IPC Troubleshooting (v1.7.7+)
- **`target_not_allowed` / `pinned_target_gone`:** Call `scio_target` to inspect available sessions and active policies (`allowed_years`, `deny_pids`, `lock_year`). Never assume Sutra auto-switches versions.
- **`host_busy`:** The host is executing another interactive request (single-flight rule). Check `scio_health` (`busy`, `current`, `queue_length`, `modal_dialog`) or wait before retrying.
- **`blocked_by_dialog`:** A Revit modal dialog is open on screen. Tell the user the exact dialog message reported by Sutra so they can dismiss it (note: `scio_open_document` only auto-answers detach/central dialogs when `detach: true`).
- **Stuck or long-running operation:** Use `scio_cancel` to propagate cancellation over the `-ctl` control pipe, or submit heavy read-only tasks via `scio_submit_job` + `scio_job_status`.
- **Audit trail:** Inspect executed mutations and `result_code` history with `scio_audit_log`.
