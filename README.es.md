<p align="center">
  <img src="docs/assets/sutra-icon.svg" alt="Sutra — Icono de hilo sagrado nepalí" width="112" height="112" />
</p>

<h1 align="center">Sutra — Revit MCP</h1>

<p align="center">
  <strong>Puente MCP modular, clean-room y local-first para Autodesk Revit 2023–2027</strong><br/>
  Desarrollado desde cero por <strong>Marco Poma · SCIO DC</strong> (Grupo POVA, Lima, Perú — <em>modelamos como quien ya construyó</em>)
</p>

<p align="center">
  <strong>Español</strong> · <a href="README.md"><strong>English</strong></a>
</p>

<p align="center">
  <a href="https://github.com/mpomav/sutra-revit-mcp/releases/latest"><img src="https://img.shields.io/github/v/release/mpomav/sutra-revit-mcp?label=release&color=E06400" alt="Release" /></a>
  <img src="https://img.shields.io/badge/Revit-2023%E2%80%932027-0696D7" alt="Revit 2023-2027" />
  <img src="https://img.shields.io/badge/herramientas-190%2B%20clean--room-1F9D68" alt="190+ herramientas clean-room" />
  <img src="https://img.shields.io/badge/Code%20Mode-por%20defecto-E06400" alt="Code Mode por defecto" />
  <a href="PROVENANCE.md"><img src="https://img.shields.io/badge/arquitectura-modular%20clean--room-6E56CF" alt="Arquitectura modular clean-room" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/licencia-Apache--2.0-blue" alt="Apache-2.0" /></a>
</p>

---

**Sutra** *(del nepalí/sánscrito **Sutradhara** — el maestro constructor que sostiene el hilo de replanteo)* es un **servidor MCP y add-in clean-room modular para Autodesk Revit 2023–2027** que conecta asistentes de IA (**Claude Desktop, Claude Code, Codex, Cursor, Windsurf, ChatGPT Work**) con una sesión viva de Revit en Windows.

