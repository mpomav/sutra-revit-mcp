<p align="center">
  <img src="docs/assets/sutra-icon.svg" alt="Sutra — Icono de hilo sagrado nepalí" width="112" height="112" />
</p>

<h1 align="center">Sutra — Revit, AutoCAD/Civil 3D &amp; Navisworks MCP</h1>

<p align="center">
  <strong>Puente MCP modular, clean-room y local-first para Autodesk Revit 2023–2027, AutoCAD/Civil 3D 2023–2026 y Navisworks Manage 2025–2027</strong><br/>
  Desarrollado desde cero por <strong>Marco Poma · SCIO DC</strong> (Grupo POVA, Lima, Perú — <em>modelamos como quien ya construyó</em>)
</p>

<p align="center">
  <strong>Español</strong> · <a href="README.md"><strong>English</strong></a>
</p>

<p align="center">
  <a href="https://github.com/mpomav/sutra-revit-mcp/releases/latest"><img src="https://img.shields.io/github/v/release/mpomav/sutra-revit-mcp?label=release&color=E06400" alt="Release" /></a>
  <img src="https://img.shields.io/badge/Revit-2023%E2%80%932027-0696D7" alt="Revit 2023-2027" />
  <img src="https://img.shields.io/badge/AutoCAD%20%2F%20Civil%203D-2023%E2%80%932026-D9483B" alt="AutoCAD / Civil 3D 2023-2026" />
  <img src="https://img.shields.io/badge/Navisworks-2025%E2%80%932027-2B8A3E" alt="Navisworks 2025-2027" />
  <a href="docs/TOOLS-CATALOG.md"><img src="https://img.shields.io/badge/herramientas-206%20clean--room-1F9D68" alt="206 herramientas clean-room" /></a>
  <img src="https://img.shields.io/badge/Code%20Mode-por%20defecto%20(~97%25%20ahorro)-E06400" alt="Code Mode por defecto" />
  <a href="PROVENANCE.md"><img src="https://img.shields.io/badge/arquitectura-modular%20clean--room-6E56CF" alt="Arquitectura modular clean-room" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/licencia-Apache--2.0-blue" alt="Apache-2.0" /></a>
</p>

---

**Sutra** *(del nepalí/sánscrito **Sutradhara** — el maestro constructor que sostiene el hilo de replanteo)* es un **servidor MCP multi-host y suite de complementos clean-room para Windows** que conecta asistentes de IA (**Claude Desktop, Claude Code, Codex, Cursor, Windsurf, VS Code, ChatGPT Work**) con sesiones vivas de **Autodesk Revit (2023–2027)**, **AutoCAD / Civil 3D (2023–2026)** y **Navisworks Manage (2025–2027)**.

