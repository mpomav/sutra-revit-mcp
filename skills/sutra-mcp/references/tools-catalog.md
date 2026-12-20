# Sutra — Catálogo Completo de Herramientas MCP

> Inventario generado directamente desde el código fuente de **Sutra — Revit MCP** (`206` herramientas únicas registradas al `2026-12-13`).

## Resumen por host

| Host / Motor | Herramientas | Solo lectura | Escritura / Acción |
|---|---:|---:|---:|
| **Local / MCP Server** | 25 | 11 | 14 |
| **Revit** | 146 | 60 | 86 |
| **AutoCAD / Civil 3D** | 20 | 7 | 13 |
| **Navisworks** | 11 | 4 | 7 |
| **Microsoft Project** | 4 | 1 | 3 |
| **Total** | **206** | **83** | **123** |

Leyenda de modo: `RO` = Solo lectura · `RW` = Escritura / modificación (con `dry_run` y confirmación en operaciones de escritura tipadas) · `RW!` = Escritura marcada como destructiva.

---

## Local / MCP Server (25)

### Core, Descubrimiento y Navegación (`core` · 10)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_audit_access` | `RO` | Inspect active permission profile, tool packs, schema mode, mock mode, Python authorization, and telemetry state. |
| `scio_call_tool` | `RW` | Dispatch any permitted SCIO tool through the unified facade. |
| `scio_code_mode` | `RW!` | Execute a short sandboxed JS script locally inside Scio.Server to orchestrate multiple SCIO tools |
| `scio_describe_tool` | `RO` | Fetch the full JSON Schema for a specific SCIO tool by name. |
| `scio_job_status` | `RO` | Poll status/result of an asynchronous job submitted via scio_submit_job (or list recent jobs). |
| `scio_list_tools` | `RO` | Discover available SCIO Revit MCP v4 tools filtered by pack or keyword. |
| `scio_request_python_access` | `RW` | Check Python execution authorization status or log an owner-approval request (never self-approves). |
| `scio_submit_job` | `RW` | Submit a long-running tool call asynchronously and receive a job_id to poll with scio_job_status. |
| `scio_suggest_workflow` | `RO` | Recommend Sutra v1.0.0 tools and workflow steps for a natural-language BIM goal (ES/EN). |
| `scio_target` | `RO` | List active Revit, AutoCAD/Civil 3D, and Navisworks Manage sessions or pin a specific host, Revit year, or PID for subsequent tool calls. |

### Local-First (SQLite, BI, Reportes, Telemetría y Gobernanza) (`local` · 15)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_audit_log` | `RO` | Query, summarize, or export the user-attributable SQLite audit trail of mutating BIM operations (operation: query, summary, export) with SHA-256 integrity hashes. |
| `scio_batch_audit` | `RW` | Cross-model audit comparing multiple local SQLite runs across projects/disciplines. |
| `scio_batch_queue` | `RW` | Fault-tolerant unattended multi-model batch orchestrator (operation: plan, run, status) for read-only audits/takeoffs across Revit models. |
| `scio_bi_export` | `RW` | Local-first BI star-schema, cut-off history, Power BI & Web Bundle engine over scio_local.db: tag_cutoff, list_cutoffs, scurve, export_powerbi, and export_web_bundle. |
| `scio_distill` | `RO` | Distill repeated MCP sessions into zero-LLM pyRevit buttons and inspect tool usage/polish insights (sessions, insights, plan, generate_pyrevit). |
| `scio_naming` | `RW` | Configurable N-field nomenclature engine (host-agnostic: Civil 3D, AutoCAD, Revit, or local folders). Supports ISO 19650 7-field, 9-field extended, 10-field linear infrastructure, or arbitrary custom schemas saved in %USERPROFILE%\\.scio\\naming-schemas.json: generate, validate (name/names/folder_path), parse, list_schemas, get_schema, save_schema, delete_schema. |
| `scio_plan_from_image` | `RO` | Host-resident read-only raster-to-vector planner (Otsu + Zhang-Suen thinning + Douglas-Peucker) with explicit scale calibration producing segments for scio_create_detail_lines or wall candidates for scio_create_elements. |
| `scio_progress_takeoff` | `RW` | Compare baseline vs current quantity takeoff runs in local SQLite and compute volumetric/area/count deltas. |
| `scio_promote_script` | `RW` | Governed script promotion ladder (list, show, propose, review, approve, activate, deactivate, source, resolve, invocation, export_pyrevit). |
| `scio_query_local` | `RO` | Query local SQLite runs ingested from Revit (list_runs, sql, aggregate, get_ids) with zero Revit UI-thread cost. |
| `scio_repair_memory` | `RW` | Local redacted failure-and-remedy memory (list, advice, observe, remedy, quarantine, release). |
| `scio_report` | `RW` | Generate executive HTML or Markdown reports from local SCIO SQLite runs. |
| `scio_run_procedure` | `RW` | Stateful guided BIM procedure & QA harness runner (start, advance, decide, record, reconcile, export_dossier, status, abandon) with optional enforce_gates checkpoints. |
| `scio_standards` | `RO` | List, read, or validate local BIM standard / BEP profiles (Firm Brain) from ~/.scio/standards or .sutra/standards (operation: list, read, validate). |
| `scio_telemetry` | `RW` | Strictly opt-in anonymous usage telemetry (OFF by default) with automatic periodic/shutdown sending plus local usage insights: status, preview, insights, auto_flush, flush (refused when OFF), or clear. |

