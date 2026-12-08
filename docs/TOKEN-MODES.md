# Guía de modos de contexto / AI Context Modes — Sutra v1.5+

**Sutra** reúne **190+ herramientas Clean-Room** en un solo servidor MCP multi-host (**143** en módulos de Revit + Python/C#, **19** en AutoCAD/Civil 3D, **8** en Navisworks Manage y **22** herramientas locales/servidor de SQLite, BI, reportes y orquestación).

En modo `full`, incluso **sin abrir Revit**, anunciar 50 esquemas ya ocupa **~50 KB (~12 500–15 200 tokens)**; y con Revit conectado (~192 herramientas), anunciar todo el catálogo supera los **~105–115 KB (~26 000–35 000 tokens)** en el arranque, provocando **degradación de selección de herramientas** (*tool selection degradation*).

**Sutra** resuelve esto arrancando por defecto en **`codemode`**, manteniendo una carga inicial **constante O(1) de 3 692 bytes (~923–1 119 tokens)** en `initialize` + `tools/list` y **213 bytes** en `resources/list` (gracias a *MCP Resource Templates*), sin importar cuántos hosts o herramientas estén conectados:

![Comparación de carga inicial de contexto de Sutra v1.5+](assets/token-comparison.svg)

## Medición real sobre `scio-revit-mcp.exe` (`v1.5.2+`)

Medido directamente por stdio (`initialize` + `tools/list` + `resources/list` + `resources/templates/list`, UTF-8):

| Modo (`SCIO_SCHEMA_MODE`) | Herramientas en `tools/list` | `initialize` | `tools/list` | Total arranque (`init` + `tools`) | Tokens estimados* | `resources/list` |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **`codemode`** *(por defecto)* | 4 | 245 B | 3 447 B | **3 692 B** | **~923 – 1 119** | **213 B** (O(1) + 2 templates: 452 B) |
| **`facade`** | 4 | 245 B | 1 854 B | **2 099 B** | **~525 – 636** | **213 B** (O(1) + 2 templates: 452 B) |
| **`full`** *(sin Revit abierto)* | 50 | 245 B | 49 926 B | **50 171 B** | **~12 543 – 15 203** | 8 474 B (51 recursos) |
| **`full`** *(Revit conectado, ~192 tools)* | ~192 | 245 B | ~105–115 KB | **~105–115 KB** | **~26 000 – 35 000** | ~30 KB (~193 recursos) |

*\*Rango estimado entre 4.0 bytes/token (texto estándar) y 3.3 bytes/token (JSON denso). `prompts/list` (6 flujos guiados, 2 522 B) solo alimenta el menú `/` del cliente MCP y no entra al contexto inicial hasta invocarse.*

### Evolución del ahorro entre versiones

| Versión | Catálogo total | `codemode` (`init` + `tools`) | `full` *(sin Revit)* | Ahorro vs `full` *(con Revit)* |
| --- | --- | ---: | ---: | ---: |
| **v1.0.0** | 130 tools (solo Revit) | 3 114 B | 4 476 B (9 tools) | ~95% |
| **v1.2.0 – v1.4.0** | ~175 tools (+ AutoCAD/Civil 3D) | 3 341 B | 37 395 – 43 220 B | ~96% |
| **v1.5.0 – v1.5.2+** | **192 tools** (+ Navisworks, BI, Firm Brain) | **3 692 B** | **50 171 B (50 tools)** | **~96.5% – 97%** |

El catálogo creció casi un **50%** en 5 versiones mayores, mientras `codemode` aumentó solo **+578 B (~150 tokens)** por los parámetros multi-host de `scio_target` y `trace_mode` en `scio_code_mode`.

---

## Cómo ahorra tokens en arranque y en ejecución

1. **Descubrimiento bajo demanda:** expone **`scio_list_tools`** y **`scio_describe_tool`** para consultar el catálogo y el esquema JSON exacto solo de las herramientas que necesita la tarea.
2. **Resource Templates O(1) (`resources/templates/list`):** en `codemode` y `facade`, `resources/list` ya no enumera cada contrato de herramienta (bajó de **8 960 B** a **213 B** sin Revit, y de **~30 KB** a **213 B** con Revit). Cualquier contrato sigue accesible vía `resources/read` sobre el template `scio://contract/tools/{name}`.
3. **Orquestación en un turno (`scio_code_mode`):** ejecuta scripts cortos en un **sandbox JS local sin dependencias** (`CodeModeEngine`, `read_only: true` por defecto, límites estrictos de memoria, pasos y timeout) y devuelve solo el resultado compacto. Con `trace_mode: "none"` o `"errors"` evita devolver trazas largas en corridas por lotes.
4. **Solo herramientas tipadas:** bloquea `scio_call_tool`, `scio_execute_python`, `scio_execute_csharp`, `scio_promote_script` y llamadas recursivas dentro del sandbox.

---

## Cómo cambiar de modo

- **Variable de entorno (prioridad máxima):** `SCIO_SCHEMA_MODE=codemode` | `facade` | `full`.
- **Archivo local:** `%USERPROFILE%\.scio\settings.json` con `"schema_mode": "codemode"` (o `"facade"`, `"full"`).
