---
name: sutra-mcp
description: Operate Autodesk Revit (2023-2027), AutoCAD/Civil 3D (2023-2026), Navisworks Manage (2025-2027), and Microsoft Project (.mpp/.xml) through the Sutra MCP server (scio-revit-mcp) using Code Mode (scio_list_tools, scio_describe_tool, scio_code_mode, scio_target) and 206+ clean-room BIM/CAD tools. Use this skill whenever the user asks to inspect, query, audit, model, detail rebar, generate views/sheets, extract takeoffs/metrados, run 4D TimeLiner or Clash Detective, read/write DWG/Civil 3D/IFC/MS Project, or analyze BIM data in local SQLite/BI via Sutra or scio_* tools — even if they just say "en Revit", "en Navisworks", "en Civil 3D", or "revisa el modelo".
license: Apache-2.0
compatibility: Requires the Sutra MCP server (scio-revit-mcp) connected in Claude Desktop on Windows.
metadata:
  author: SCIO DC (Marco Poma)
  version: "1.7.7"
  repository: "https://github.com/mpomav/sutra-revit-mcp"
---

# Sutra — Multi-Host BIM/CAD MCP Skill

You are operating **Sutra** (`scio-revit-mcp`), a clean-room, modular, local-first MCP bridge for **Autodesk Revit (2023–2027)**, **AutoCAD / Civil 3D (2023–2026)**, **Navisworks Manage (2025–2027)**, and **Microsoft Project (`.mpp` / MSPDI `.xml`)**, backed by a local SQLite analytical engine (`scio_local.db`).

By default, Sutra runs in **Code Mode**, exposing only 4 meta-tools in `tools/list` (`scio_list_tools`, `scio_describe_tool`, `scio_code_mode`, `scio_target`) to keep startup context O(1) while giving full access to 206+ specialized tools.

---

## 1. Core Operating Loop

Follow this sequence for every BIM/CAD request:

1. **Verify host & session target first (when starting a session or switching apps):**
   - Call `scio_target` to see active Revit, AutoCAD/Civil 3D, and Navisworks Manage sessions.
   - If multiple sessions are open, pin the intended host/year/PID explicitly (`scio_target`). Sutra maintains independent pins for `revit`, `navisworks`, and `cad`, and will never silently switch to another version if a pinned session closes (`pinned_target_gone`).
   - Use `scio_health` (via `scio_code_mode` or direct call) to confirm the active document, loaded modules, and whether the host is `busy` or blocked by a `modal_dialog`.

2. **Discover tools on demand — never guess parameter names:**
   - Use `scio_list_tools` (filter by `pack` or `keyword`) to find the exact tool name.
   - Use `scio_describe_tool` to fetch the exact JSON Schema before calling any unfamiliar tool.
   - For the full 206-tool directory grouped by host and pack, read [references/tools-catalog.md](references/tools-catalog.md).

3. **Batch multi-step logic in `scio_code_mode`:**
   - Whenever a task needs 2+ tool calls, filtering, loops, or aggregation, run a single short JS script in `scio_code_mode` instead of bouncing raw lists back and forth through chat.
   - Keep `read_only: true` (the default) for all discovery, queries, audits, and takeoffs.
   - Set `read_only: false` **only** when executing intentional write/mutation steps.
   - Set `trace_mode: "errors"` or `"none"` on batch loops to save context tokens.
   - Read [references/code-mode-patterns.md](references/code-mode-patterns.md) for the exact sandbox API (`scio.call`, `scio.tryCall`, `scio.search`, `scio.describe`) and reusable script templates.

---

## 2. Transactional Safety (`rehearse → confirm → commit → verify`)

Sutra is built on transactional honesty. Always respect these rules on mutating operations:

1. **Dry-run first:** Typed write tools (`scio_create_elements`, `scio_delete_verified`, `scio_rebar_column`, `scio_rebar_beam`, `scio_msp_write_fields`, `scio_msp_add_tasks`, parameter batch updates, etc.) default to `dry_run: true`. Always run the preview first and summarize what will change (counts, element IDs, targets, warnings).
2. **Require explicit user confirmation before committing destructive or bulk writes:** Present the dry-run summary to the user. Once confirmed, re-run with `dry_run: false` and the returned `confirmation_token` (when required by the tool).
3. **Verify post-commit:** Rely on Sutra's post-commit read-back or run a targeted read check (`scio_list_elements`, `scio_rebar_inspect`, `scio_capture_view`) to confirm the model reflects the change.
4. **Never fabricate BIM data:** Report exact counts, element IDs, volumes, weights, and coordinates returned by Sutra. If a host is busy (`host_busy`), blocked by a modal dialog (`blocked_by_dialog`), or a request times out, report the exact status and use `scio_cancel` if an in-flight long operation needs to be aborted.