---

## Revit (146)

### audit (`audit` · 13)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_audit_model` | `RO` | Run a comprehensive BIM health audit (warnings, orphan groups, unplaced rooms, unloaded links, CAD imports) with 0-100 health score. |
| `scio_audit_parameters` | `RO` | Check required parameter completeness across model elements of a category (or entire model). |
| `scio_audit_support` | `RO` | Audit gravity and structural support: floating elements without support below, unsupported structural beam ends, and placed rooms without floor slabs. |
| `scio_audit_warnings` | `RO` | Group and rank all Revit model warnings with affected element IDs. |
| `scio_change_survey` | `RO` | Capture a lightweight local model fingerprint snapshot or diff the live model against the last snapshot. |
| `scio_check_clearances` | `RO` | Check minimum vertical headroom clearance (in mm) of elements in a category above their associated level. |
| `scio_clash_detect` | `RO` | Detect 3D geometric intersections between two model categories using Revit's ElementIntersectsElementFilter. |
| `scio_code_check` | `RO` | Read-only building code readiness checks: headroom, evacuation travel_distance, energy_readiness, or combined check. |
| `scio_coordination_issues` | `RO` | Export structured BCF-ready coordination issues JSON from element IDs with 3D centroids and active view metadata. |
| `scio_manage_links` | `RW` | List all Revit/CAD links with load status, or reload/unload a RevitLinkType. |
| `scio_material_takeoff` | `RO` | Compute per-material metric takeoff (area m2, volume m3, element count) from compound layers and optional paint faces, with optional organisation-neutral unit_rates costing and CSV/JSON export. |
| `scio_purge_unused` | `RW!` | List or purge unused elements/types in the model (dry_run=true by default; uses native GetUnusedElements on Revit 2024+). |
| `scio_quantity_takeoff` | `RO` | Compute metric quantity takeoff (count, volume m3, area m2, length m) grouped by category, family, type, and level. |

### CAD (DWG/DXF) e Interoperabilidad IFC (`cad_ifc` · 11)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_cad_inspect` | `RO` | Inspect linked or imported CAD instances (DWG/DXF): list layers, host level, total transform in mm, line counts per layer, bounding boxes, optional nested CAD block inserts ([x_mm,y_mm,rot_deg]), and optional [x1,y1,x2,y2] mm geometry for a layer. |
| `scio_cad_link` | `RW` | Link a DWG/DXF file into the active Revit view with specified import unit. |
| `scio_cad_to_grids` | `RW` | Convert lines from a specified CAD ImportInstance layer into Revit Grids with dry-run preview. |
| `scio_cad_to_walls` | `RW` | Convert lines/polylines from a specified CAD ImportInstance layer into Revit Walls (centerline or double_line parallel-face pairing) with Basic wall default, optional type_id/thickness_map, and dry-run preview. |
| `scio_deliver_ifc` | `RW` | Export the active Revit model to IFC (IFC2x3 or IFC4) with room/IfcSpace and Revit property-set (Comments/Mark) options, and verify file size, SHA-256, and IfcSpace/IfcPropertySet counts. |
| `scio_export_mesh` | `RO` | Export lightweight 3D triangulated meshes for web viewers as binary glTF 2.0 (.glb) or geometry_json via Revit CustomExporter with scope filters and SHA-256 verification. |
| `scio_georeference` | `RO` | Inspect Project Base Point, Survey Point (both internal and shared E/N/Elev coordinates), Shared Site ProjectPosition (N/S, E/W, Elevation, True North angle + sign convention), and SiteLocation. |
| `scio_ids_check` | `RO` | Validate model elements against declarative IDS-style requirements ({ category, required_parameters, regex? }). |
| `scio_ifc_audit` | `RO` | Audit an .ifc STEP file on disk: schema header, spatial hierarchy, and entity counts. |
| `scio_manage_images` | `RW` | Manage raster images (PNG, JPG, BMP, TIFF) in Revit views: list, import, transform, reload, or delete with dry_run=true default and post-commit verification. |
| `scio_scan_to_bim` | `RO` | Read-only Scan-to-BIM extraction on linked .rcp/.rcs point clouds: inspect_clouds, detect_levels (Z-histogram -> levels), slice_plan (horizontal Z-band -> 2D wall centerlines), and fit_primitive (3D box -> plane, column, or cylinder with USIBD LOA). |

