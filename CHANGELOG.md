# Changelog — Sutra (Revit, AutoCAD, Civil 3D & Navisworks MCP by SCIO DC)

## v1.7.7 — Cimiento Corrido (2026-12-19)

- **Instalador y Descubrimiento MCP Multi-Cliente (`McpClientConfigurator`, `sutra-revit-mcp.iss`, `configure-mcp-clients.ps1`, `diagnose-sutra.ps1`):**
  - **Antigravity multi-ruta (P0):** registra siempre en `~/.gemini/config/mcp_config.json` (ruta activa actual) y sincroniza `~/.gemini/antigravity/mcp_config.json` si existe la carpeta heredada; amplía la auto-detección a `~/.gemini/config`, `~/.gemini/antigravity` y `%LOCALAPPDATA%\Programs\Antigravity`.
  - **Búsqueda de carpetas/archivos MCP personalizados:** nueva pantalla en el instalador con botón *Examinar / Browse* (`--custom-config` / `-CustomConfigs`) para elegir cualquier carpeta o archivo `.json`/`.toml` (`mcp_config.json`, `claude_desktop_config.json`, `mcp.json`, `settings.json`, `.claude.json`, `config.toml`) cubriendo instalaciones portátiles o rutas no estándar de Claude, Antigravity, Cursor, Windsurf, VS Code y Codex CLI.
  - **Guardas de instalación:** aviso interactivo si no se seleccionó ningún cliente ni carpeta personalizada, alerta al ejecutar con privilegios de administrador bajo otra cuenta de TI, usuario de Windows visible en el resumen final y recordatorio explícito de recarga para Antigravity y Claude Desktop.
  - **Diagnóstico (`diagnose-sutra.ps1`):** audita `Antigravity (current)` y `Antigravity (legacy)` por separado y alerta si `sutra` solo quedó en la ruta legacy.
- **Claude Desktop Skill (`skills/sutra-mcp/`):** skill oficial lista para subir en Claude Desktop con guía de Code Mode, catálogo de herramientas y playbooks BIM/CAD/4D.
- **Robustez IPC (Cancelación, Cola, Salud, Pins Dinámicos):**

- **P1 — Descarte de requests vencidos (`deadline_utc` / `expired_in_queue`):** cada request IPC lleva `request_id` y `deadline_utc`; Revit, Navisworks y AutoCAD/Civil 3D descartan requests vencidos antes de ejecutarlos y registran `expired_in_queue`. Los jobs (`scio_submit_job`) usan `job_timeout_sec` independiente (default 1800 s, hasta 5 jobs en cola por host).
- **P2 — Pins independientes y política dinámica por host:** `scio_target` mantiene pins independientes para `revit`, `navisworks` y `cad`, soporta `targets.<host>.{allowed_years,deny_pids}` en `settings.json`, detección/bloqueo dinámico de versión (`lock_year: true`, `allowed_years`, `deny_pids`, `persist`), y rechaza con `target_not_allowed` o `pinned_target_gone` sin cambiar automáticamente a otra versión.
- **P3 — Salud fuera del hilo UI y single-flight:** `scio_health` responde fuera del hilo de interfaz con `busy`, `current`, `queue_length` y `modal_dialog`. Regla single-flight (`busy` inmediato sin encolar requests interactivos) y guardia previa `host_busy` en `scio_code_mode`.
- **P4 — Cancelación propagada por canal de control (`-ctl`):** segundo named pipe de control (`<pipe>-ctl`) en Revit y Navisworks, propagación automática de `cancel(request_id)` al vencer timeouts, nueva herramienta `scio_cancel`, y chequeo de `CancellationToken` en bucles largos de búsqueda, árbol, clashes, TimeLiner y Synchro.
- **P5 — Diálogos modales y worksets en `scio_open_document`:** manejador dedicado `DialogBoxShowing` (auto-respuesta solo con `detach: true` para detach/central no encontrado, captura y reporte de cualquier otro diálogo, `blocked_by_dialog` en timeout) y parámetro `worksets` (`all` | `none` | `last_viewed`) independiente de `load_links: false`.
- **Auditoría:** registro y filtro por `result_code` en `scio_audit_log`.

## v1.6.1 — Muro de Contención (Contrafuerte) (2026-12-08)

### English
- **UTM Coordinates Fix & Table Reading Enhancements (`scio_cad_texts`, `scio_cad_entities`, `scio_cad_inspect`):**
  - Replaced `int32` coordinate casts with 64-bit `double` rounded to `0.1 mm` across AutoCAD (`CadTextsCommand`, `CadEntitiesCommand`) and Revit (`CadInspectCommand`), eliminating `int.MaxValue` (`2147483647`) saturation on UTM Northing coordinates (~9.4 × 10⁹ mm).
  - Added optional `origin_mm: [x, y]` relative coordinate shift (auto-defaults to the lower-left corner of `bbox_mm` when `bbox_mm` is set) and reported `origin_mm` in responses.
  - Added `include_extents: bool` to return `[x1, y1, x2, y2]` text bounding boxes without changing the compact `[x_mm, y_mm, height_mm, text, layer]` column order.
  - Added `LINE`, `LWPOLYLINE` (segments `[x1, y1, x2, y2, layer]` under `"lines"` with `min_length_mm` filtering, exact segment-vs-bbox intersection, and canonical `Int64` deduplication), and native `ACAD_TABLE` (`"tables"` with structured `[row, col, text]` cells) to `scio_cad_entities`.
  - Added `units_override: "m" | "mm" | "cm"` for DWGs with misconfigured `INSUNITS`, decoded AutoCAD text codes (`%%c`→`Ø`, `%%d`→`°`, `%%p`→`±`, `\U+XXXX`, `\Snum#den;` stacked fractions), and fixed `HATCH` polygon extraction/deduplication and shoelace area precision at UTM scale.
- **Code Mode JS Evaluator (`scio_code_mode` / `CodeModeEngine`):**
  - Added bitwise and exponentiation operators (`|`, `&`, `^`, `~`, `<<`, `>>`, `>>>`, `**`, `|=`, `&=`, `^=`, `%=`) with ECMAScript precedence and `ToInt32` semantics (fixing `Unexpected character '|'` on expressions like `x | 0`).
  - Added ReDoS-safe regex literal support (`/pattern/flags`, 200 ms timeout) with `.test()`, `.exec()`, `.source`, `.flags`, plus regex support in `String.prototype.replace`, `replaceAll`, `split`, `match`, and `search`.
