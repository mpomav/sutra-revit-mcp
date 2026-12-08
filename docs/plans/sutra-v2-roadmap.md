# Sutra v2.0 — Plan Maestro Consolidado (Comunidad, Adopción y Rigor Verificable)

**Estado:** Borrador activo (post `v1.6.0 — Muro de Contención`)  
**Principios rectores:** 100% clean-room (Apache-2.0), local-first (0 puertos HTTP/CORS abiertos), organización-neutral, honestidad transaccional (`dry_run → commit → re-read`), y afirmaciones respaldadas por benchmarks reproducibles.

---

## 1. Visión de v2.0

`v1.x` construyó la base: 190+ herramientas en 3 hosts (Revit 2023–2027, AutoCAD/Civil 3D 2023–2026, Navisworks 2025–2027), `Code Mode` O(1) (~97% ahorro de tokens), auditoría SHA-256, *Firm Brain* y BI/Web Bundles.

**Sutra v2.0** da el salto de *"puente MCP de herramientas"* a **plataforma abierta, verificable y operable por todo el equipo BIM**, estructurada en 6 pilares priorizados por impacto real en comunidad y adopción:

1. **Confianza, Seguridad y Evidencia Verificable (Base Pública)**
2. **Protocolo MCP Moderno con Negociación de Capacidades**
3. **UX Operativa: Dockable Pane en Revit + Recetas Deterministas (0 tokens)**
4. **Ecosistema Abierto Cross-Host (`IHostAdapter`, Navisworks↔Revit+BCF, IFC/IDS offline)**
5. **Performance Guiada por Datos (Telemetría + `System.Text.Json`)**
6. **Comunidad, Estándares Abiertos y Gobernanza (Firm Brain RNE/ISO, `CONTRIBUTING.md`)**

---

## 2. Fases de Ejecución

### Fase 0 — Confianza, Firma y Evidencia Verificable *(prerequisito de v2.0)*
- **Firma digital Authenticode:** postular a **SignPath Foundation** (gratuito para OSS Apache-2.0 con build reproducible en GitHub Actions). Firmar instalador y todas las `.dll` de Revit, CAD y Navisworks para eliminar el error `0x800711C7` (Smart App Control / WDAC).
- **Default seguro al instalar:** arrancar en `PermissionProfile.ReadOnly` hasta que el usuario elija en un **diálogo de 1 clic en el primer arranque** (*Solo lectura* / *Escritura segura*).
- **Higiene documental open-source:**
  - Crear `CONTRIBUTING.md` aclarando que el **core se mantiene bajo SCIO DC** y documentando cómo contribuir **Recetas** y **packs de Firm Brain** (en repo separado `sutra-standards`).
  - Actualizar `PROVENANCE.md` a la realidad actual (190+ herramientas, `Scio.Cad`, `Scio.Navisworks`, 22 herramientas de `Scio.Server`).
  - Documentar claramente el límite de seguridad entre `CodeModeEngine` (sandbox JS fuera de proceso en `Scio.Server`) y `scio_execute_python` / `scio_execute_csharp` (in-process en Revit, bloqueados en `Code Mode`, requieren `UnsafeCode`).
- **Benchmark público reproducible (`evals/`):**
  - 15–25 tareas BIM reales sobre los **Autodesk Sample Models** (sin problemas de confidencialidad).
  - Métricas automatizadas por release: tasa de éxito, llamadas a herramientas, tokens totales y tiempo.
  - Página de *"Afirmaciones Verificables"* enlazando cada cifra del `README` al eval que la reproduce.

### Fase 1 — Protocolo MCP v2 (con degradación elegante) + Telemetría de Decisión
- **Actualizar `McpStdioHost` a la especificación MCP más reciente** con negociación de `clientCapabilities` en `initialize`:
  - **Soporte universal inmediato:** `notifications/progress` (conectado a `AsyncJobManager`, `scio_batch_queue`, `scio_export_mesh`, auditorías largas), `notifications/cancelled` (cancelación cooperativa), y `structuredContent` / `outputSchema`.
  - **Soporte negociado con fallback automático:** `elicitation` (confirmación interactiva en clientes compatibles; fallback al token `dry_run` actual en los demás) y **MCP Apps** (reutilizando vistas HTML/Web Bundle en clientes compatibles; fallback a JSON/resumen).
- **Rollback / Checkpoints de sesión:** agrupar y etiquetar transacciones ejecutadas por un agente en `scio_audit_log` para deshacer en bloque una sesión si el usuario lo pide.
- **Decisión cerrada por telemetría real (4,850 llamadas / 462 lotes, 2026-11-24 a 2026-12-08):**
  - **Descartado el índice vivo con `DocumentChanged`:** `scio_model_scan` promedia **564 ms** (máx. 1.45 s), `scio_query_model` **62 ms**, `scio_list_elements` **663 ms** (p90 427 ms), `scio_cad_texts` **70 ms**, `scio_cad_entities` **471 ms**. Las lecturas NO son el cuello de botella.
  - **Prioridad real de performance y confiabilidad:**
    1. Bajar la tasa de fallo de **`scio_code_mode`** (**66.0% OK** — 474 fallos en 1,394 llamadas, con 41 lotes ≥ 29 s y picos de 120 s) mejorando firmas/mensajes de error accionables y progreso en streaming.
    2. Dar soporte de `notifications/progress` a operaciones realmente largas detectadas: `scio_code_mode` (hasta 120 s), `scio_export_excel_csv` (avg 4.1 s, máx. 83 s), `scio_transform_elements` (máx. 32.7 s), `scio_capture_view` (avg 2.1 s, máx. 6.8 s).
    3. Corregir herramientas con alta tasa de error real: `scio_open_document` (0% OK en 20 llamadas), `scio_plan_from_image` (50% OK en 92), `scio_file_info` (63.6% OK en 22), `scio_audit_model` (70.4% OK en 27).
    4. Migrar hot paths de `Scio.Server` / `Scio.Ipc` a `System.Text.Json` + Source Generators (estabilidad y memoria en `.NET 8/10`).

