# Sutra — Suite MCP Local-First para Ingeniería y Construcción (Revit · Civil 3D · Navisworks · Power BI)

> **Modelamos como quienes ya construyeron.**  
> **100% local-first · Clean-room · Apache-2.0 · Desarrollado por Marco Poma · SCIO DC (Lima, Perú)**

---

## El problema real en proyectos BIM e infraestructura

Hoy la mayoría de equipos BIM en LATAM pierden horas repitiendo tareas mecánicas entre **Revit, AutoCAD, Civil 3D, Navisworks y Power BI**:
- Exportar tablas a Excel a mano en cada **fecha de corte**.
- Montar scripts frágiles de Dynamo + Python + PostgreSQL solo para sacar una **Curva S**.
- Revisar cientos de parámetros faltantes, nomenclatura ISO 19650 y *clashes* de coordinación sin trazabilidad.
- Conectar asistentes de IA con prototipos inseguros que exponen servidores HTTP locales o saturan el contexto con cientos de herramientas sin control.

---

## Qué es Sutra

**Sutra** es el puente **Model Context Protocol (MCP)** de grado de producción que conecta **Claude Desktop, Claude Code, Cursor, Codex, Windsurf o ChatGPT** directamente con tus sesiones vivas de Autodesk en Windows — **sin que tus modelos salgan jamás de tu PC**.

| Plataforma | Cobertura en Sutra | Capacidades clave |
| --- | --- | --- |
| **Autodesk Revit** | **2023 – 2027** (130+ tools) | Lectura masiva in-process, auditoría QA/parámetros, modelado transaccional (`dry_run → commit → re-read`), documentación, MEP, estructuras, CAD/IFC, ISO 19650. |
| **AutoCAD & Civil 3D** | **2023 – 2027** (20 tools) | Superficies TIN/Grid, alineamientos, **perfiles longitudinales (`profiles_csv`)**, **corredores y regiones (`corridors_csv`)**, redes de tuberías, Property Sets, progresivas/desfases, dibujo paramétrico vial y LandXML. |
| **Navisworks Manage** | **2025 – 2027** (6 tools) | Contexto NWD/NWF, **Clash Detective** (resumen, resultados y export CSV), **Viewpoints** (listar y activar), **Selection/Search Sets**, propiedades y búsqueda de elementos. |
| **BI Local & Power BI** | **SQLite integrado (`scio_local.db`)** | Etiquetado de **fechas de corte**, vistas SQL en **modelo estrella**, cálculo de **Curva S** (avance real vs. programado) y exportación en 1 clic (`scio_bi_export`) de CSVs + medidas **DAX** + bitácora JSON listos para Power BI Desktop. |

---

## Por qué Sutra es arquitectura de producción (y no un prototipo de curso)

1. **Seguridad local-first real:** Comunicación exclusiva por **Windows Named Pipes** con ACL por SID de usuario (`PipeOptions.CurrentUserOnly` / `PipeSecurity`) y token de sesión. Cero puertos HTTP expuestos. Cero subida de modelos a la nube.
2. **Honestidad transaccional (`rehearse → commit → re-read`):** Toda escritura tipada arranca en `dry_run: true`, exige confirmación explícita, ejecuta dentro de `Transaction` y vuelve a leer el modelo después del commit para verificar el resultado real.
3. **Code Mode + Prompts nativos MCP:** En vez de ahogar al LLM con 150+ esquemas a la vez, Sutra arranca en `Code Mode` (4 meta-tools + sandbox JS aislado `read_only` por defecto) y expone **Prompts MCP nativos** (`prompts/list`, `prompts/get`) para lanzar flujos completos en 1 clic:
   - `sutra_audit_missing_params` — Auditoría QA de parámetros faltantes con plan `dry_run`.
   - `sutra_takeoff_cutoff` — Ciclo completo de fecha de corte, metrado, delta y Curva S.
   - `sutra_c3d_corridor_audit` — Inspección de corredores, superficies, perfiles y Property Sets.
   - `sutra_qa_presync` — Revisión integral pre-sincronización.
   - `sutra_bi_powerbi_package` — Exportación de paquete estrella Power BI + DAX.
4. **Analítica sin infraestructura pesada:** Todo metrado, censo o exportación Civil 3D/Navisworks se ingesta automáticamente en **SQLite local (`scio_local.db`)**. No necesitas instalar PostgreSQL, pgAdmin ni mantener pipelines de pandas para alimentar Power BI.
5. **100% Clean-Room y neutral por diseño:** Código fuente propio bajo Apache-2.0 ([PROVENANCE.md](../PROVENANCE.md) + invariantes de higiene y seguridad en CI vía `build/audit-clean-room.ps1`), cero estándares hardcodeados (las reglas de nomenclatura y QA entran por parámetro o esquema configurable).
6. **Aprobación rápida con TI:** Documentación lista para equipos de seguridad en [docs/SECURITY-IT-ONEPAGER.md](SECURITY-IT-ONEPAGER.md), cobertura real desde **Revit 2023 hasta 2027** (sin depender de migrar a 2027) y sin suscripciones cautivas a *wrappers* propietarios.

---

## Flujo estrella: de Civil 3D / Revit a Power BI en 4 comandos

```text
1. scio_metrado_partidas  /  scio_c3d_export (corridors_csv, profiles_csv)
          │  (ingesta automática in-process a SQLite local)
          ▼
2. scio_bi_export (operation: "tag_cutoff", cutoff_date: "2026-12-01", planned_pct: 65)
          │
          ▼
3. scio_progress_takeoff  +  scio_bi_export (operation: "scurve")
          │
          ▼
4. scio_bi_export (operation: "export_powerbi")
   └── %USERPROFILE%\.scio\salidas\bi_powerbi_*\
       ├── fact_metrados.csv
       ├── dim_partidas.csv
       ├── dim_cortes.csv
       ├── curva_s.csv
       ├── medidas_avance.dax
       └── bitacora_corte.json
```

---

## Instalación rápida (Windows)

```powershell
# 1. Instalar Sutra desde GitHub Releases (o compilar desde fuente)
#    https://github.com/mpomav/sutra-revit-mcp/releases/latest

# 2. Conectar tu cliente de IA (ejemplo: Claude Code)
claude mcp add --scope user scio-revit -- "%LOCALAPPDATA%\Programs\Scio\MCP\server\scio-revit-mcp.exe"
```

Una vez conectado, escribe en tu asistente:
- *"Verifica las sesiones activas de Revit, Civil 3D y Navisworks con `scio_target`."*
- *"Ejecuta el prompt `sutra_takeoff_cutoff` para el corte de este mes y genera el paquete de Power BI."*
- *"Lista los clashes activos en Navisworks y expórtalos a CSV."*

---

## Licencia y contacto

- **Repositorio:** https://github.com/mpomav/sutra-revit-mcp
- **Licencia:** Apache-2.0 (uso libre, auditable y extensible en empresas y proyectos)
- **Autor:** Marco Poma · SCIO DC (Grupo POVA · Lima, Perú)