- **Authorized Python & Script Promotion inside Code Mode (`scio_code_mode`, `scio_execute_python`, `scio_promote_script`, `SutraSettings`):**
  - Fixed owner approval persistence: approving/revoking `UnsafeCode` from the Revit ribbon now atomically persists `allow_execute_python` / `permission_profile` in `%USERPROFILE%\.scio\v4\settings.json`, loads it on Revit startup, and takes effect live in `Scio.Server` without restart.
  - Enabled `scio_execute_python` and `scio_promote_script` (`list`, `show`, `invocation`) inside `scio_code_mode` strictly when `python_authorized = true` and `read_only = false`, enforcing `allowed_script_roots` containment for file scripts (`code_path` / `script_path`).
  - Added `dry_run` to `scio_execute_python` using a Revit `TransactionGroup` that rolls back all script transactions while returning output and created element count (`elements_created_count`).
  - Recorded every `scio_execute_python` call in `scio_audit_log` with `script_path`, `script_sha256`, redacted `args`, document title, and outcome.
- **Authorized AutoLISP Execution in AutoCAD (`scio_cad_run_lisp`, `CadRunLispCommand`, `SutraSettings`):**
  - Added `scio_cad_run_lisp` (`cad_run_lisp`) to synchronously invoke non-interactive AutoLISP functions registered with `(vl-acad-defun)` via `Application.Invoke(ResultBuffer)` inside `ExecuteInCommandContextAsync` + `DocumentLock` (never `SendStringToExecute`), loading each `.lsp`/`.fas`/`.vlx` once per document and converting typed arguments (`RTREAL`, `RTSTR`, `RTLB`/`RTLE`) and return values to JSON.
  - Enforced owner authorization (`lisp_authorized = true` persisted in `settings.json`, plus owner toggle in AutoCAD's `SUTRASTATUS` window and live reporting in `scio_audit_access`), `allowed_lisp_roots`, optional `allowed_lisp_functions`, `dry_run = true` default, `target_document` matching, `CMDACTIVE <> 0` guard, rejection of `c:` interactive commands and `(` expressions, per-call `timeout_s` (default 60s, max 300s), DWG-folder `files_created` diffing, Code Mode gating (`read_only = false`), and `scio_audit_log` recording with `sha256_lisp`.
- **Autodesk Navisworks TimeLiner (4D) & Full Clash Detective (`scio_navis_timeliner`, `scio_navis_timeliner_simulate`, `scio_navis_clashes`, `scio_navis_context`):**
  - Added `scio_navis_timeliner` (`summary`, `list`, `export_csv`, `create_task`, `update_task`, `delete_task`, `attach_selection` via dynamic Selection/Search Sets, current selection or search, `select_task_items`, `recalculate`, and `create_task_type` with custom `SimulationAppearance`).
  - Added `scio_navis_timeliner_simulate` (`inspect_date` with planned/actual/variance/cumulative cost, `apply_date` using temporary viewport visibility & color overrides without dirtying NWF/NWD materials, `select_by_date`, and `reset_view`).
  - Expanded `scio_navis_clashes` beyond read-only inspection with `create_test` (including 4D `simulation_type: "timeliner"` clash tests), `delete_test`, `run_test`, `clear_results` (including `compact`), `update_result` (status, assignee, approver, priority, description, comments), `focus_result`, and `capture_image` (PNG export), with full API compatibility across Navisworks Manage 2024–2027.
  - Updated `scio_navis_context` to include `timeliner_task_count` and `timeliner_data_source_count`, and registered argument-aware `ReadOnly` policies in `ToolPackResolver`.

### Español
- **Corrección de coordenadas UTM y mejoras para lectura de cuadros (`scio_cad_texts`, `scio_cad_entities`, `scio_cad_inspect`):**
  - Se reemplazaron los casts `int32` por `double` de 64 bits redondeado a `0.1 mm` en AutoCAD (`CadTextsCommand`, `CadEntitiesCommand`) y Revit (`CadInspectCommand`), eliminando la saturación en `2147483647` con coordenadas Norte UTM (~9.4 × 10⁹ mm).
  - Se agregó `origin_mm: [x, y]` opcional para coordenadas relativas (si se omite y hay `bbox_mm`, usa la esquina inferior izquierda de `bbox_mm`) y se incluye `origin_mm` en la respuesta.
  - Se agregó `include_extents: bool` para devolver la caja del texto `[x1, y1, x2, y2]` sin alterar el orden del formato compacto `[x_mm, y_mm, height_mm, text, layer]`.
  - Se agregaron `LINE`, `LWPOLYLINE` (segmentos `[x1, y1, x2, y2, layer]` en `"lines"` con filtro `min_length_mm`, intersección exacta con `bbox_mm` y deduplicación canónica en `Int64`) y tablas nativas `ACAD_TABLE` (`"tables"` con celdas `[row, col, text]`) en `scio_cad_entities`.
  - Se agregó `units_override: "m" | "mm" | "cm"` para DWG con `INSUNITS` errado, decodificación de códigos AutoCAD (`%%c`→`Ø`, `%%d`→`°`, `%%p`→`±`, `\U+XXXX`, fracciones apiladas `\Snum#den;`), y se corrigió la precisión de polígonos, deduplicación y área `HATCH` en escala UTM.
- **Evaluador JS de Code Mode (`scio_code_mode` / `CodeModeEngine`):**
  - Se agregaron operadores bitwise y potencia (`|`, `&`, `^`, `~`, `<<`, `>>`, `>>>`, `**`, `|=`, `&=`, `^=`, `%=`) con precedencia ECMAScript y semántica `ToInt32` (corrige `Unexpected character '|'` en expresiones como `x | 0`).
  - Se agregó soporte seguro de literales regex (`/patrón/flags`, timeout de 200 ms anti-ReDoS) con `.test()`, `.exec()`, `.source`, `.flags` y compatibilidad en `replace`, `replaceAll`, `split`, `match` y `search`.
- **Python autorizado y promoción de scripts dentro de Code Mode (`scio_code_mode`, `scio_execute_python`, `scio_promote_script`, `SutraSettings`):**
  - Se corrigió la persistencia de la aprobación del propietario: habilitar/revocar `UnsafeCode` desde el ribbon de Revit ahora escribe atómicamente `allow_execute_python` y `permission_profile` en `%USERPROFILE%\.scio\v4\settings.json`, se recarga al iniciar Revit y aplica en vivo en `Scio.Server` sin reiniciar.
  - Se habilitó `scio_execute_python` y `scio_promote_script` (`list`, `show`, `invocation`) dentro de `scio_code_mode` únicamente cuando `python_authorized = true` y `read_only = false`, validando `allowed_script_roots` para archivos (`code_path` / `script_path`).
  - Se agregó `dry_run` a `scio_execute_python` mediante un `TransactionGroup` de Revit que revierte todas las transacciones del script devolviendo la salida y el conteo de elementos creados (`elements_created_count`).
  - Cada ejecución de `scio_execute_python` se registra en `scio_audit_log` con ruta, SHA-256 del script, argumentos redactados, documento y resultado.
- **Ejecución autorizada de AutoLISP en AutoCAD (`scio_cad_run_lisp`, `CadRunLispCommand`, `SutraSettings`):**
  - Se agregó `scio_cad_run_lisp` (`cad_run_lisp`) para invocar síncronamente funciones AutoLISP no interactivas registradas con `(vl-acad-defun)` mediante `Application.Invoke(ResultBuffer)` dentro de `ExecuteInCommandContextAsync` + `DocumentLock` (sin `SendStringToExecute`), cargando cada `.lsp`/`.fas`/`.vlx` una sola vez por documento y convirtiendo argumentos tipados (`RTREAL`, `RTSTR`, `RTLB`/`RTLE`) y valores de retorno a JSON.
  - Se implementó autorización persistente del propietario (`lisp_authorized = true` en `settings.json`, botón en `SUTRASTATUS` de AutoCAD y reporte en vivo en `scio_audit_access`), `allowed_lisp_roots`, lista blanca opcional `allowed_lisp_functions`, `dry_run = true` por defecto, verificación de `target_document` y `CMDACTIVE <> 0`, rechazo de comandos interactivos `c:` y expresiones que inicien con `(`, `timeout_s` por llamada (60s por defecto, máx. 300s), detección de `files_created` en la carpeta del DWG, habilitación en `scio_code_mode` solo con `read_only = false` y registro en `scio_audit_log` con `sha256_lisp`.
- **Autodesk Navisworks TimeLiner (4D) y Clash Detective completo (`scio_navis_timeliner`, `scio_navis_timeliner_simulate`, `scio_navis_clashes`, `scio_navis_context`):**
  - Se agregó `scio_navis_timeliner` (`summary`, `list`, `export_csv`, `create_task`, `update_task`, `delete_task`, `attach_selection` vía Selection/Search Sets dinámicos, selección actual o búsqueda, `select_task_items`, `recalculate` y `create_task_type` con apariencias personalizadas).
  - Se agregó `scio_navis_timeliner_simulate` (`inspect_date` con estado planificado/real, desviación y costo acumulado, `apply_date` con overrides temporales de visibilidad/color sin ensuciar materiales del NWF/NWD, `select_by_date` y `reset_view`).
  - Se amplió `scio_navis_clashes` con `create_test` (incluyendo pruebas 4D ligadas a TimeLiner), `delete_test`, `run_test`, `clear_results` (con opción `compact`), `update_result` (estado, asignado, aprobador, prioridad, descripción y comentarios), `focus_result` y `capture_image` (PNG), con compatibilidad multi-versión para Navisworks Manage 2024–2027.
  - Se actualizó `scio_navis_context` con `timeliner_task_count` y `timeliner_data_source_count`, y se configuraron políticas `ReadOnly` por operación en `ToolPackResolver`.

## v1.6.0 — Muro de Contención (2026-12-07)

### English
Enterprise governance, tamper-evident audit trails, local Firm Brain BIM standards, unattended multi-model batch orchestration, self-contained Web Bundles, GPO-proof native MCP client setup, and O(1) MCP Resource Templates.

- **Attributable Audit Trail (`scio_audit_log` + `SqliteIngestor`):** user-attributable local SQLite audit log of mutating BIM operations (`query`, `summary`, `export`) with OS user, host app, document title, procedure run ID, and SHA-256 integrity hashes.
- **Firm Brain Local Standards (`scio_standards` + `FirmBrainResourceProvider`):** organisation-neutral local BIM standard / BEP profiles loaded on demand from `%USERPROFILE%\.scio\standards`, `SCIO_STANDARDS_DIR`, or `.sutra/standards` (`list`, `read`, `validate`, plus `sutra://standards/index` and `sutra://standards/{name}` MCP resources, with strict path-traversal containment and example profile in `docs/examples/standard-profile.example.json`).
- **Unattended Multi-Model Batch Queue (`scio_batch_queue` + `scripts/run-sutra-batch.ps1`):** fault-tolerant batch orchestrator (`plan`, `run`, `status`) for read-only audits and takeoffs across multiple Revit models with SQLite ingestion and consolidated reporting (`docs/examples/batch-job.example.json`).
- **QA Harness Checkpoints (`scio_run_procedure`):** added `reconcile`, `export_dossier`, and optional `enforce_gates` checkpoints for governed QA workflows, plus a new built-in MCP Prompt in `McpPromptCatalog`.
- **Self-Contained Web Bundle Export (`scio_bi_export` + `docs/WEB-BUNDLE-SCHEMA.md`):** new `export_web_bundle` operation generating a verified folder (`bundle.manifest.json` with SHA-256 hashes, `metrados.json`, `elements.json`, `qa_findings.json`, `audit_summary.json`, and optional `geometry/` copy) for offline web viewers and micro-apps.
- **O(1) MCP Resources & Resource Templates (`McpStdioHost`):** added `resources/templates/list` (`scio://contract/tools/{name}`, `sutra://standards/{name}`) and stopped enumerating per-tool contract resources in `codemode` and `facade`, cutting `resources/list` from **8,960 B** (and ~30 KB with Revit) down to **213 B** while keeping `resources/read` working on demand. Updated `docs/TOKEN-MODES.md`, `docs/assets/token-comparison.svg`, `README.md`, and `README.es.md` with measured v1.5+/v1.6 numbers (190+ tools, ~97% initial token savings in `codemode`).
- **GPO-Proof Native MCP Client Configurator & IT Governance (`McpClientConfigurator`, `sutra-revit-mcp.iss`, `scripts/diagnose-sutra.ps1`, `docs/SECURITY-IT-ONEPAGER.md`):** native `scio-revit-mcp.exe --configure-clients` CLI (JSONC-safe, `.bak` backups, OneDrive/AV retry-safe atomic writes), corporate IT security one-pager, and diagnostics script.

### Español
Gobernanza empresarial, bitácora de auditoría verificable, estándares BIM locales (*Firm Brain*), orquestación por lotes desatendida, paquetes Web Bundle autocontenidos, configurador nativo resistente a GPO y *Resource Templates* O(1).

- **Bitácora de Auditoría Atribuible (`scio_audit_log` + `SqliteIngestor`):** registro local en SQLite de operaciones mutantes (`query`, `summary`, `export`) con usuario de Windows, host, documento, `procedure_run_id` y hashes de integridad SHA-256.
- **Estándares Locales Firm Brain (`scio_standards` + `FirmBrainResourceProvider`):** perfiles BIM/BEP neutros por organización cargados bajo demanda desde `%USERPROFILE%\.scio\standards`, `SCIO_STANDARDS_DIR` o `.sutra/standards` (`list`, `read`, `validate`, además de recursos MCP `sutra://standards/index` y `sutra://standards/{name}`, con contención anti-traversal y plantilla en `docs/examples/standard-profile.example.json`).
- **Cola Batch Multimodelo Desatendida (`scio_batch_queue` + `scripts/run-sutra-batch.ps1`):** orquestador tolerante a fallos (`plan`, `run`, `status`) para auditorías y metrados de solo lectura sobre múltiples modelos Revit con ingesta en SQLite y reporte consolidado (`docs/examples/batch-job.example.json`).
- **Compuertas QA en Procedimientos (`scio_run_procedure`):** nuevas operaciones `reconcile`, `export_dossier` y validación opcional `enforce_gates`, más un nuevo Prompt MCP en `McpPromptCatalog`.
- **Exportación Web Bundle Autocontenida (`scio_bi_export` + `docs/WEB-BUNDLE-SCHEMA.md`):** nueva operación `export_web_bundle` que genera una carpeta verificada con `bundle.manifest.json` (hashes SHA-256), `metrados.json`, `elements.json`, `qa_findings.json`, `audit_summary.json` y copia opcional de `geometry/`.
- **Recursos MCP O(1) y Resource Templates (`McpStdioHost`):** soporte para `resources/templates/list` (`scio://contract/tools/{name}`, `sutra://standards/{name}`) y eliminación de la enumeración por herramienta en `resources/list` bajo `codemode`/`facade`, reduciendo `resources/list` de **8 960 B** (~30 KB con Revit) a **213 B** sin perder `resources/read` bajo demanda. Se actualizaron `docs/TOKEN-MODES.md`, `docs/assets/token-comparison.svg`, `README.md` y `README.es.md` con métricas medidas reales (190+ herramientas, ~97% de ahorro inicial en `codemode`).
- **Configurador Nativo Resistente a GPO y Seguridad TI (`McpClientConfigurator`, `sutra-revit-mcp.iss`, `scripts/diagnose-sutra.ps1`, `docs/SECURITY-IT-ONEPAGER.md`):** CLI nativo `scio-revit-mcp.exe --configure-clients` (compatible con JSONC, respaldos `.bak`, escrituras atómicas tolerantes a OneDrive/antivirus), ficha de seguridad para TI corporativo y script de diagnóstico.

## v1.5.2 — Lentes de Obra (Cristal Pulido) (2026-12-07)

### English
- **Navisworks Manage 2027 Crash Fix (`SutraNavisPlugin` + `NavisPipeServer`):**
  - Isolated all `Newtonsoft.Json`, `NavisCommands`, and `NavisPipeServer` references behind a `[MethodImpl(MethodImplOptions.NoInlining)]` boundary and `IDisposable` field so the CLR JITter never throws an unhandled `FileNotFoundException` (`0x80070002`) on Navisworks Manage 2027 (which no longer ships `Newtonsoft.Json.dll` in its root folder).
  - Registered `AppDomain.CurrentDomain.AssemblyResolve` to load `Newtonsoft.Json.dll` and sibling dependencies directly from the plugin directory.
  - Added dependency-free startup/error logging to `%USERPROFILE%\.scio\logs\navisworks-plugin.log` as the very first instruction of `OnLoaded()`, with full `try/catch` protection in `OnLoaded()` and `OnUnloading()` so an exception can never terminate Navisworks.
  - Deduced the Navisworks year dynamically from `Autodesk.Navisworks.Api` major version (`year = major + 2003`, e.g. `24 → 2027`) with `ScioNavisYear` metadata fallback.
  - Hardened `PublishDiscovery()` against `.NET 4.8` `File.Move` `IOException` when replacing an existing discovery file.
- **Multi-Version Navisworks `.bundle` Deployment (`Scio.Navisworks.csproj`, `sutra-revit-mcp.iss`, `install.ps1`, `pack-release.ps1`):**
  - Switched Navisworks deployment to `%APPDATA%\Autodesk\ApplicationPlugins\SutraNavis.bundle` with per-year `Nw21`–`Nw24` components (Navisworks Manage 2024–2027), isolated `bin\$(Configuration)\$(NavisYear)\` builds, automatic cleanup of legacy `%APPDATA%\Autodesk\Navisworks Manage <year>\Plugins\Scio.Navisworks`, and UTF-8 `PackageContents.xml` validation in `build/verify-manifests.ps1`.
  - Added a per-year Navisworks startup smoke test (`build/test-navis-startup.ps1`) verifying live plugin load, discovery, `scio_health` pipe ping, and error-free startup logs across installed Navisworks Manage versions (2025, 2026, and 2027 verified).

### Español
- **Corrección de cierre inesperado en Navisworks Manage 2027 (`SutraNavisPlugin` + `NavisPipeServer`):**
  - Se aislaron todas las referencias a `Newtonsoft.Json`, `NavisCommands` y `NavisPipeServer` detrás de un método `[MethodImpl(MethodImplOptions.NoInlining)]` y un campo `IDisposable`, evitando que el JIT lance una `FileNotFoundException` (`0x80070002`) sin capturar en Navisworks Manage 2027 (que ya no incluye `Newtonsoft.Json.dll` en su carpeta raíz).
  - Se registró `AppDomain.CurrentDomain.AssemblyResolve` para resolver `Newtonsoft.Json.dll` y dependencias hermanas desde la carpeta del complemento.
  - Se agregó registro de arranque sin dependencias externas en `%USERPROFILE%\.scio\logs\navisworks-plugin.log` como primera instrucción de `OnLoaded()`, y protección `try/catch` total en `OnLoaded()` y `OnUnloading()` para que ninguna excepción cierre Navisworks.
  - `ResolveNavisYear()` ahora deduce el año automáticamente desde la versión mayor de `Autodesk.Navisworks.Api` (`año = mayor + 2003`, p. ej. `24 → 2027`) con respaldo en `ScioNavisYear`.
  - Se blindó `PublishDiscovery()` frente a `IOException` en `File.Move` sobre .NET Framework 4.8 cuando el destino ya existe.
- **Despliegue multiversión vía `.bundle` (`Scio.Navisworks.csproj`, `sutra-revit-mcp.iss`, `install.ps1`, `pack-release.ps1`):**
  - El instalador y `install.ps1` ahora despliegan `%APPDATA%\Autodesk\ApplicationPlugins\SutraNavis.bundle` con componentes por año (`Nw21`–`Nw24` para Navisworks Manage 2024–2027), salida aislada por año en `bin\$(Configuration)\$(NavisYear)\`, limpieza de la ruta heredada `%APPDATA%\Autodesk\Navisworks Manage <año>\Plugins\Scio.Navisworks` y validación UTF-8 de `PackageContents.xml` en `build/verify-manifests.ps1`.
  - Se agregó la prueba mínima de arranque por año (`build/test-navis-startup.ps1`), verificada en vivo en Navisworks Manage 2025, 2026 y 2027.

## v1.5.1 — Lentes de Obra (Antiempañante) (2026-12-06)

### English
- **Windows Setup Installer (`sutra-revit-mcp.iss` + `pack-release.ps1`):** now builds, stages, detects, deploys, and cleanly uninstalls the **Autodesk Navisworks Manage (2025–2027)** plugin (`Scio.Navisworks.dll` + `Newtonsoft.Json.dll`) automatically alongside Revit (2023–2027) and AutoCAD/Civil 3D (2023–2026), with a safe `Roamer.exe` running-process check.

### Español
- **Instalador Windows Setup (`sutra-revit-mcp.iss` + `pack-release.ps1`):** ahora compila, empaqueta, detecta, instala y desinstala automáticamente el plugin de **Autodesk Navisworks Manage (2025–2027)** (`Scio.Navisworks.dll` + `Newtonsoft.Json.dll`) junto con Revit (2023–2027) y AutoCAD/Civil 3D (2023–2026), incluyendo verificación de proceso abierto (`Roamer.exe`).

## v1.5.0 — Lentes de Obra (2026-12-06)

### English
Multi-host expansion adding **Autodesk Navisworks Manage** (`Scio.Navisworks`), Civil 3D Property Sets & Station/Offset tools, local-first Power BI star-schema & S-curve exports, configurable N-field naming schemas, built-in MCP Prompts, Revit modal-dialog watchdog, CAD→BIM workflow fixes, and a critical Revit Ribbon icon sizing fix.

- **Autodesk Navisworks Manage (`Scio.Navisworks` + `NavisToolsRegistrar`):** new clean-room Navisworks Manage 2025–2027 plugin with session discovery, multi-host routing (`PinnedNavisPid`), and 8 tools: `scio_navis_context`, `scio_navis_clashes` (`summary`/`results`/`export_csv`), `scio_navis_viewpoints`, `scio_navis_selection_sets`, `scio_navis_properties`, `scio_navis_search`, `scio_navis_bbox`, and `scio_navis_model_transform`.
- **Civil 3D & AutoCAD (`Scio.Cad`):** added `scio_c3d_property_sets` (late-bound Property Sets reader + transactional writer), `scio_c3d_station_offset` (bidirectional point ↔ PK/station + offset & uniform sampling), and CSV exports for profiles & corridors in `Civil3DExportCommand`.
- **BI, Cut-off History & Power BI (`scio_bi_export` + `SqliteIngestor`):** local star-schema engine over `scio_local.db` supporting `tag_cutoff`, `list_cutoffs`, `scurve`, and `export_powerbi`.
- **Configurable N-Field Naming (`NamingSchemaEngine` + `scio_naming` + `IsoInteropCommands`):** host-agnostic naming tool (`list_schemas`, `get_schema`, `save_schema`, `delete_schema`, `generate`, `parse`, `validate`) and configurable ISO 19650 / `infra_10` / custom N-field schemas across `scio_information_container`, `scio_cde_status`, and `scio_check_iso_naming`.
- **Built-in MCP Prompts (`McpPromptCatalog` + `McpStdioHost`):** `prompts/list` and `prompts/get` with 5 guided workflows (`sutra_audit_missing_params`, `sutra_takeoff_cutoff`, `sutra_c3d_corridor_audit`, `sutra_qa_presync`, `sutra_bi_powerbi_package`).
- **Revit Reliability & CAD→BIM:**
  - `RevitModalWatchdog`: detects Win32 modal dialogs in Revit and fails fast with `revit_busy_modal` instead of hanging until timeout; safe dialog suppression in `RevitBridgeApp`.
  - Background document resolution in `RevitContext` + `is_active` flag in `SessionCommands`.
  - Nested CAD block extraction (`include_blocks`) in `scio_cad_inspect`, expanded `scio_georeference`, `include_footprint` in `scio_catalog_lookup`, deduplication + compact mode + Z double-elevation fix in `GeometryAndElementsCommands`, and `scio_capture_view` defaulting to `inline_image = true` (`pixel_size = 1200`).
- **Code Mode & Permissions:** `trace_mode` (`full`/`errors`/`none`) and `target_document` forwarding in `CodeModeTool`; argument-aware `read_only` checks in `ToolPackResolver`.
- **Revit Ribbon Icon Fix & UI Polish (`RibbonIconRenderer`, `ScioRibbon`, `AboutDialog`, `WelcomeTelemetryDialog`, `UpdateAvailableDialog`):**
  - Fixed WPF `RenderTargetBitmap` double-scaling bug (200% zoomed/cropped Ribbon icons) by rendering exact 96-DPI `32×32` (`LargeImage`) and `16×16` (`Image`) bitmaps, plus crisp `96×96` → `48×48` dialog emblems.
  - Added dedicated `Telemetry` icon, subtle inner bevel polish for Light/Dark Revit themes, fixed stale `salidas` tooltip path, and widened `AboutDialog` footer spacing.
- **Installer & Docs:** UTF-8 XML manifest verification (`build/verify-manifests.ps1`), Windows 11 `0x800711C7` troubleshooting in `README.md`/`README.es.md`, LATAM brochure (`docs/SUTRA-BROCHURE-LATAM.md`), and CAD-to-Furniture guide (`docs/guides/CAD-A-MOBILIARIO.md`).

### Español
Expansión multi-host con soporte para **Autodesk Navisworks Manage** (`Scio.Navisworks`), Property Sets y Progresivas/Offsets en Civil 3D, motor local de BI/Power BI con curva S e historial de cortes, nomenclatura configurable de N campos, Prompts MCP integrados, watchdog de diálogos modales en Revit, mejoras CAD→BIM y corrección crítica del tamaño de iconos en el Ribbon de Revit.

- **Autodesk Navisworks Manage (`Scio.Navisworks` + `NavisToolsRegistrar`):** nuevo plugin clean-room para Navisworks Manage 2025–2027 con descubrimiento de sesiones, enrutamiento multi-host y 8 herramientas (`scio_navis_context`, `scio_navis_clashes`, `scio_navis_viewpoints`, `scio_navis_selection_sets`, `scio_navis_properties`, `scio_navis_search`, `scio_navis_bbox`, `scio_navis_model_transform`).
- **Civil 3D y AutoCAD (`Scio.Cad`):** nuevas herramientas `scio_c3d_property_sets` y `scio_c3d_station_offset` (punto ↔ PK/progresiva + offset y muestreo), más exportación CSV de perfiles y corredores.
- **BI, Cortes Históricos y Power BI (`scio_bi_export`):** `tag_cutoff`, `list_cutoffs`, `scurve` y `export_powerbi` sobre `scio_local.db`.
- **Nomenclatura Configurable N-campos (`scio_naming` + `IsoInteropCommands`):** soporte para ISO 19650 (7 campos), `infra_10` (10 campos) y esquemas personalizados.
- **Prompts MCP integrados (`McpPromptCatalog`):** `prompts/list` y `prompts/get` con 5 flujos guiados listos para usar.
- **Revit (Estabilidad y CAD→BIM):** watchdog de modales Win32 (`revit_busy_modal`), supresión segura de diálogos, soporte para documentos en segundo plano, bloques CAD anidados en `scio_cad_inspect`, `include_footprint` en `scio_catalog_lookup`, fix de doble elevación en Z al colocar familias, y `scio_capture_view` con `inline_image = true` por defecto.
- **Corrección de iconos gigantes y pulido estético del Ribbon (`RibbonIconRenderer`, `ScioRibbon`, `AboutDialog`):**
  - Corregido el bug de doble escalado en `RenderTargetBitmap` que hacía que los iconos del Ribbon y los emblemas de diálogos se vieran gigantes y recortados; ahora se renderizan a 96 DPI exactos (`32×32` y `16×16` en el Ribbon, `96×96` → `48×48` en diálogos).
  - Nuevo ícono dedicado para Telemetría, bisel sutil compatible con tema Claro/Oscuro de Revit, ruta corregida en tooltip de salidas y mejor espaciado en el pie de `AboutDialog`.
- **Instalador y Documentación:** verificación UTF-8 de manifiestos XML (`verify-manifests.ps1`), guía de solución para error `0x800711C7` en Windows 11, brochure LATAM y guía operativa CAD→Mobiliario.

## v1.4.0 — Casco y Chaleco (2026-11-28)

Security hardening, Revit Ribbon & HiDPI visual polish, interactive offline HTML reports, high-density AutoCAD/Civil 3D readers (`scio_cad_entities`, `scio_cad_texts`), and CAD/IFC/Modeling improvements across Revit 2023–2027 and AutoCAD/Civil 3D 2023–2026.

### Security Hardening & Reliability
- **Inline Image Containment (`McpStdioHost`):** restricted inline image attachment to local Sutra/Temp directories (blocking UNC and arbitrary user paths) and required a successful `scio_capture_view` entry in `scio_code_mode` traces.
- **Telemetry SSRF Guard (`TelemetryTool`):** enforced HTTPS + `*.scio.pe` allowlist, rejecting `localhost`, loopback, and raw IP addresses.
- **Script Promotion Guard (`PromoteScriptTool` + `CodeModeTool`):** blocked `scio_promote_script` inside `scio_code_mode`, enforced local `*.extension` canonical containment on `export_pyrevit`, and added `dry_run` preview support.
- **Trusted Release URLs (`SutraUpdateChecker` + `UpdateAvailableDialog`):** validated download/release URLs against `https://github.com/mpomav/sutra-revit-mcp/` and GitHub release asset hosts before `ShellExecute`.
- **Dynamic Code & SQLite Guards:** blocked UNC paths and non-script extensions in `scio_execute_python` / `scio_execute_csharp`, added SQLite `sqlite3_progress_handler` timeout and null-byte rejection in `SqliteIngestor`/`QueryLocalTool`, enforced `MaxDepth = 64` + `TypeNameHandling = None` in `PipeFraming`, capped concurrent IPC clients (`MaxConcurrentClients = 32`) in Revit and CAD pipe servers, and fixed a `CancellationTokenRegistration` leak in `RevitCommandDispatcher`.
- **Security Policy & Adversarial Tests:** added `SECURITY.md`, 20 new adversarial unit tests (`SecurityHardeningTests`, 85/85 passing), `Scio.Cad` in `Scio.RevitMcp.slnx` and CI, plus `dotnet list package --vulnerable` in GitHub Actions.

### UI, Visual & Installer Polish
- **Revit Ribbon (`ScioRibbon`, `RibbonIconRenderer`, `ScioTheme`):** unified panel name to **Sutra MCP**, added 3-tier permission profile selector (`ReadOnly` / `SafeWrite` / `UnsafeCode`), mandatory confirmation modal with checkbox when enabling dynamic Python/C#, **Carpeta de salidas** shortcut, live status indicator on the Ribbon button, 192 DPI (2×) supersampled vector icons with the Sutra sacred-knot emblem, keyboard focus/pressed states, fixed `AboutDialog` update button chrome, and fixed `ScioDialog` danger button styling.
- **Interactive Offline HTML Reports (`ReportTool` + `ScioHtmlTheme`):** added Light/Dark theme toggle, live table filter, click-to-sort columns, and Copy CSV button (100% offline, zero external dependencies).
- **HiDPI Windows Setup Installer (`sutra-revit-mcp.iss` + `generate-installer-assets.py`):** generated multi-DPI `sutra-small-100..250.bmp` header badges alongside `sutra-wizard-100..250.bmp` and eliminated UTF-8 mojibake across UI and reports.

### AutoCAD / Civil 3D & Revit Capabilities
- **High-Density CAD Entity & Text Readers (`Scio.Cad` + `Scio.Server`):** added `scio_cad_entities` (`TEXT`, `MTEXT`, `INSERT`, `HATCH` in integer mm WCS with dynamic block effective names, nested traversal, hatch boundary tessellation, and pagination) and `scio_cad_texts` (normalized mm text/attribute extraction with layer/text/bbox filters).
- **Revit CAD/IFC, Modeling & QA Improvements:** expanded `CadIfcCommands`, `ModelConfigCommands`, `FamiliesAndCatalogCommands`, `ConstructionModelingCommands`, `GeometryAndElementsCommands`, `ParameterAndMutationCommands`, `AuditAndClashCommands`, and `ContextCommand`.

## v1.3.0 (2026-11-26)

Clean-room expansion adding structural view planning, web-ready 3D mesh export (`glTF 2.0 / .glb` & `geometry_json`), 2-layer raster Image → BIM workflows, Roslyn in-memory C# execution under `UnsafeCode`, and per-material takeoff/CRUD parity across Revit 2023–2027.

### Highlights & New Capabilities

- **Section Box from Elements & Structural View Planner (Phase 1):**
  - `scio_view_crop`: added `set_section_box_from_elements` (`element_ids` + `padding_mm`) with post-commit read-back verification (`verified_section_box_active`, `verified_section_box`).
  - `scio_plan_views`: added read-only `element_views` planner with 3 organisation-neutral presets (`isometric_by_host`, `beam_sections`, `grid_elevations_sheets`) and pure math helpers in `PlanimetryMathKit`.
- **Lightweight 3D Mesh Export for Web Viewers (Phase 2):**
  - `scio_export_mesh` + `MeshExportKit`: exports triangulated 3D meshes via Revit `CustomExporter` (`IExportContext`) as binary **glTF 2.0 (`.glb`)** or compact **`geometry_json` (`scio.mesh/1`)** with scope filters (`view_id`, `level_name`, `categories`, `element_ids`), explicit `omitted_elements`, atomic disk write, and post-commit header/SHA-256 verification.
- **2-Layer Raster Image → BIM (Phase 3):**
  - `scio_manage_images`: typed Revit raster management (`list`, `import`, `transform`, `reload`, `delete`) with `dry_run: true` default and post-commit read-back.
  - `scio_plan_from_image` + `ImageVectorizeKit`: host-resident read-only vectorization in `Scio.Server` (Otsu thresholding, Zhang-Suen thinning, Douglas-Peucker simplification, parallel-face wall pairing) enforcing explicit scale calibration (`mm_per_pixel` or two calibration points + `known_distance_mm`).
- **Owner-Gated Dynamic C# Execution (Phase 4):**
  - `Scio.Revit.CSharp` (`scio_execute_csharp`): in-memory Roslyn compilation + collectible `AssemblyLoadContext` on Revit 2025–2027 (`.NET 8/10`), explicit `unsupported_runtime_net48` refusal on Revit 2023–2024 (`.NET Framework 4.8`), disabled by default (`PermissionProfile.UnsafeCode`), blocked inside `CodeModeTool`, `host_verified: false`, zero HTTP/CORS.
- **Material Takeoff, CRUD, Templates & Geometry Diff Parity (Phase 5):**
  - `scio_material_takeoff`: per-material area (m²) and volume (m³) takeoff from compound layers and optional paint faces with organisation-neutral `unit_rates` costing and JSON/CSV export.
  - `scio_create_schedule`: added `schedule_kind: "material_takeoff"` (`ViewSchedule.CreateMaterialTakeoff`, including `Multi-Category`), `group_by`, and `itemized`.
  - `scio_manage_materials`: added `action: "update"` (single or batch rename, `description`, `cost`, `keynote`, `mark`, `comments`, `rgb`, `transparency`) and `action: "assign"`.
  - `scio_view_templates`: added `action: "create_from_view"` (`view.CreateViewTemplate()`).
  - `scio_model_scan` & `scio_model_diff`: added `bbox_mm` snapshots and `geometry_changed` detection with configurable `geometry_tolerance_mm`.
- **IFC Delivery Fix (`scio_deliver_ifc`):** added `export_rooms` (`SpaceBoundaryLevel` + `ExportRoomsInView=true`, default `true`), `export_revit_property_sets` (`ExportInternalRevitPropertySets=true`, default `true` so `Comments` and `Mark` export to IFC), `export_ifc_common_property_sets`, `view_id`, and post-export `ifc_space_count` / `ifc_property_set_count` verification.
- **Claude Desktop (Microsoft Store / MSIX) MCP Fix:** `scripts/configure-mcp-clients.ps1` now configures every `%LOCALAPPDATA%\Packages\Claude_*\LocalCache\Roaming\Claude\claude_desktop_config.json` (creating parent folders if needed) alongside `%APPDATA%\Claude`, and `SessionRegistry` now publishes and discovers Revit session beacons under `%USERPROFILE%\.scio\v4\sessions` (unaffected by MSIX `%LOCALAPPDATA%` virtualization) with backward-compatible fallback.
- **In-App Update Alerts (`SutraUpdateChecker` & `UpdateAvailableDialog`):** non-blocking 24h-cached GitHub Releases check on Revit startup, manual "Buscar actualizaciones" button in `AboutDialog`, and cached `update_available` metadata in `scio_health`.
- **True Multi-Year Revit 2023–2027 Build & Installer Parity (#2):**
  - Fixed target framework mapping in `src/RevitCommon.props`, `build/pack-release.ps1`, `build/build-all.ps1`, and `install.ps1`: `net48` (2023–2024), `net8.0-windows` (2025–2026), and `net10.0-windows` (2027).
  - Added automatic `Nice3point.Revit.Api.RevitAPI/RevitAPIUI` NuGet fallback when local `RevitAPI.dll` is absent, plus a GitHub Actions `build-revit-matrix` (2023–2027) in `.github/workflows/ci.yml`.
  - Updated `build/sutra-revit-mcp.iss` and `install.ps1` to detect Revit installed on any drive (Registry `HKLM64` + `ProgramData`/`AppData` Addins), publish self-contained `Scio.Server`, include `Scio.Revit.CSharp`, and auto-configure MCP clients.
  - Aligned `claude mcp add --scope user scio-revit` in `README.md` and `README.es.md`.

## v1.2.0 (2026-11-26)

Unified multi-host release: a single Windows Setup installer now deploys **Sutra** across **Autodesk Revit (2023–2027)**, **AutoCAD (2023–2026)**, and **Civil 3D (2023–2026)**, adding parametric automatic drafting across all disciplines and a local Design Criteria Manager (`SUTRACRITERIA`).

### Highlights & New Capabilities

- **Unified Multi-Host Windows Setup & MCP Auto-Configuration (`build/sutra-revit-mcp.iss`, `scripts/configure-mcp-clients.ps1`, `build/pack-release.ps1`):** automatically detects installed Revit (`2023–2027`) and AutoCAD / Civil 3D (`2023–2026`), deploys both the Revit add-in and `SutraCad.bundle` (`Platform="AutoCAD|AutoCAD*|Civil3D"`), enforces safe process checks (`Revit.exe` + `acad.exe`), performs clean in-place upgrades from prior Sutra / legacy SCIO installs, and auto-configures/updates the `scio-revit` MCP entry across detected AI clients (Claude Desktop, Claude Code, Antigravity, Gemini CLI, Cursor, Windsurf, VS Code, Codex CLI) without touching other MCP servers.
- **Scan-to-BIM (`scio_scan_to_bim` + `ScanToBimRules`):** read-only `.rcp`/`.rcs` point-cloud extraction in Revit (`inspect_clouds`, `detect_levels`, `slice_plan`, `fit_primitive` with USIBD LOA classification).
- **AutoCAD & Civil 3D Automatic Drafting Suite (`Scio.Cad` + `Scio.Server`):**
  - `scio_cad_draft`: atomic drafting engine (`setup_styles`, `draw_batch` with lines, polylines with bulge/width, rectangles, arcs, circles, hatches, MText, callouts, linear/aligned/radial dimensions, block inserts with attributes, native tables, and `list_blocks`).
  - `scio_cad_arch_plan`: parametric architectural floor-plan drafting (`draw_grid`, `draw_walls`, `draw_openings`, `draw_room_tags` with area calculation and room schedule table).
  - `scio_cad_detail`: construction detail generator (`wall_section`, `layer_buildup`, `spec_legend`) with hatches, non-overlapping callouts, dimensions, and normative citations.
  - `scio_cad_mep`: MEP automatic drafting (`draw_pipe_run` with slopes & computed invert elevations, `draw_duct_run`, `draw_electrical_layout` with circuits/fixtures/cable trays, and `draw_mep_legend`).
  - `scio_cad_struct`: structural drafting (`draw_column_section`, `draw_beam_section`, `draw_footing_detail`, `draw_rebar_schedule`).
  - `scio_cad_civil_draft`: roads & civil drafting (`draw_road_section`, `draw_culvert_section`, `draw_profile_grid`) working in both plain AutoCAD and Civil 3D.
- **Design Criteria Manager (`SUTRACRITERIA` Ribbon button + `scio_cad_criteria`):** load, validate, activate, and query structured `sutra.design_criteria.v1` JSON packs (exported from Gemini Notebook / technical books) stored in `%USERPROFILE%\.scio\criteria\`, with built-in min/max compliance checks and book/section/page citations.
- **Multi-Host Routing & AutoCAD/Civil 3D Core (`Scio.Cad`):** `scio_cad_context`, `scio_cad_censo`, `scio_cad_write`, `scio_cad_cleanup`, `scio_cad_point_cloud`, `scio_c3d_inspect`, `scio_c3d_write`, `scio_c3d_export`, and `scio_target` host pinning (`revit`, `autocad`, `civil3d`, `auto`).

## v1.1.0 (2026-11-26)

Windows Setup installer with automatic in-place upgrades and unified assembly versioning across all components.

### Highlights & Improvements

- **Windows Setup installer with in-place upgrades (`build/sutra-revit-mcp.iss`):** detects previous Sutra (`v1.0.x`) and legacy SCIO Revit MCP installations, stops idle `scio-revit-mcp.exe` processes, cleans stale server/add-in folders and legacy manifests (`Scio.addin`, `.previous`, `.installing`), and updates every installed Autodesk Revit version (`2023–2027`) cleanly in place.
- **Unified version reporting (`RevitBridgeApp`, `McpStdioHost`, `TelemetryTool`):** `scio_health`, `scio_target`, MCP `initialize`, **Acerca de Sutra**, and opt-in telemetry now read the canonical assembly version directly from `Directory.Build.props` (`1.1.0`) instead of hardcoded placeholders.
- **Reproducible release packager (`build/pack-release.ps1`):** runs unit/IPC tests, publishes the self-contained `win-x64` MCP server, compiles per-year Revit `2023–2027` add-ins, builds `sutra-revit-mcp-1.1.0-setup.exe` + portable `.zip`, and writes `SHA256SUMS.txt`.

## v1.0.1 (2026-11-26)

Patch release fixing tool discovery, missing tool packs, and Revit Ribbon UX.

### Fixes & Improvements

- **Lazy remote catalog hydration (`Scio.Server`):** `DispatchAsync`, `scio_code_mode`, `scio_list_tools`, `scio_describe_tool`, `scio_target`, and `resources/read` now automatically hydrate the remote Revit tool catalog whenever a live Revit session appears or changes — eliminating the stale 20-tool state when the MCP client starts before Revit.
- **All 10 tool packs enabled (`ToolPackResolver`):** registered missing `modeling` (32+ tools), `interop` (12), `cad_ifc` (8), and `iso19650` (6) packs in `Dependencies`, unlocking all **168 visible tools** (including `scio_create_elements` and `scio_create_family`).
- **Bilingual ES/EN search in `scio_list_tools` & `scio.search()`:** wired `BimSearchIndex` with added furniture (`mobiliario`/`furniture`), level (`nivel`/`level`), and placement (`colocar`/`place`) synonym groups.
- **Revit Ribbon icons, branded dialogs & About window (`Scio.Revit.Ui`):** added crisp WPF vector icons (`16×16` and `32×32`) for every button, upgraded status/pause/Python dialogs to `ScioDialog` (Light/Dark Revit theme aware), and added a dedicated **Acerca de Sutra** window.
- **Installer (`install.ps1`):** cleans legacy manifests/payloads and builds + deploys per Revit year (2023–2027).

## v1.0.0 (2026-11-24)

First public **Clean-Room** release of **Sutra — Revit MCP** (`mpomav/sutra-revit-mcp`), supporting **Autodesk Revit 2023–2027** across **9 modular domains** and **130 verified tools**.

### Highlights

- **100% Clean-Room Modular Architecture:** built from scratch with `Scio.Abstractions`, `Scio.Ipc`, `Scio.Server`, `Scio.Revit.Host`, `Scio.Revit.Sdk`, `Scio.Revit.Ui`, `Scio.Revit.Python`, and 9 domain modules (`CoreRead`, `ScioNative`, `Modeling`, `Documentation`, `AuditQa`, `Mep`, `Structure`, `CadIfc`, `IsoInterop`). Verified in [PROVENANCE.md](PROVENANCE.md).
- **Hardened Local Code Mode by default (`SCIO_SCHEMA_MODE=codemode`):** exposes 4 meta-tools with on-demand `scio_list_tools` / `scio_describe_tool` and a fail-closed JS sandbox (`read_only: true` default, strict step/memory/timeout ceilings, zero raw Python access).
- **Local-first SQLite analytics:** `scio_query_local`, `scio_report`, `scio_batch_audit`, `scio_progress_takeoff`, and `scio_suggest_workflow` run locally in `Scio.Server` without blocking Revit's UI thread.
- **Strictly Opt-In Telemetry (`scio_telemetry`):** OFF by default (`telemetry_opt_in: false`). When explicitly enabled by the owner, records anonymous tool counts, timings, schema mode, 2-letter OS region, and version — never IPs, file paths, or model content.
- **Sutra Ribbon & Identity:** native **Sutra** tab in Revit 2023–2027 (`net48`, `net8.0-windows`, `net10.0-windows`), official Nepali abstract icon, and CLI epigraphs (`--marco`, `--scio`, `--filosofia`).