Construido desde cero con **190+ herramientas verificadas** (**143** en módulos de Revit + Python/C#, **19** en AutoCAD/Civil 3D, **8** en Navisworks Manage y **22** herramientas locales/servidor — ver [PROVENANCE.md](PROVENANCE.md)).

### Por qué Sutra está diseñado distinto

1. **Seguridad transaccional (`ensayo → commit → relectura`):** toda escritura tipada arranca en `dry_run: true`, se ejecuta dentro de una transacción de Revit y verifica el resultado post-commit directamente sobre el modelo.
2. **C# in-process + SQLite local para el cuello de botella real de Revit:** los censos y metrados pesados corren en proceso dentro de Revit, escriben CSVs locales y se indexan en SQLite (`scio_query_local`, `scio_progress_takeoff`, `scio_report`, `scio_batch_audit`) sin saturar el chat.
3. **Contexto limpio sin degradación de herramientas (`Code Mode` por defecto):** exponer más de 100 esquemas a la vez satura el contexto inicial y degrada la precisión del LLM al elegir herramienta. **Sutra** arranca en **Code Mode** (`SCIO_SCHEMA_MODE=codemode`), exponiendo 4 meta-herramientas con `scio_list_tools` / `scio_describe_tool` bajo demanda y un sandbox JS local endurecido (`read_only: true` por defecto, límites estrictos de memoria/pasos/tiempo y bloqueo total de Python crudo).

### Comparativa arquitectónica

| Capacidad | Sutra (MCP Local-First) | MCP oficial ligado a 2027+ | Wrappers IA en la nube |
| --- | --- | --- | --- |
| **Cobertura de versiones** | **Revit 2023 – 2027** (+ Civil 3D y Navisworks) | Solo Revit 2027+ | Variable / dependiente de nube |
| **Libertad de cliente IA** | **Cualquier cliente MCP** (Claude, Codex, Cursor, etc.) | Ligado a asistente propietario | Encerrado en el chat del wrapper |
| **Lógica componible / sandbox** | **`Code Mode` JS endurecido** + Python/C# bajo autorización | Sin ejecución de código | Prompts opacos en servidor tercero |
| **QA transaccional y auditoría** | **`dry_run → commit → re-read`** + `audit_log` local | Limitado | Escrituras sin verificación post-commit |
| **Seguridad para TI** | **0 puertos abiertos**, Named Pipes (ACL SID), 100% local | Dependiente de nube | Envía contexto del modelo a SaaS tercero |

> ¿Necesitas aprobación de TI corporativo? Comparte [docs/SECURITY-IT-ONEPAGER.md](docs/SECURITY-IT-ONEPAGER.md).

---

## Carga inicial de contexto y modos de IA

![Comparación de carga inicial de contexto de Sutra](docs/assets/token-comparison.svg)

Cambia entre **`codemode`** *(por defecto)*, **`facade`** y **`full`** mediante `SCIO_SCHEMA_MODE` o `%USERPROFILE%\.scio\settings.json` (`"schema_mode"`). Guía completa: [docs/TOKEN-MODES.md](docs/TOKEN-MODES.md).

---

## Arquitectura Clean-Room Modular (190+ herramientas)

| Capa / Módulo | Rol |
| --- | --- |
| **`Scio.Abstractions`** | Contratos `[ScioTool]` por atributos, generación de JSON Schema por reflexión y sobres de verificación estandarizados. |
| **`Scio.Ipc`** | Transporte por Named Pipes de Windows endurecido con `PipeOptions.CurrentUserOnly` (`.NET 8/10`) y ACL `PipeSecurity` por SID de usuario (`.NET 4.8`), con cancelación, timeouts y cola FIFO. |
| **`Scio.Server`** | Host MCP stdio (`codemode` / `facade` / `full`), `CodeModeEngine` endurecido, analítica SQLite local (`scio_query_local`, `scio_report`, `scio_batch_audit`, `scio_progress_takeoff`), recomendador (`scio_suggest_workflow`) y telemetría opt-in (`scio_telemetry`, **OFF por defecto**). |
| **`Scio.Revit.Host` y `Sdk`** | Add-in multi-target (`net48` para 2023–2024, `net8.0-windows` para 2025–2026, `net10.0-windows` para 2027) con carga dinámica de módulos. |
| **`Scio.Revit.Ui`** | Pestaña nativa **Sutra** en Revit, tema unificado (`ScioTheme`) y utilidades de conexión IA. |
| **9 Módulos de Dominio (118 tools)** | `CoreRead` (22), `ScioNative` (11), `Modeling` (19), `Documentation`, `AuditQa`, `Mep`, `Structure`, `CadIfc`, `IsoInterop`. |
| **`Scio.Revit.Python`** | Escape hatch aislado de IronPython (deshabilitado por defecto, solo bajo autorización del propietario). |

---

## Instalación y compilación (Windows · Revit 2023–2027)

Cierra todas las sesiones de Autodesk Revit antes de instalar.

### Desde el instalador oficial (recomendado)
Descarga `sutra-revit-mcp-1.6.0-setup.exe` desde [GitHub Releases](https://github.com/mpomav/sutra-revit-mcp/releases/latest) y ejecútalo. El instalador detecta y actualiza automáticamente instalaciones previas de Sutra/SCIO en todas las versiones de Revit instaladas (`2023–2027`).

### Compilar desde código fuente
```powershell
git clone https://github.com/mpomav/sutra-revit-mcp.git
cd sutra-revit-mcp
powershell -ExecutionPolicy Bypass -File .\build\build-all.ps1
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

### Conectar tu cliente IA
```powershell
# Claude Code
claude mcp add --scope user scio-revit -- "C:\Users\<tu_usuario>\AppData\Local\Programs\Scio\MCP\server\scio-revit-mcp.exe"
```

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
     - `%LOCALAPPDATA%\Programs\Scio\MCP\`
3. **Instalación desde el `.zip` portable (bloqueo de descarga de Internet / MOTW):**
   - Ejecuta en PowerShell para desbloquear los archivos extraídos y vuelve a abrir Revit:
     ```powershell
     Get-ChildItem "$env:APPDATA\Autodesk\Revit\Addins\*\Scio" -Recurse -ErrorAction SilentlyContinue | Unblock-File
     Get-ChildItem "$env:LOCALAPPDATA\Programs\Scio\MCP" -Recurse -ErrorAction SilentlyContinue | Unblock-File
     ```

---

## Privacidad, seguridad y procedencia Clean-Room

- **100 % local:** tus modelos de Revit nunca salen de tu máquina.
- **Code Mode endurecido:** `read_only: true` por defecto, bloqueo de `scio_call_tool` y Python crudo, con límites estrictos de pasos, memoria y tiempo.
- **Telemetría opt-in (`scio_telemetry`):** **apagada por defecto** (`telemetry_opt_in: false`). Solo si el dueño la activa registra conteos anónimos de herramientas, tiempos, modo de esquema, región ISO-2 y versión — nunca IPs, rutas ni contenido del modelo.
- **Auditoría Clean-Room:** verificada con 0 % de reutilización de código de terceros en [PROVENANCE.md](PROVENANCE.md) y `build/audit-clean-room.ps1`.

---

## Licencia

Apache-2.0 — ver [LICENSE](LICENSE) y [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
Copyright 2026 **Marco Poma · SCIO DC** (Lima, Perú).