Construido desde cero con **206 herramientas verificadas** (**146** en módulos de Revit + Python/C#, **25** herramientas locales/servidor, **20** en AutoCAD/Civil 3D, **11** en Navisworks Manage y **4** en Microsoft Project — ver [docs/TOOLS-CATALOG.md](docs/TOOLS-CATALOG.md), [PROVENANCE.md](PROVENANCE.md) y [CHANGELOG.md](CHANGELOG.md)).

### Por qué Sutra está diseñado distinto

1. **Seguridad transaccional (`ensayo → commit → relectura`):** toda escritura tipada arranca en `dry_run: true`, se ejecuta dentro de una transacción de Revit y verifica el resultado post-commit directamente sobre el modelo.
2. **C# in-process + SQLite local + BI/Web Bundles:** los censos, metrados, avances y cortes históricos corren en proceso, se indexan en `scio_local.db` (`scio_query_local`, `scio_progress_takeoff`, `scio_report`, `scio_batch_audit`, `scio_bi_export`) y pueden exportarse a **Power BI** (esquema estrella + curva S) o a **Web Bundles autocontenidos** ([docs/WEB-BUNDLE-SCHEMA.md](docs/WEB-BUNDLE-SCHEMA.md)) sin saturar el chat.
3. **Contexto limpio O(1) sin degradación de herramientas (`Code Mode` por defecto, ~97% de ahorro):** exponer 190+ esquemas a la vez supera los 26k–35k tokens iniciales y degrada la selección de herramientas. **Sutra** arranca en **Code Mode** (`SCIO_SCHEMA_MODE=codemode`), exponiendo solo 4 meta-herramientas (**3 692 B**, ~923–1 119 tokens constantes), `resources/list` O(1) (**213 B**) con *MCP Resource Templates*, descubrimiento bajo demanda (`scio_list_tools` / `scio_describe_tool`) y un sandbox JS local endurecido (`read_only: true` por defecto, `trace_mode` configurable y bloqueo total de Python/C# crudo).
4. **Gobernanza empresarial local-first (`v1.6.0 — Muro de Contención`):** bitácora atribuible en SQLite con hashes SHA-256 (`scio_audit_log`), perfiles de estándares BIM/BEP locales (*Firm Brain*, `scio_standards`), cola batch multimodelo desatendida (`scio_batch_queue`), nomenclatura configurable N-campos (`scio_naming`), compuertas QA en procedimientos (`scio_run_procedure`) y 6 Prompts MCP guiados listos para usar.

### Comparativa arquitectónica

| Capacidad | Sutra (MCP Local-First) | MCP oficial ligado a 2027+ | Wrappers IA en la nube |
| --- | --- | --- | --- |
| **Cobertura de hosts** | **Revit 2023–2027**, **AutoCAD/Civil 3D 2023–2026**, **Navisworks 2025–2027** | Solo Revit 2027+ | Variable / dependiente de nube |
| **Libertad de cliente IA** | **Cualquier cliente MCP** (Claude, Codex, Cursor, VS Code, etc.) | Ligado a asistente propietario | Encerrado en el chat del wrapper |
| **Lógica componible / sandbox** | **`Code Mode` JS endurecido** + Python/C# bajo autorización | Sin ejecución de código | Prompts opacos en servidor tercero |
| **QA transaccional y auditoría** | **`dry_run → commit → re-read`** + `scio_audit_log` (SHA-256) | Limitado | Escrituras sin verificación post-commit |
| **Seguridad para TI** | **0 puertos abiertos**, Named Pipes (ACL SID), 100% local | Dependiente de nube | Envía contexto del modelo a SaaS tercero |

> ¿Necesitas aprobación de TI corporativo? Comparte [docs/SECURITY-IT-ONEPAGER.md](docs/SECURITY-IT-ONEPAGER.md) y [SECURITY.md](SECURITY.md).

---

## Carga inicial de contexto y modos de IA

![Comparación de carga inicial de contexto de Sutra](docs/assets/token-comparison.svg)

Cambia entre **`codemode`** *(por defecto)*, **`facade`** y **`full`** mediante `SCIO_SCHEMA_MODE` o `%USERPROFILE%\.scio\settings.json` (`"schema_mode"`). Guía completa y benchmarks por versión: [docs/TOKEN-MODES.md](docs/TOKEN-MODES.md).

---

## Uso real en producción (telemetría anónima opt-in)

![Uso real en producción de Sutra](docs/graphs/sutra-telemetry-overview.svg)

![Cobertura del catálogo Sutra por host](docs/graphs/sutra-catalog-coverage.svg)

<details>
<summary><strong>Métricas detalladas de ingeniería (confiabilidad por herramienta, latencia de Code Mode y volumen diario)</strong></summary>

<br/>

![Confiabilidad por herramienta en Sutra](docs/graphs/sutra-telemetry-reliability.svg)

![Latencia de Code Mode por lote](docs/graphs/sutra-code-mode-latency.svg)

![Volumen diario de llamadas](docs/graphs/sutra-telemetry-daily.svg)

</details>

> La telemetría está **apagada por defecto** (`telemetry_opt_in: false`) y es estrictamente anónima (conteos de herramientas, tiempos, modo de esquema, región ISO-2 y versión de Sutra — nunca IPs, rutas, nombres de archivo ni contenido del modelo).

---

## Arquitectura Clean-Room Modular (206 herramientas)

| Capa / Módulo | Rol |
| --- | --- |
| **`Scio.Abstractions`** | Contratos `[ScioTool]` por atributos, generación de JSON Schema por reflexión y sobres de verificación estandarizados. |
| **`Scio.Ipc`** | Transporte por Named Pipes de Windows endurecido con `PipeOptions.CurrentUserOnly` (`.NET 8/10`) y ACL `PipeSecurity` por SID de usuario (`.NET 4.8`), con cancelación, timeouts, límite de clientes y cola FIFO. |
| **`Scio.Server` (25 locales + 4 MS Project)** | Host MCP stdio multi-host (`codemode` / `facade` / `full`), `CodeModeEngine`, *Resource Templates* O(1), Prompts MCP, analítica SQLite (`scio_query_local`, `scio_report`, `scio_batch_audit`, `scio_progress_takeoff`), BI & Web Bundle (`scio_bi_export`), Microsoft Project `.mpp`/`.xml` (`scio_msp_*`), auditoría (`scio_audit_log`), Firm Brain (`scio_standards`), batch multimodelo (`scio_batch_queue`), nomenclatura N-campos (`scio_naming`), configurador nativo `--configure-clients` y telemetría opt-in (`scio_telemetry`, **OFF por defecto**). |
| **`Scio.Revit.Host`, `Sdk` y `Ui`** | Add-in multi-target (`net48` 2023–2024, `net8.0-windows` 2025–2026, `net10.0-windows` 2027), pestaña nativa **Sutra** en Revit con selector de perfil de permisos (`ReadOnly` / `SafeWrite` / `UnsafeCode`), watchdog de diálogos modales y alertas de actualización. |
| **9 Módulos de Revit (144 tools)** | `CoreRead`, `ScioNative`, `Modeling`, `Documentation`, `AuditQa`, `Mep`, `Structure`, `CadIfc`, `IsoInterop` (incluye exportación glTF `.glb`, vectorización Image→BIM y metrados por material). |
| **`Scio.Revit.Python` y `CSharp` (2 tools)** | Escape hatches aislados de IronPython y C# Roslyn en memoria (`.NET 8/10`), deshabilitados por defecto (`UnsafeCode`), bloqueados en Code Mode y sujetos a autorización explícita del propietario. |
| **`Scio.Cad` (20 tools)** | Complemento para **AutoCAD / Civil 3D 2023–2026** (`net48` / `net8.0-windows`): entidades/textos de alta densidad, dibujo, Property Sets, progresivas/offsets (`scio_c3d_station_offset`), perfiles y corredores. |
| **`Scio.Navisworks` (11 tools)** | Complemento para **Navisworks Manage 2025–2027** vía `SutraNavis.bundle`: contexto, clashes (`summary`/`results`/`export_csv`), viewpoints, selection sets, propiedades, búsqueda, bbox y transformaciones. |

Referencia completa herramienta por herramienta: [docs/TOOLS-CATALOG.md](docs/TOOLS-CATALOG.md).

---

## Instalación y compilación (Windows)

Cierra todas las sesiones abiertas de **Revit**, **AutoCAD / Civil 3D** y **Navisworks** antes de instalar.

### Desde el instalador oficial (recomendado)
Descarga `sutra-revit-mcp-1.6.0-setup.exe` desde [GitHub Releases](https://github.com/mpomav/sutra-revit-mcp/releases/latest) y ejecútalo. El instalador detecta y actualiza automáticamente instalaciones previas de Sutra/SCIO en **Revit (`2023–2027`)**, **AutoCAD / Civil 3D (`2023–2026`)** y **Navisworks Manage (`2025–2027`)**, y configura tus clientes MCP locales de forma segura y resistente a GPO.

### Compilar desde código fuente
```powershell
git clone https://github.com/mpomav/sutra-revit-mcp.git
cd sutra-revit-mcp
powershell -ExecutionPolicy Bypass -File .\build\build-all.ps1
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

### Conectar tus clientes IA y diagnosticar
```powershell
# Auto-configurar todos los clientes MCP detectados (Claude Desktop/MSIX, Claude Code, Cursor, VS Code, Windsurf, Codex)
& "$env:LOCALAPPDATA\Programs\Scio\MCP\server\scio-revit-mcp.exe" --configure-clients --auto-detect

# O manualmente en Claude Code
claude mcp add --scope user scio-revit -- "$env:LOCALAPPDATA\Programs\Scio\MCP\server\scio-revit-mcp.exe"

# Diagnóstico rápido de instalación, add-ins y sesiones activas
powershell -ExecutionPolicy Bypass -File .\scripts\diagnose-sutra.ps1
```

---

## Documentación clave

- [docs/TOOLS-CATALOG.md](docs/TOOLS-CATALOG.md) — Inventario completo de las **206** herramientas MCP de Sutra agrupadas por host y pack.
- [docs/TOKEN-MODES.md](docs/TOKEN-MODES.md) — Modos de contexto (`codemode`, `facade`, `full`), *Resource Templates* O(1) y benchmarks reales.
- [docs/SECURITY-IT-ONEPAGER.md](docs/SECURITY-IT-ONEPAGER.md) y [SECURITY.md](SECURITY.md) — Arquitectura de seguridad para TI corporativo.
- [docs/WEB-BUNDLE-SCHEMA.md](docs/WEB-BUNDLE-SCHEMA.md) — Esquema del paquete `export_web_bundle` para visores y micro-apps web.
- [docs/examples/](docs/examples/) — Plantillas de perfiles Firm Brain (`standard-profile.example.json`) y trabajos batch (`batch-job.example.json`).
- [CHANGELOG.md](CHANGELOG.md) — Historial completo de versiones hasta **v1.6.0 — Muro de Contención**.

---

## Solución de problemas (Troubleshooting)

### Error `0x800711C7` al abrir Revit (*«Una directiva de Control de aplicaciones bloqueó este archivo»*)

```text
System.IO.FileLoadException: Could not load file or assembly 'Scio.Revit.Ui...'
Una directiva de Control de aplicaciones bloqueó este archivo. (0x800711C7)
```

Este aviso no es un error de Sutra, sino un bloqueo de Windows 11 contra archivos `.dll` sin firma digital Authenticode. Cómo resolverlo según el tipo de equipo:

1. **PC personal con Windows 11 (*Control inteligente de aplicaciones / Smart App Control*):**
   - Abre **Seguridad de Windows** → **Control de aplicaciones y explorador** → **Configuración de Control inteligente de aplicaciones**.
   - Si está en **Activado**, cámbialo a **Desactivado**.
   - Vuelve a abrir Revit (elige **Cargar siempre** si aparece el aviso de complemento).
   - *(Nota: Windows advertirá que en compilaciones anteriores a Windows 11 25H2 no se puede volver a activar sin reinstalar el sistema).*
2. **PC corporativa administrada por TI (*WDAC / App Control for Business*):**
   - Si la opción anterior está bloqueada por políticas de la empresa, solicita a TI una exclusión para:
     - `%APPDATA%\Autodesk\Revit\Addins\<año>\Scio\`
     - `%APPDATA%\Autodesk\ApplicationPlugins\SutraCad.bundle\` y `SutraNavis.bundle\`
     - `%LOCALAPPDATA%\Programs\Scio\MCP\`
3. **Instalación desde el `.zip` portable (bloqueo de descarga de Internet / MOTW):**
   - Ejecuta en PowerShell para desbloquear los archivos extraídos y vuelve a abrir el host:
     ```powershell
     Get-ChildItem "$env:APPDATA\Autodesk\Revit\Addins\*\Scio" -Recurse -ErrorAction SilentlyContinue | Unblock-File
     Get-ChildItem "$env:APPDATA\Autodesk\ApplicationPlugins\Sutra*.bundle" -Recurse -ErrorAction SilentlyContinue | Unblock-File
     Get-ChildItem "$env:LOCALAPPDATA\Programs\Scio\MCP" -Recurse -ErrorAction SilentlyContinue | Unblock-File
     ```

---

## Privacidad, seguridad y procedencia Clean-Room

- **100 % local:** tus modelos de Revit, Civil 3D y Navisworks nunca salen de tu máquina (0 puertos TCP/HTTP abiertos).
- **Code Mode endurecido:** `read_only: true` por defecto, bloqueo de `scio_call_tool`, `scio_execute_python`, `scio_execute_csharp` y `scio_promote_script`, con límites estrictos de pasos, memoria y tiempo.
- **Bitácora de auditoría (`scio_audit_log`):** trazabilidad local por usuario, host y documento con hashes SHA-256.
- **Telemetría opt-in (`scio_telemetry`):** **apagada por defecto** (`telemetry_opt_in: false`). Solo si el dueño la activa registra conteos anónimos de herramientas, tiempos, modo de esquema, región ISO-2 y versión — nunca IPs, rutas ni contenido del modelo.
- **Procedencia Clean-Room e higiene:** registro de autoría en [PROVENANCE.md](PROVENANCE.md) más invariantes de seguridad/higiene en CI y comparación opcional de similitud por tokens normalizados en `build/audit-clean-room.ps1`.

---

## Licencia

Apache-2.0 — ver [LICENSE](LICENSE) y [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
Copyright 2026 **Marco Poma · SCIO DC** (Lima, Perú).