### Core, Descubrimiento y Navegación (`core` · 27)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `get_document_info` | `RO` | Read metadata, project info, levels, phases, worksharing state, and category summary of the active Revit document. |
| `scio_api_help` | `RO` | Reflect the live loaded RevitAPI.dll for the running Revit year (describe type or check_signature) plus optional offline CHM-converted Markdown docs. |
| `scio_bind_shared_param` | `RW` | Bind a shared parameter definition from a Revit shared parameters file to one or more categories. |
| `scio_capture_view` | `RO` | Export a PNG image of the active view or a named/ID view and return it inline to the AI chat for visual QA and reading DWG/sheet text. |
| `scio_copy_between_documents` | `RW` | Copy elements (types, views, or instances) from another open Revit document into the active document. |
| `scio_delete_verified` | `RW!` | Delete elements by ID with dry-run cascade preview (default true) and post-commit deletion verification. |
| `scio_document_session` | `RW` | List all open Revit documents, or close a non-active document cleanly. |
| `scio_execute_plan` | `RW` | Execute a structured multi-step parameter/delete plan (inline or loaded by plan_id from LocalPlanStore) with dry-run support. |
| `scio_file_info` | `RO` | Inspect BasicFileInfo of a Revit .rvt/.rfa file on disk without opening it. |
| `scio_health` | `RO` | Check SCIO Revit MCP v4 bridge health, active document, loaded modules, and contract hash. |
| `scio_list_elements` | `RO` | List model elements filtered by category, level, family, type, active view, or parameter value. |
| `scio_manage_parameters` | `RO` | Inspect instance and type parameters of specific elements, or filter by parameter names. |
| `scio_measure_geometry` | `RO` | Read-only geometry inspection: 'distance' (3D/XY/Z clear distance in mm), 'relations' (host, inserts, joins, intersections), or 'family_internals' (types & formulas). |
| `scio_model_diff` | `RO` | Compare the active Revit model against a previously saved scio_model_scan JSON snapshot. |
| `scio_model_scan` | `RO` | Scan the active Revit model for category counts, levels, links, warnings, and optionally persist a snapshot JSON. |
| `scio_navigate` | `RW` | Activate a Revit view by ID/name and/or zoom the UI to specific element IDs. |
| `scio_open_document` | `RW` | Open a Revit .rvt or .rfa file either in the active UI or in background mode. |
| `scio_query_classification` | `RO` | Audit classification parameter coverage (Assembly Code, Keynote, OmniClass, or custom parameter) across model elements. |
| `scio_query_model` | `RO` | Query structured model entities: levels, grids, views, sheets, rooms, families, types, links, or warnings. |
| `scio_query_relations` | `RO` | Build a topological relationship graph for target elements: host, hosted dependents, joined geometry, MEP connections, level, and group. |
| `scio_relinquish_all` | `RW` | Relinquish all checked-out worksets and borrowed elements in a workshared Revit document. |
| `scio_save_document` | `RW` | Save the active Revit document, or SaveAs to a new path. |
| `scio_selection_exchange` | `RW` | Read the user's current Revit selection or set a new selection by element IDs. |
| `scio_template_kit` | `RO` | Read companion template-kit.json conventions plus live model catalogs (types, levels, view templates, parameters) so agents choose real template types. |
| `scio_undo` | `RW` | Post Revit's built-in Undo command to revert the last committed transaction. |
| `scio_verify_changes` | `RO` | Re-read specific element IDs to verify existence, deletion, or expected parameter values. |
| `scio_write_params_verified` | `RW` | Write parameters on one or more elements with dry-run preview (default true) and post-commit re-read verification. |

