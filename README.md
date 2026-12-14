<p align="center">
  <img src="docs/assets/sutra-icon.svg" alt="Sutra — Nepali Sacred Thread Icon" width="112" height="112" />
</p>

<h1 align="center">Sutra — Revit, AutoCAD/Civil 3D &amp; Navisworks MCP</h1>

<p align="center">
  <strong>Clean-room, modular, local-first Model Context Protocol bridge for Autodesk Revit 2023–2027, AutoCAD/Civil 3D 2023–2026, and Navisworks Manage 2025–2027</strong><br/>
  Built from scratch by <strong>Marco Poma · SCIO DC</strong> (Grupo POVA, Lima, Peru — <em>we model like those who have already built</em>)
</p>

<p align="center">
  <a href="README.es.md"><strong>Español</strong></a> · <strong>English</strong>
</p>

<p align="center">
  <a href="https://github.com/mpomav/sutra-revit-mcp/releases/latest"><img src="https://img.shields.io/github/v/release/mpomav/sutra-revit-mcp?label=release&color=E06400" alt="Release" /></a>
  <img src="https://img.shields.io/badge/Revit-2023%E2%80%932027-0696D7" alt="Revit 2023-2027" />
  <img src="https://img.shields.io/badge/AutoCAD%20%2F%20Civil%203D-2023%E2%80%932026-D9483B" alt="AutoCAD / Civil 3D 2023-2026" />
  <img src="https://img.shields.io/badge/Navisworks-2025%E2%80%932027-2B8A3E" alt="Navisworks 2025-2027" />
  <a href="docs/TOOLS-CATALOG.md"><img src="https://img.shields.io/badge/tools-206%20clean--room-1F9D68" alt="206 clean-room tools" /></a>
  <img src="https://img.shields.io/badge/Code%20Mode-default%20(~97%25%20savings)-E06400" alt="Code Mode default" />
  <a href="PROVENANCE.md"><img src="https://img.shields.io/badge/architecture-modular%20clean--room-6E56CF" alt="Modular clean-room architecture" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache--2.0-blue" alt="Apache-2.0" /></a>
</p>

---

**Sutra** *(from the Nepali/Sanskrit **Sutradhara** — the master builder who holds the layout cord)* is a **clean-room, modular multi-host MCP server and desktop add-in suite for Windows** connecting AI assistants (**Claude Desktop, Claude Code, Codex, Cursor, Windsurf, VS Code, ChatGPT Work**) to live sessions of **Autodesk Revit (2023–2027)**, **AutoCAD / Civil 3D (2023–2026)**, and **Navisworks Manage (2025–2027)**.

