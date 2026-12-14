# Sutra — Resumen de Seguridad para TI Corporativo (IT Security One-Pager)

**Producto:** Sutra — Suite MCP Local-First para Autodesk Revit (2023–2027), AutoCAD / Civil 3D (2023–2026) y Navisworks Manage (2024–2027)  
**Licencia:** Apache-2.0 · Código fuente auditable (*clean-room*, [PROVENANCE.md](../PROVENANCE.md), invariantes en CI vía `build/audit-clean-room.ps1`)  
**Desarrollador:** SCIO DC (Grupo POVA)

---

## 1. Arquitectura de Red y Privacidad de Datos

| Control | Comportamiento en Sutra |
| --- | --- |
| **Puertos HTTP / TCP abiertos** | **Ninguno (0).** Sutra nunca levanta servidores HTTP, WebSockets ni endpoints CORS. |
| **Transporte IPC local** | Exclusivamente **stdio** (cliente IA ↔ `scio-revit-mcp.exe`) y **Windows Named Pipes** (`scio-revit-mcp.exe` ↔ add-in de Autodesk) restringidos al usuario actual mediante `PipeOptions.CurrentUserOnly` (`.NET 8/10`) y ACL `PipeSecurity` por SID de Windows (`.NET 4.8`). |
| **Exfiltración de modelos (`.rvt`, `.dwg`, `.nwd`)** | **Cero.** Los modelos se procesan en memoria local. Sutra no tiene backend en la nube ni sube archivos de proyecto a servidores de terceros. |
| **Almacenamiento local** | Solo en el perfil del usuario (`%USERPROFILE%\.scio\`), incluyendo analítica SQLite local (`scio_local.db`), bitácora de auditoría y salidas exportadas. |
| **Telemetría** | **Desactivada por defecto** (`telemetry_opt_in: false`). Si el administrador decide activarla explícitamente, solo registra contadores anónimos de herramientas y versión — nunca rutas, nombres de proyecto, IPs ni datos del modelo. |

---

## 2. Control de Ejecución y Gobierno de Permisos

- **Perfiles de permisos explícitos:** `read_only`, `safe_write`, `full_write`, `unsafe_code`.
- **Honestidad transaccional (`rehearse → commit → re-read`):** Toda escritura tipada en Revit arranca con `dry_run: true` por defecto, exige confirmación explícita antes de abrir una `Transaction` de escritura y verifica el estado real del modelo tras el commit.
- **`Code Mode` endurecido por defecto (`SCIO_SCHEMA_MODE=codemode`):**
  - Expone 4 meta-herramientas en vez de 130+ esquemas, reduciendo superficie de ataque y consumo de contexto.
  - El sandbox JS local arranca en `read_only: true`, con límites estrictos de memoria, pasos y tiempo de ejecución, y bloquea invocaciones directas a Python/C# dinámico.
- **Ejecución dinámica deshabilitada por defecto:** `Scio.Revit.Python` y `Scio.Revit.CSharp` están bloqueados por defecto y requieren autorización explícita del propietario del equipo (`scio_request_python_access` / perfil `unsafe_code`).
- **Trazabilidad atribuible:** Las escrituras confirmadas se registran en `scio_local.db` (`audit_log`) asociadas al usuario de Windows, documento, herramienta y `ElementId`s afectados.

---

## 3. Rutas para Listas Blancas (WDAC / App Control for Business / AppLocker)

Sutra se instala en espacio de usuario (`PrivilegesRequired=lowest`, no requiere privilegios de administrador local):

- **Servidor MCP:** `%LOCALAPPDATA%\Programs\Scio\MCP\`
- **Add-in Revit (2023–2027):** `%APPDATA%\Autodesk\Revit\Addins\<año>\Scio\`
- **Add-in AutoCAD / Civil 3D:** `%APPDATA%\Autodesk\ApplicationPlugins\SutraCad.bundle\`
- **Add-in Navisworks Manage:** `%APPDATA%\Autodesk\ApplicationPlugins\SutraNavis.bundle\`
- **Datos y salidas locales:** `%USERPROFILE%\.scio\`

### Verificación de integridad
Cada release incluye `SHA256SUMS.txt` y soporta firma Authenticode en el pipeline de empaquetado (`build/pack-release.ps1`). Para entornos con **Smart App Control** o **WDAC**, autorizar las rutas anteriores o el certificado de firma corporativo elimina el error `0x800711C7`.

---

## English Executive Summary (for Global IT Teams)

- **Zero open network ports:** Local-only `stdio` + per-user SID-hardened Windows Named Pipes (`PipeOptions.CurrentUserOnly` / `PipeSecurity`). No HTTP/CORS listeners.
- **Zero cloud model upload:** All Revit/Civil 3D/Navisworks processing stays 100% on the workstation. Telemetry is **OFF by default**.
- **Defense-in-depth:** `dry_run: true` by default on typed writes, `read_only: true` default in `Code Mode` JS sandbox, dynamic Python/C# execution disabled by default, and per-user SQLite `audit_log`.
- **User-scope installation:** No admin privileges required; allow-list paths listed in Section 3 above.