### documentation (`documentation` · 28)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_color_elements` | `RW` | Color-code elements in a view by parameter value, Category, or Type for visual QA, or clear colors. |
| `scio_create_detail_lines` | `RW` | Create 2D detail lines in the active view from [start_mm, end_mm] segments. |
| `scio_create_dimensions` | `RW` | Create a linear dimension string across grids or parallel walls in the active view. |
| `scio_create_filled_regions` | `RW` | Create a 2D FilledRegion in the active view from a closed polygon of [x, y] mm points. |
| `scio_create_schedule` | `RW` | Create a new ViewSchedule (element or material_takeoff) for a category with fields and optional grouping. |
| `scio_create_text_notes` | `RW` | Create a TextNote at an [x, y] mm point in the active view. |
| `scio_create_views` | `RW` | Create Revit views (floor_plan, ceiling_plan, 3d, drafting, section) with dry-run preview. |
| `scio_edit_dimensions` | `RW` | Edit text fields (prefix, suffix, above, below, value_override) on existing dimensions with dry-run preview. |
| `scio_export_pdf_dwg` | `RO` | Export selected Revit views or sheets to PDF or DWG files. |
| `scio_manage_callouts` | `RW` | Create a rectangular callout view on a parent plan/section view using [min_mm, max_mm]. |
| `scio_manage_keynote_legends` | `RO` | List legend views and keynote schedules in the document. |
| `scio_manage_schedules` | `RO` | List ViewSchedules, read schedule rows as structured JSON, or export a schedule to CSV. |
| `scio_manage_scope_boxes` | `RW` | List Scope Boxes in the model or assign a Scope Box to target views. |
| `scio_manage_sheets` | `RW` | Create sheets with titleblock, rename/renumber sheets, or place a view onto a sheet at mm coordinates. |
| `scio_manage_tags` | `RW` | Audit untagged elements in the active view or place IndependentTags on specified elements. |
| `scio_manage_views` | `RW` | Duplicate, rename, set scale, or set detail level on one or more views with dry-run support. |
| `scio_plan_annotations` | `RO` | Read-only annotation planner: detects untagged elements, grid chains, level chains, and wall openings to dimension before writing. |
| `scio_plan_views` | `RO` | Read-only deliverable view planner: room_views, element_views (isometric_by_host, beam_sections, grid_elevations_sheets), unplaced_views, and deliverable_set readiness. |
| `scio_planimetry_ops` | `RW` | Planimetry finishing operations: move_viewport, resolve_overlaps, replace_text, stagger_grid_bubbles, sync_sheet_references. |
| `scio_planimetry_pack` | `RO` | Audit sheet index completeness: empty sheets, unplaced views, and scale consistency across the drawing set. |
| `scio_query_detail_2d` | `RO` | Inventory 2D drafting resources (line styles, filled region types, text note types) or 2D elements in a view. |
| `scio_query_dimensions` | `RO` | Inspect existing dimensions in a view: values (mm), segments, overrides, and referenced element IDs. |
| `scio_revision_clouds` | `RW` | List RevisionClouds or create a rectangular RevisionCloud in mm on the active view/sheet. |
| `scio_sheet_layout` | `RW` | Inspect viewport boxes on a sheet or move a viewport's box center in mm. |
| `scio_view_crop` | `RW` | Read or modify view crop box, annotation crop offsets, crop flags, or 3D section box (with dry-run preview). |
| `scio_view_filters` | `RW` | List ParameterFilterElements, or add/remove/toggle a filter on a target view. |
| `scio_view_templates` | `RW` | List view templates, assign a view template to views, or create a view template from an existing view. |
| `scio_view_visibility` | `RW` | Inspect or modify view visibility, element graphic overrides, view scale, override report, or copy view graphics. |

### interop (`interop` · 12)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_acc_upload_status` | `RO` | Inspect active Revit document cloud/worksharing status (IsModelInCloud, IsWorkshared, IsModified). |
| `scio_apply_corrections` | `RW` | Apply verified parameter corrections from a scio.exchange/0 correction plan (dry_run=true by default). |
| `scio_budget_compare` | `RW` | Compare baseline vs current budget items or export a FIEBDC-3 (.bc3) budget file from items or live model takeoff. |
| `scio_budget_takeoff` | `RO` | Estimate project cost by crossing model category/type quantities (m3, m2, count) against a unit-rate map. |
| `scio_cde_cloud` | `RW` | Local-first CDE/ACC project & issue workspace tracker (list_projects, list_states, inspect, versions, issues_list, issue_create, issue_update). |
| `scio_cobie_export` | `RO` | Export baseline COBie CSV tables (Facility, Floor, Space, Type) from the active Revit model. |
| `scio_export_excel_csv` | `RO` | Export model elements and specified parameters to an Excel-compatible UTF-8 BOM CSV file. |
| `scio_import_csv_params` | `RW` | Import parameter updates from a CSV file (first column ElementId, remaining columns parameter names) with dry-run verification. |
| `scio_link_schedule` | `RW` | 4D schedule linking: match tasks to elements by parameter, write 4D dates to elements, or color active view by status_view. |
| `scio_manage_classification_table` | `RW` | Configure, reload, or diagnose external classification tables (Omniclass/Uniclass/GuBIMclass) and model classification coverage. |
| `scio_nwc_fbx_export` | `RO` | Export the active 3D view (or document) to Navisworks (.nwc) or FBX (.fbx). |
| `scio_powerbi_export` | `RO` | Export normalized relational CSV tables (elements, levels, manifest) ready for Power BI ingestion. |

### iso19650 (`iso19650` · 6)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_cde_status` | `RO` | Audit a local CDE directory tree across WIP, Shared, Published, and Archived folders and check filename compliance against ISO 19650 (7-field) or any configurable naming schema. |
| `scio_check_iso_naming` | `RO` | Validate active document title against ISO 19650 (7-field), infra_10 (10-field), or any configurable N-field naming schema or regex. |
| `scio_deliver_package` | `RW` | Seal a delivery folder by generating delivery-manifest.json with SHA-256 hashes of every deliverable file. |
| `scio_exchange` | `RW` | Emit or verify a scio.exchange/0 cross-app handoff manifest bound to the active Revit document. |
| `scio_information_container` | `RW` | Generate configurable container ID (ISO 19650 7-field by default, 10-field infra_10, or custom N-field schema), seal a file with SHA-256, or promote between WIP/Shared/Published/Archived. |
| `scio_project_context` | `RW` | Read or update ISO 19650 project-context.json (project code, originator, EIR, BEP, CDE folders, classification, naming). |