Built from scratch with **206 verified tools** (**146** across Revit modules + Python/C#, **25** host-resident local/server tools, **20** for AutoCAD/Civil 3D, **11** for Navisworks Manage, and **4** for Microsoft Project — see [docs/TOOLS-CATALOG.md](docs/TOOLS-CATALOG.md), [PROVENANCE.md](PROVENANCE.md), and [CHANGELOG.md](CHANGELOG.md)).

### Why Sutra is built differently

1. **Transactional safety (`rehearse → commit → re-read`):** Typed mutating tools default to `dry_run: true`, execute inside Revit transactions, and verify post-commit state directly from the model.
2. **In-process C# + local SQLite + BI/Web Bundles:** Heavy inventories, takeoffs, and cut-off histories run in-process, index into `scio_local.db` (`scio_query_local`, `scio_progress_takeoff`, `scio_report`, `scio_batch_audit`, `scio_bi_export`), and export to **Power BI** (star schema + S-curve) or **self-contained Web Bundles** ([docs/WEB-BUNDLE-SCHEMA.md](docs/WEB-BUNDLE-SCHEMA.md)) without clogging the chat.
3. **O(1) clean context without tool-selection degradation (`Code Mode` default, ~97% savings):** Exposing 190+ tool schemas at once exceeds 26k–35k initial tokens and degrades LLM tool selection. **Sutra** defaults to **Code Mode** (`SCIO_SCHEMA_MODE=codemode`), exposing just 4 meta-tools (**3,692 B**, ~923–1,119 constant tokens), O(1) `resources/list` (**213 B**) backed by *MCP Resource Templates*, on-demand discovery (`scio_list_tools` / `scio_describe_tool`), and a hardened local JS sandbox (`read_only: true` default, configurable `trace_mode`, and zero raw Python/C# access).
4. **Local-first enterprise governance (`v1.6.0 — Muro de Contención`):** user-attributable SQLite audit log with SHA-256 hashes (`scio_audit_log`), local BIM/BEP standards (*Firm Brain*, `scio_standards`), unattended multi-model batch queue (`scio_batch_queue`), configurable N-field naming (`scio_naming`), QA procedure gates (`scio_run_procedure`), and 6 built-in MCP Prompts.

### Architectural comparison

| Capability | Sutra (Local-First MCP) | Vendor-locked / Revit 2027-only MCP | Cloud AI Wrappers |
| --- | --- | --- | --- |
| **Host coverage** | **Revit 2023–2027**, **AutoCAD/Civil 3D 2023–2026**, **Navisworks 2025–2027** | Revit 2027+ only | Varies (often cloud-bound) |
| **AI client freedom** | **Any MCP client** (Claude, Codex, Cursor, VS Code, etc.) | Tied to vendor ecosystem | Locked to wrapper's built-in chat |
| **Composable code / sandbox** | **Hardened `Code Mode` JS** + owner-gated Python/C# | No custom code execution | Opaque server-side prompts |
| **Transactional QA & audit** | **`dry_run → commit → re-read`** + `scio_audit_log` (SHA-256) | Limited | Often unverified one-shot writes |
| **IT & data privacy** | **0 open ports**, Named Pipes (SID ACL), 100% local | Cloud-dependent | Sends model context to 3rd-party SaaS |

> Corporate IT review? Share [docs/SECURITY-IT-ONEPAGER.md](docs/SECURITY-IT-ONEPAGER.md) and [SECURITY.md](SECURITY.md).

---

## Initial context footprint & AI modes

![Sutra Initial Context Footprint](docs/assets/token-comparison.svg)

Switch between **`codemode`** *(default)*, **`facade`**, and **`full`** via `SCIO_SCHEMA_MODE` or `%USERPROFILE%\.scio\settings.json` (`"schema_mode"`). Full guide & version benchmarks: [docs/TOKEN-MODES.md](docs/TOKEN-MODES.md).

---

## Real-world production usage (opt-in anonymous telemetry)

![Sutra Real-World Production Usage](docs/graphs/sutra-telemetry-overview.svg)

![Sutra Catalog Coverage by Host](docs/graphs/sutra-catalog-coverage.svg)

<details>
<summary><strong>Deep-dive engineering metrics (per-tool reliability, Code Mode latency &amp; daily volume)</strong></summary>

<br/>

![Sutra Per-Tool Reliability](docs/graphs/sutra-telemetry-reliability.svg)

![Sutra Code Mode Latency Distribution](docs/graphs/sutra-code-mode-latency.svg)

![Sutra Daily Call Volume](docs/graphs/sutra-telemetry-daily.svg)

</details>

> Telemetry is **OFF by default** (`telemetry_opt_in: false`) and strictly anonymous (tool counts, timings, schema mode, ISO-2 region, and Sutra version — never IPs, paths, file names, or model content).

---

## Clean-Room Modular Architecture (206 tools)

| Layer / Module | Role |
| --- | --- |
| **`Scio.Abstractions`** | Attribute-driven `[ScioTool]` contracts, reflection JSON Schema generation, and standardized verification envelopes. |
| **`Scio.Ipc`** | Length-prefixed Windows Named Pipes hardened with `PipeOptions.CurrentUserOnly` (`.NET 8/10`) and per-user SID `PipeSecurity` ACL (`.NET 4.8`), with cancellation, timeouts, client caps, and FIFO queuing. |
| **`Scio.Server` (25 local + 4 MS Project tools)** | Standalone multi-host MCP stdio server (`codemode` / `facade` / `full`), hardened `CodeModeEngine`, O(1) Resource Templates, MCP Prompts, local SQLite analytics (`scio_query_local`, `scio_report`, `scio_batch_audit`, `scio_progress_takeoff`), BI & Web Bundle (`scio_bi_export`), Microsoft Project `.mpp`/`.xml` (`scio_msp_*`), audit trail (`scio_audit_log`), Firm Brain (`scio_standards`), multi-model batch queue (`scio_batch_queue`), N-field naming (`scio_naming`), native `--configure-clients` CLI, and opt-in telemetry (`scio_telemetry`, **OFF by default**). |
| **`Scio.Revit.Host`, `Sdk` & `Ui`** | Multi-target Revit add-in (`net48` 2023–2024, `net8.0-windows` 2025–2026, `net10.0-windows` 2027), native **Sutra** ribbon tab with 3-tier permission profile selector (`ReadOnly` / `SafeWrite` / `UnsafeCode`), modal-dialog watchdog, and update alerts. |
| **9 Revit Domain Modules (144 tools)** | `CoreRead`, `ScioNative`, `Modeling`, `Documentation`, `AuditQa`, `Mep`, `Structure`, `CadIfc`, `IsoInterop` (including glTF `.glb` mesh export, raster Image→BIM vectorization, and per-material takeoffs). |
| **`Scio.Revit.Python` & `CSharp` (2 tools)** | Isolated IronPython and in-memory Roslyn C# (`.NET 8/10`) escape hatches — disabled by default (`UnsafeCode`), blocked inside Code Mode, and gated by explicit owner approval. |
| **`Scio.Cad` (20 tools)** | **AutoCAD / Civil 3D 2023–2026** plugin (`net48` / `net8.0-windows`): high-density entity/text readers, drafting, Property Sets, station/offset (`scio_c3d_station_offset`), profiles, and corridors. |
| **`Scio.Navisworks` (11 tools)** | **Navisworks Manage 2025–2027** plugin via `SutraNavis.bundle`: context, clashes (`summary`/`results`/`export_csv`), viewpoints, selection sets, properties, search, bbox, and model transforms. |

Full tool-by-tool reference: [docs/TOOLS-CATALOG.md](docs/TOOLS-CATALOG.md).

---

## Install & Build (Windows)

Close all running **Revit**, **AutoCAD / Civil 3D**, and **Navisworks** sessions before installing.

### From release installer (recommended)
Download `sutra-revit-mcp-1.6.0-setup.exe` from [GitHub Releases](https://github.com/mpomav/sutra-revit-mcp/releases/latest) and run it. The installer automatically detects and upgrades previous Sutra/SCIO installations across **Revit (`2023–2027`)**, **AutoCAD / Civil 3D (`2023–2026`)**, and **Navisworks Manage (`2025–2027`)**, and auto-configures your local MCP clients with GPO-safe atomic writes.

### Build from source (requires .NET SDK)
```powershell
git clone https://github.com/mpomav/sutra-revit-mcp.git
cd sutra-revit-mcp
powershell -ExecutionPolicy Bypass -File .\build\build-all.ps1
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

### Connect your AI clients & run diagnostics
```powershell
# Auto-configure all detected MCP clients (Claude Desktop/MSIX, Claude Code, Cursor, VS Code, Windsurf, Codex)
& "$env:LOCALAPPDATA\Programs\Scio\MCP\server\scio-revit-mcp.exe" --configure-clients --auto-detect

# Or manually in Claude Code
claude mcp add --scope user scio-revit -- "$env:LOCALAPPDATA\Programs\Scio\MCP\server\scio-revit-mcp.exe"

# Quick installation, add-in, and live-session diagnostics
powershell -ExecutionPolicy Bypass -File .\scripts\diagnose-sutra.ps1
```

---

## Key Documentation

- [docs/TOOLS-CATALOG.md](docs/TOOLS-CATALOG.md) — Complete inventory of all **206** Sutra MCP tools grouped by host and pack.
- [docs/TOKEN-MODES.md](docs/TOKEN-MODES.md) — Context modes (`codemode`, `facade`, `full`), O(1) Resource Templates, and real benchmarks.
- [docs/SECURITY-IT-ONEPAGER.md](docs/SECURITY-IT-ONEPAGER.md) & [SECURITY.md](SECURITY.md) — Corporate IT security architecture and threat model.
- [docs/WEB-BUNDLE-SCHEMA.md](docs/WEB-BUNDLE-SCHEMA.md) — `export_web_bundle` schema for offline web viewers and micro-apps.
- [docs/examples/](docs/examples/) — Firm Brain standard profile (`standard-profile.example.json`) and batch job (`batch-job.example.json`) examples.
- [CHANGELOG.md](CHANGELOG.md) — Full version history through **v1.6.0 — Muro de Contención**.

---

## Troubleshooting

### Error `0x800711C7` on Revit startup (*"An Application Control policy has blocked this file"*)

```text
System.IO.FileLoadException: Could not load file or assembly 'Scio.Revit.Ui...'
An Application Control policy has blocked this file. (0x800711C7)
```

This is not a bug in Sutra — Windows 11 is blocking unsigned `.dll` assemblies from loading into `Revit.exe`. How to fix it:

1. **Personal Windows 11 PC (*Smart App Control*):**
   - Open **Windows Security** → **App & browser control** → **Smart App Control settings**.
   - If it is set to **On**, switch it to **Off**.
   - Reopen Revit (choose **Always Load** when prompted).
   - *(Note: Windows will warn that on builds prior to Windows 11 25H2, turning Smart App Control off cannot be reversed without a clean Windows reinstall).*
2. **Corporate / IT-managed PC (*WDAC / App Control for Business*):**
   - If Smart App Control is managed or greyed out by your organization, ask IT to allow:
     - `%APPDATA%\Autodesk\Revit\Addins\<year>\Scio\`
     - `%APPDATA%\Autodesk\ApplicationPlugins\SutraCad.bundle\` & `SutraNavis.bundle\`
     - `%LOCALAPPDATA%\Programs\Scio\MCP\`
3. **Installed from the portable `.zip` (Mark of the Web / MOTW):**
   - Run in PowerShell to unblock extracted files, then reopen the host:
     ```powershell
     Get-ChildItem "$env:APPDATA\Autodesk\Revit\Addins\*\Scio" -Recurse -ErrorAction SilentlyContinue | Unblock-File
     Get-ChildItem "$env:APPDATA\Autodesk\ApplicationPlugins\Sutra*.bundle" -Recurse -ErrorAction SilentlyContinue | Unblock-File
     Get-ChildItem "$env:LOCALAPPDATA\Programs\Scio\MCP" -Recurse -ErrorAction SilentlyContinue | Unblock-File
     ```

---

## Privacy, Security & Clean-Room Provenance

- **100% local execution:** your Revit, Civil 3D, and Navisworks models never leave your machine (0 open TCP/HTTP ports).
- **Hardened Code Mode:** `read_only` defaults to `true`, `scio_call_tool`, `scio_execute_python`, `scio_execute_csharp`, and `scio_promote_script` are blocked, with strict step/memory/timeout ceilings.
- **Audit trail (`scio_audit_log`):** local SQLite accountability per OS user, host, and document with SHA-256 integrity hashes.
- **Opt-in telemetry (`scio_telemetry`):** **OFF by default** (`telemetry_opt_in: false`). When explicitly enabled by the owner, records only anonymous tool counts, timings, schema mode, 2-letter OS region, and version — never IPs, file paths, or model data.
- **Clean-room provenance & hygiene:** authorship ledger in [PROVENANCE.md](PROVENANCE.md) plus automated CI security/hygiene invariants and optional reference similarity checks in `build/audit-clean-room.ps1`.

---

## License

Apache-2.0 — see [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
Copyright 2026 **Marco Poma · SCIO DC** (Lima, Peru).