### Fase 2 — UX que Masifica Uso: Dockable Pane + Recetas Verificadas
- **Dockable Pane en Revit ("Sutra Control Center"):**
  - Monitor en vivo de cola de comandos y estado del agente.
  - Bandeja visual de aprobación para `SafeWrite` (ver resumen del `dry_run` y pulsar **Aprobar / Rechazar** sin salir de Revit).
  - Historial de auditoría de la sesión con botón de selección/aislamiento de elementos afectados.
- **Recetas deterministas (Playbooks sin LLM):**
  - Formato declarativo/JS versionado (`.sutra-recipe.json` con hash SHA-256) ejecutable en **1 clic desde el Dockable Pane o por CLI**, gastando **0 tokens** y registrando trazabilidad completa en `scio_audit_log`.
  - Habilitar repositorio/carpeta de recetas comunitarias revisables.
- **Paridad de UI en AutoCAD/Civil 3D y Navisworks:** selector de perfil (`ReadOnly` / `SafeWrite`) y estado visible de conexión consistente en los 3 hosts.
- **Ergonomía de `Code Mode` v2:** firmas compactas tipo TypeScript/JSDoc en `scio_describe_tool` y utilidades estándar en el sandbox (paginación, agrupación de metrados, conversión `mm ↔ ft`).

### Fase 3 — Ecosistema Cross-Host e Interoperabilidad Estándar
- **IPC v2 unificado (`IHostAdapter` + `HostSessionRegistry` único, interno SCIO DC):**
  - Unificar el registro/descubrimiento hoy separado entre Revit, AutoCAD/Civil 3D y Navisworks bajo un contrato limpio y mantenible internamente (sin sobre-diseñar un SDK público prematuro mientras el core siga bajo SCIO DC).
- **Flujo Navisworks ↔ Revit + BCF (`.bcfzip`):**
  - Leer clashes en Navisworks (`scio_navis_clashes`), resolver `UniqueId`/`ElementId` en Revit, encuadrar *Section Box*, proponer/aplicar corrección con `dry_run` y exportar/actualizar incidencias en BCF.
- **Flujo Civil 3D ↔ Revit:**
  - Transferencia trazable de alineamientos, progresivas/offsets y coordenadas compartidas hacia emplazamiento u obras de arte.
- **Auditoría IFC + buildingSMART IDS offline en `Scio.Server`:**
  - Validar `.ifc` contra reglas `.ids` e ISO 19650 sin requerir licencia/sesión de Revit abierta.
- **Firm Brain comunitario (repo separado `sutra-standards`):**
  - Packs abiertos y versionados de estándares (p. ej. criterios **RNE Perú** e **ISO 19650**) alojados en un repositorio dedicado, sincronizables desde Git o carpeta read-only con verificación de hash.

---

## 3. Fuera de Alcance Inicial (Postergado por Prioridad)
- **Índice vivo por `DocumentChanged`:** condicionado a que telemetría + perfilado en modelo grande demuestren necesidad real (evita riesgo de metrados desincronizados).
- **Instalador `.msi` silencioso para GPO/Intune:** baja prioridad bajo enfoque comunidad; se reactiva si surge demanda corporativa concreta.
- **Renombrado disruptivo de prefijos `scio_*` → `sutra_*`:** mantener retrocompatibilidad de nombres de herramienta (o aliases limpios) para no romper prompts, scripts ni recetas existentes.

---

## 4. Decisiones Cerradas para Sutra v2.0

1. **Firma digital:** Postular a **SignPath Foundation** (gratis para OSS Apache-2.0 con build reproducible en GitHub Actions).
2. **Modelos públicos para el benchmark (`evals/`):** Usar los **Autodesk Sample Models**.
3. **Modelo de contribuciones externas:** Core mantenido por **SCIO DC** por ahora; contribuciones externas abiertas para **Recetas** y **packs de Firm Brain**.
4. **Packs abiertos de Firm Brain (RNE / ISO 19650):** Alojados en un **repositorio separado** (p. ej. `sutra-standards`).
5. **Perfil por defecto al instalar:** Arranque en `ReadOnly` + **diálogo de 1 clic** en el primer inicio (*Solo lectura* / *Escritura segura*).
6. **Telemetría actual (Pilar 2 — CERRADO CON DATOS):** Analizadas **4,850 llamadas** (`telemetry.jsonl`). Las lecturas son rápidas (`scio_model_scan` 564 ms, `scio_query_model` 62 ms, `scio_list_elements` 663 ms) → **se descarta el índice vivo con `DocumentChanged`**. El foco real pasa a **confiabilidad de `scio_code_mode` (66% OK)**, **`notifications/progress`** para operaciones de 20–120 s, y corrección de herramientas con alta tasa de error (`scio_open_document`, `scio_plan_from_image`, `scio_file_info`, `scio_audit_model`).