### Instalaciones MEP (`mep` · 7)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_mep_connectors` | `RO` | Audit open (unconnected) MEP connectors across pipes, ducts, cable trays, and conduits. |
| `scio_mep_create_conduit_tray` | `RW` | Create a CableTray or Conduit run between two 3D mm points on a level. |
| `scio_mep_create_duct` | `RW` | Create a Duct between two 3D mm points on a level with specified width/height or diameter (mm). |
| `scio_mep_create_pipe` | `RW` | Create a Pipe between two 3D mm points on a level with specified diameter (mm), system type, and pipe type. |
| `scio_mep_electrical` | `RO` | Audit electrical circuits (panel, circuit number, apparent load, unassigned circuits). |
| `scio_mep_slope_check` | `RO` | Audit pipe slopes (%) against target minimum/maximum slope bounds. |
| `scio_mep_systems` | `RO` | List MEP systems (Piping, Mechanical/HVAC, Electrical) with element counts and classifications. |

### Modelado Arquitectónico y Configuración (`modeling` · 32)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_catalog_lookup` | `RO` | Search loaded ElementTypes and FamilySymbols in the active document by category, family, or keyword, with optional local footprint and placement_type inspection. |
| `scio_copy_slab_elevations` | `RW` | Copy SlabShapeEditor vertex elevations from a source Floor to target Floor(s) by nearest XY match. |
| `scio_create_elements` | `RW` | Create Revit elements (wall, floor, level, grid, family_instance, room) in mm coordinates with dry-run preview and post-commit verification. |
| `scio_create_family` | `RW` | Load a .rfa family into the active project, or duplicate an existing ElementType with updated type parameters. |
| `scio_create_railing` | `RW` | Create a Railing along a 2D/3D polyline in mm on a specified level. |
| `scio_family_apply` | `RW` | Inspect or modify types and parameters inside an open Revit Family Document (.rfa) using FamilyManager. |
| `scio_framing` | `RW` | Create structural beams or braces between 3D mm points on a level with dry-run support. |
| `scio_join_geometry` | `RW` | Join, unjoin, or switch join order between element pairs with dry_run=true default and post-commit verification. |
| `scio_manage_assemblies_parts` | `RW` | List or create Assemblies, or convert eligible elements into Revit Parts. |
| `scio_manage_curtain` | `RW` | Inspect curtain wall grid/panels/mullions or add a curtain grid line at a 3D point (mm). |
| `scio_manage_groups` | `RW` | List model/detail groups, create a group from element IDs, or ungroup existing group instances. |
| `scio_manage_materials` | `RW` | List, create, update (rename/description/cost/keynote/mark/color), or assign Revit Materials with dry-run verification. |
| `scio_manage_phases` | `RW` | List project phases or assign Phase Created / Phase Demolished to elements with dry-run support. |
| `scio_manage_revisions` | `RW` | List project revisions or create a new Revision with description, date, and issued_by. |
| `scio_manage_styles` | `RW` | List line styles and fill patterns, or create a new line subcategory style with weight and RGB color. |
| `scio_manage_system_types` | `RW` | List, inspect, duplicate, or edit CompoundStructure layers (set_layers) of Revit system types (wall, floor, roof, ceiling, pipe, duct). |
| `scio_manage_units` | `RW` | Inspect project display units (length, area, volume, angle) or set length display unit (mm, cm, m, ft). |
| `scio_manage_worksets` | `RW` | List user worksets, create a new workset, or assign elements to a workset in a workshared model. |
| `scio_rectangularize_walls` | `RW` | Snap nearly-orthogonal walls within max_angle_deg of 0/90 degrees to exact orthogonal alignment. |
| `scio_regroup_by_param` | `RW` | Group elements into Revit Model Groups by parameter value, or ungroup and stamp a traceability mark. |
| `scio_room_boundaries` | `RO` | Inspect room boundary loops (mm), perimeter (m), area (m2), and bounding element IDs. |
| `scio_room_finishes` | `RW` | Generate finish floors or baseboards along placed Room finish boundaries (with dry-run preview). |
| `scio_set_keynote` | `RW` | Batch-assign Keynote or Assembly Code on elements or ElementTypes with dry-run and post-commit verification. |
| `scio_slab_shape` | `RW` | Inspect, add elevation vertices, or reset a Floor/Roof SlabShapeEditor in mm. |
| `scio_split_by_level` | `RW!` | Split multi-story walls and columns at every intermediate Level they span, with dry_run=true default and post-commit verification. |
| `scio_split_floor_loops` | `RW` | Split a multi-loop Floor element into separate Floor elements (one per closed loop) with dry-run preview. |
| `scio_split_multilayer_slabs` | `RW` | Inspect or split compound multilayer floors/slabs into stacked single-layer floors (with dry-run preview). |
| `scio_split_multilayer_walls` | `RW` | Inspect or split compound multilayer walls into independent single-layer walls per compound layer (with dry-run preview). |
| `scio_toposolid_ops` | `RW` | Inspect Toposolid elements or grade Toposolid vertices around Floor perimeters (Revit 2024+). |
| `scio_transform_elements` | `RW` | Move, rotate, copy, mirror, pin/unpin, or change type of elements in mm/degrees with dry-run support. |
| `scio_wall_finish` | `RW` | Create flush architectural wall finish layers ('finish_layer') or wall sweeps/reveals ('wall_sweep') with dry_run=true default. |
| `scio_wall_sweep` | `RW` | Read WallSweep/SlabEdge/Fascia/Gutter types or place a horizontal/vertical WallSweep on a wall. |