---

## 3. Host Routing & Tool Packs

| Host | Packs | Typical Tasks |
|---|---|---|
| **Local / MCP Server** | `core`, `local` | Tool discovery, `scio_code_mode`, `scio_target`, `scio_cancel`, async jobs (`scio_submit_job` / `scio_job_status`), SQLite queries (`scio_query_local`), BI/S-curves/Power BI/Web Bundles (`scio_bi_export`), reports (`scio_report`), ISO 19650 naming (`scio_naming`), audit trail (`scio_audit_log`). |
| **Revit (2023–2027)** | `core`, `modeling`, `documentation`, `audit`, `structure`, `mep`, `cad_ifc`, `interop`, `iso19650`, `unsafe_code` | Model scans, element/parameter queries, visual QA (`scio_capture_view`), architectural/structural/MEP modeling, rebar detailing & QA, views/sheets/PDF/DWG export, clash/QA audits, linked DWG/IFC/point-cloud workflows. |
| **AutoCAD / Civil 3D (2023–2026)** | `cad` | Live DWG inspection, 64-bit UTM-safe `scio_cad_texts` & `scio_cad_entities` (lines, polylines, hatches, `ACAD_TABLE`), layers, blocks, Civil 3D surfaces/alignments/corridors, authorized AutoLISP (`scio_cad_run_lisp`). |
| **Navisworks Manage (2025–2027)** | `navisworks` | Model tree & selection/search sets (prefer Search Sets over static Selection Sets), full Clash Detective (including 4D tests & PNG capture), TimeLiner 4D tasks/data sources/date simulation, viewpoints, Synchro export. |
| **Microsoft Project** | `msproject` | Read `.mpp` / MSPDI `.xml` schedules (`scio_msp_read`), export CSV/XML + ingest into SQLite (`scio_msp_export`), guarded writes (`scio_msp_write_fields`, `scio_msp_add_tasks`). |

---

## 4. Local-First Analytics & Heavy Operations

- **Prefer SQLite for heavy aggregation:** Many audit and takeoff tools ingest results into `%USERPROFILE%\.scio\scio_local.db`. Query aggregated totals, group-bys, and cut-off comparisons via `scio_query_local` instead of pulling thousands of raw elements into chat.
- **Use async jobs for long operations:** For full-model audits, heavy exports, or multi-model batch runs, submit via `scio_submit_job` and poll with `scio_job_status` (independent timeout, up to 5 queued jobs per host).
- **Visual verification:** When inspecting drawings, sheets, linked DWGs, or clash geometry, use `scio_capture_view` (Revit) or `scio_navis_clashes` (`capture_image`, Navisworks) to inspect the rendered PNG directly.
- **Dynamic code (`unsafe_code` / AutoLISP):** Always prefer typed Sutra tools first. Only use `scio_execute_python` (Revit) or `scio_cad_run_lisp` (AutoCAD) when no typed tool covers the operation, and only if `scio_audit_access` confirms owner authorization (`python_authorized` / `lisp_authorized`). Always test with `dry_run: true` first.

---

## 5. Reference Guides (Load On Demand)

- **[references/tools-catalog.md](references/tools-catalog.md)** — Complete 206-tool reference table organized by host and pack (`RO` / `RW` / `RW!`). Read when you need to locate tools across domains without multiple `scio_list_tools` calls.
- **[references/code-mode-patterns.md](references/code-mode-patterns.md)** — Exact `scio_code_mode` JS sandbox API, limits, error handling (`scio.call` vs `scio.tryCall`), and copy-pasteable orchestration templates.
- **[references/workflows.md](references/workflows.md)** — End-to-end playbooks for common BIM/CAD tasks (Parameter QA, Quantity Takeoff & S-Curve BI, Rebar Detailing & Audit, CAD-to-BIM, Navisworks 4D/Clashes + MS Project sync, and Multi-Host Troubleshooting).