### Estructuras y Acero de Refuerzo (Rebar) (`structure` · 8)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_analytical_audit` | `RO` | Compare physical structural element counts against AnalyticalMember / AnalyticalPanel counts in the model. |
| `scio_plan_structure` | `RO` | Read-only structural planner: computes grid intersections for column placement and grid spans for beams. |
| `scio_query_structure` | `RO` | Summarize structural elements (columns, framing, foundations, structural walls/floors) with concrete volume (m3) and rebar weight (kg) ratio. |
| `scio_rebar_cover` | `RW` | List available RebarCoverTypes or assign a cover type to concrete host elements. |
| `scio_rebar_create` | `RW` | Create a straight or polyline Rebar set inside a concrete host element from 3D mm points. |
| `scio_rebar_inspect` | `RO` | Inspect Rebar sets in the model, for a single host_id, or batched across multiple host_ids in one pass (bar type, diameter mm, quantity, total length m, weight kg, optional per-host rollup). |
| `scio_structural_connections` | `RO` | List structural connection handlers and loaded structural connection types in the document. |
| `scio_structural_pdf_schedule` | `RO` | Parse structural reinforcement specifications (e.g. '4Ø5/8" + 2Ø1/2"', 'Ø3/8"@15cm', '30x60') from text or a text/CSV schedule file. |

### unsafe_code (`unsafe_code` · 2)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_execute_csharp` | `RW` | Compile in-memory with Roslyn and execute an authorized C# script inside Revit 2025+ (.NET 8/10) using a collectible AssemblyLoadContext. Disabled by default (requires UnsafeCode). |
| `scio_execute_python` | `RW` | Execute an authorized IronPython script inside the active Autodesk Revit session. Supports dry_run rollback, allowed_script_roots containment, and audit SHA-256 metadata. |

---

## AutoCAD / Civil 3D (20)

### AutoCAD / Civil 3D (Live Pipe) (`cad` · 20)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_c3d_export` | `RO` | Generate and export Civil 3D engineering data (cogo_csv, surfaces_csv, alignments_csv, profiles_csv, corridors_csv, pipe_network_csv, surface_grid_csv, landxml) into %USERPROFILE%\\.scio\\salidas\\ with automatic SQLite ingestion for scio_query_local. |
| `scio_c3d_inspect` | `RO` | Inspect live Civil 3D domain objects in the active DWG: summary, TIN/Grid surfaces, alignments, COGO points, pipe networks, and corridors. |
| `scio_c3d_property_sets` | `RW` | Read and write Civil 3D / AEC Property Sets (AecPropDataMgd): list_definitions, read (by handles or layer_filter), create_definition, attach, write (single or batch with auto_attach & type coercion), and detach. Write operations default to dry_run=true with confirmation_token, Transaction commit, and post-commit re-read. |
| `scio_c3d_station_offset` | `RO` | Civil 3D Alignment station & offset calculator (progresiva y desfase): point_to_station (from coordinates or entity handles to station, PK format, signed offset, L/R/CL side, projected point, bearing), station_to_point (from numeric or PK stations + offset to Easting/Northing), and sample_stations. |
| `scio_c3d_write` | `RW` | Transactional Civil 3D creation/editing (create_cogo_points, create_tin_surface, add_surface_data, create_alignment, edit_pipe_network) with dry_run=true default, confirmation_token, Transaction commit, and post-commit re-read. |
| `scio_cad_arch_plan` | `RW` | Parametric AutoCAD architectural floor-plan drafting: draw_grid (axes, bubbles, partial+total dimensions), draw_walls (double-line walls with optional hatch & dimensions), draw_openings (parametric doors with swing arc & windows with glazing/tags), and draw_room_tags (area calculation, level/finish tags, optional room schedule table). Defaults to dry_run=true with confirmation_token and post-commit verification. |
| `scio_cad_censo` | `RO` | In-process AutoCAD/Civil 3D entity census grouped by type, layer, block and space. Streams full CSV to %USERPROFILE%\\.scio\\salidas\\ for scio_query_local SQLite. |
| `scio_cad_civil_draft` | `RW` | Parametric AutoCAD / Civil 3D roads & civil engineering drafting: draw_road_section (typical cross-section with lanes, crossfall, shoulders, ditches/sidewalks, hatched pavement layers, CL & dimensions), draw_culvert_section (box_culvert or pipe_culvert with solado & dims), and draw_profile_grid (longitudinal profile grid with stationing, vertical exaggeration, EG and FG curves). Supports normative citations and defaults to dry_run=true with confirmation_token and post-commit Handle re-read. |
| `scio_cad_cleanup` | `RW!` | Audit and clean an AutoCAD/Civil 3D drawing: flatten to Z=0, PEDIT/join lines and arcs into polylines, sort entities by layer, detect/fix large blocks (explode/purge), and remove degenerate zero-length/empty entities. Defaults to dry_run=true with confirmation_token and post-commit verification. |
| `scio_cad_context` | `RO` | Live AutoCAD / Civil 3D drawing context: active DWG, units, coordinate system, space/layout, current layer, selection summary, XREFs, and Civil 3D status. |
| `scio_cad_criteria` | `RW` | Manage and query local Sutra design-criteria JSON packs (sutra.design_criteria.v1) exported from Gemini Notebook / books and loaded via the SUTRACRITERIA AutoCAD Ribbon button: list_packs, query (by discipline/category/tags/text with resolved book citations), get_assembly, validate_values (min/max compliance check), import_pack, and get_export_prompt. |
| `scio_cad_detail` | `RW` | Parametric AutoCAD construction-detail generator: wall_section (vertical multi-layer wall detail), layer_buildup (horizontal floor/roof/pavement assembly), and spec_legend (material hatch swatch legend). Automatically generates hatches, non-overlapping callouts, partial+total dimensions, titles, and normative/book citations. Defaults to dry_run=true with confirmation_token and post-commit verification. |
| `scio_cad_draft` | `RW` | Atomic AutoCAD / Civil 3D automatic drafting engine: setup_styles (layers, linetypes, lineweights, TextStyle, DimStyle), draw_batch (line, rectangle, polyline with bulge/width, circle, arc, hatch, mtext, callout, dim_linear, dim_aligned, dim_radial, insert_block with attributes, native table), or list_blocks. Mutations default to dry_run=true with confirmation_token and post-commit Handle re-read. |
| `scio_cad_entities` | `RO` | Compact high-density AutoCAD/Civil 3D reader for TEXT, MTEXT, INSERT (dynamic block effective name & attributes), HATCH (outer boundary polygon <= 100mm chord), LINE, LWPOLYLINE (segments [x1, y1, x2, y2, layer] with min_length_mm filter), and ACAD_TABLE (structured cells [row, col, text]). Uses 64-bit double mm rounded to 0.1 mm (UTM-safe), optional origin_mm relative shift (defaults to lower-left of bbox_mm when bbox_mm is set), include_extents, units_override, nested block traversal, spatial deduplication, bbox_mm filter, and offset/max_items pagination. |
| `scio_cad_mep` | `RW` | Parametric AutoCAD MEP automatic drafting: draw_pipe_run (cold/hot water, sanitary, storm, fire, gas with flow arrows, fittings, slopes & computed invert elevations), draw_duct_run (double-line HVAC supply/return/exhaust/fresh_air with centerlines & size labels), draw_electrical_layout (circuits with arcs/wire ticks, panels/luminaires/outlets/switches/detectors, and runged cable trays), and draw_mep_legend. Defaults to dry_run=true with confirmation_token and post-commit Handle re-read. |
| `scio_cad_point_cloud` | `RW` | AutoCAD / Civil 3D Scan-to-BIM point cloud (.rcp/.rcs) tool: inspect linked PointCloudEx entities, attach .rcp/.rcs to ModelSpace, apply/clear rectangular crop_box boundaries, or stylize (rgb, elevation, intensity, normal, classification, object_color). Mutations default to dry_run=true with confirmation_token and post-commit Handle re-read. |
| `scio_cad_run_lisp` | `RW!` | Synchronously invoke an authorized non-interactive AutoLISP function (registered via vl-acad-defun) inside the active AutoCAD / Civil 3D drawing using Application.Invoke(ResultBuffer) with DocumentLock. Requires lisp_authorized=true and lisp_path under allowed_lisp_roots in settings.json; optional allowed_lisp_functions whitelist. Rejects interactive c: commands, active AutoCAD commands (CMDACTIVE<>0), and free LISP expressions. Defaults to dry_run=true. |
| `scio_cad_struct` | `RW` | Parametric AutoCAD structural drafting: draw_column_section (concrete hatch, stirrups with 135-deg hook, longitudinal bars, dims & callouts), draw_beam_section (top/bottom bars, stirrups, optional slab flange), draw_footing_detail (plan + elevation section with solado, mat rebar, Df & dims), and draw_rebar_schedule (native AutoCAD table). Supports normative citations and defaults to dry_run=true with confirmation_token and post-commit Handle re-read. |
| `scio_cad_texts` | `RO` | Read DBText, format-stripped MText, and BlockReference attribute texts from AutoCAD/Civil 3D with 64-bit double coordinates in mm (rounded to 0.1 mm, UTM-safe). Defaults to compact [x_mm, y_mm, height_mm, text, layer] rows (with optional [x1, y1, x2, y2] extents when include_extents=true), optional origin_mm relative shift (defaults to lower-left of bbox_mm when bbox_mm is set), and units_override. |
| `scio_cad_write` | `RW!` | Transactional AutoCAD/Civil 3D write (ensure_layers, create_entities, or delete_entities) with dry_run=true default, confirmation_token, Transaction commit, and post-commit Handle re-read. |

---

## Navisworks (11)

### Navisworks Manage (Live Pipe) (`navisworks` · 11)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_navis_bbox` | `RO` | Compute 3D bounding boxes (min, max, center, size) and units for appended Navisworks models, current selection, or items matching name_filter. |
| `scio_navis_clashes` | `RW` | Inspect and manage Navisworks Clash Detective: summary, results, export_csv, capture_image (PNG to %USERPROFILE%\\.scio\\salidas\\), create_test (including 4D TimeLiner clash tests), delete_test, run_test, clear_results, update_result (status/assignee/approval/priority/description/comments), and focus_result (camera + select clashing items). |
| `scio_navis_context` | `RO` | Inspect live Autodesk Navisworks Manage session context: active NWD/NWF file, units, appended models, saved viewpoints count, selection sets count, current selection, Clash Detective test summary, and TimeLiner task/data-source counts. |
| `scio_navis_model_transform` | `RO` | Inspect each appended Navisworks model's 3D transform (translation, rotation in Euler/axis-angle/quaternion, scale, reflection, units, and up/north vectors). |
| `scio_navis_properties` | `RO` | Read Navisworks PropertyCategories and DataProperties from currently selected model items (or first matching items by name). |
| `scio_navis_search` | `RW` | Search Navisworks model items by display name, category/property value, and optional model_filter (scoped to specific appended NWCs/models), with hard timeout_ms and max_scanned guards so large federated models never hang the bridge. Pass cancel=true to abort an active search immediately out-of-band. Read-only when select_matches is false (default). |
| `scio_navis_selection_sets` | `RW` | Manage Navisworks Selection Sets, Search Sets, and Folders: list, inspect, select (with optional add_to_selection), create_folder, create_from_tree (resolves tree_paths directly without full-federated search; prefers Search Set by default via set_type='search_set' or explicit 'selection_set'), create_from_selection, create_search_set, edit_conditions, merge (OR-combine search sets), rename (set or folder), and delete (set or empty folder). Always prefer Search Sets over explicit Selection Sets whenever dynamic model updates matter. |
| `scio_navis_timeliner` | `RW` | Manage Autodesk Navisworks TimeLiner (4D) schedule: summary, list tasks, export_csv to %USERPROFILE%\\.scio\\salidas\\, create/update/delete tasks, attach one or multiple Selection/Search Sets (with append mode) or current selection, select task items in viewport, recalculate summary rollups/sort, create/update task types (including Simulation Start Appearance, Early, Late), and auto_map tasks to sets with dry_run. |
| `scio_navis_timeliner_datasource` | `RW` | Inspect and configure Navisworks TimeLiner Data Sources (e.g. MS Project .mpp / CSV): list data sources and Field Selector mappings, edit_path (fix broken .mpp paths), field_map (assign User 1..10, Task Type, Sync ID, dates, costs), synchronize, and rebuild (with dry_run). |
| `scio_navis_timeliner_simulate` | `RW` | Use Navisworks TimeLiner for 4D date evaluation and viewport simulation: inspect_date (read-only status/variance/cost at a date), apply_date (hide not-started items and highlight in-progress items in the viewport), select_by_date, and reset_view. |
| `scio_navis_viewpoints` | `RW` | List saved Navisworks viewpoints/folders or activate a saved viewpoint by name. |

---

## Microsoft Project (4)

### Microsoft Project (.mpp / MSPDI .xml) (`msproject` · 4)

| Herramienta | Modo | Descripción |
|---|:---:|---|
| `scio_msp_add_tasks` | `RW!` | Add new tasks (e.g. discipline variants [2]/[3]) into a Microsoft Project .mpp or MSPDI .xml file, optionally copying dates and outline level from an existing task (after_unique_id / copy_dates_from_unique_id). Enforces dry_run=true -> confirmation_token -> dry_run=false. |
| `scio_msp_export` | `RW` | Export a Microsoft Project (.mpp or .xml) schedule to CSV or MSPDI XML in %USERPROFILE%\\.scio\\salidas\\, with optional automatic ingestion into local SQLite (scio_query_local) for 4D/5D analysis and S-curves. |
| `scio_msp_read` | `RO` | Read tasks, WBS, outline hierarchy, dates, UniqueID (Sync ID), Text1–Text30 (or Texto1–Texto30) custom fields, costs, and resources from a Microsoft Project file (.mpp via version-independent COM or .xml via native MSPDI parser). |
| `scio_msp_write_fields` | `RW!` | Write Text1–Text30 (or Texto1–Texto30, name, notes, wbs, percent_complete) fields by task UniqueID in a Microsoft Project .mpp or MSPDI .xml file. Enforces dry_run=true -> confirmation_token -> dry_run=false, optional .bak backup, and post-commit read-back. |
