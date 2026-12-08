<p align="center">
  <img src="docs/assets/sutra-icon.svg" alt="Sutra — Nepali Sacred Thread Icon" width="112" height="112" />
</p>

<h1 align="center">Sutra — Revit MCP</h1>

<p align="center">
  <strong>Clean-room, modular, local-first Model Context Protocol bridge for Autodesk Revit 2023–2027</strong><br/>
  Built from scratch by <strong>Marco Poma · SCIO DC</strong> (Grupo POVA, Lima, Peru — <em>we model like those who have already built</em>)
</p>

<p align="center">
  <a href="README.es.md"><strong>Español</strong></a> · <strong>English</strong>
</p>

<p align="center">
  <a href="https://github.com/mpomav/sutra-revit-mcp/releases/latest"><img src="https://img.shields.io/github/v/release/mpomav/sutra-revit-mcp?label=release&color=E06400" alt="Release" /></a>
  <img src="https://img.shields.io/badge/Revit-2023%E2%80%932027-0696D7" alt="Revit 2023-2027" />
  <img src="https://img.shields.io/badge/tools-190%2B%20clean--room-1F9D68" alt="190+ clean-room tools" />
  <img src="https://img.shields.io/badge/Code%20Mode-default-E06400" alt="Code Mode default" />
  <a href="PROVENANCE.md"><img src="https://img.shields.io/badge/architecture-modular%20clean--room-6E56CF" alt="Modular clean-room architecture" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache--2.0-blue" alt="Apache-2.0" /></a>
</p>

---

**Sutra** *(from the Nepali/Sanskrit **Sutradhara** — the master builder who holds the layout cord)* is a **clean-room, modular MCP server and Autodesk Revit 2023–2027 add-in** connecting AI assistants (**Claude Desktop, Claude Code, Codex, Cursor, Windsurf, ChatGPT Work**) to a live Revit session on Windows.

Built from scratch with **190+ verified tools** (**143** across Revit modules + Python/C#, **19** for AutoCAD/Civil 3D, **8** for Navisworks Manage, and **22** host-resident local/server tools — see [PROVENANCE.md](PROVENANCE.md)).

### Why Sutra is built differently

1. **Transactional safety (`rehearse → commit → re-read`):** Typed mutating tools default to `dry_run: true`, run inside Revit transactions, and verify post-commit state directly from the model.
2. **In-process C# + local SQLite for real Revit bottlenecks:** Heavy inventories and takeoffs execute in-process inside Revit, write full CSVs locally, and index into SQLite (`scio_query_local`, `scio_progress_takeoff`, `scio_report`, `scio_batch_audit`) so large models never clog the chat.
3. **Clean context without tool-selection degradation (`Code Mode` default):** Exposing 100+ tool schemas at once saturates initial context and degrades LLM tool selection. **Sutra** defaults to **Code Mode** (`SCIO_SCHEMA_MODE=codemode`), exposing 4 meta-tools with on-demand `scio_list_tools` / `scio_describe_tool` and a hardened, fail-closed local JS sandbox (`read_only: true` default, strict memory/step/timeout limits, zero raw Python access).

### Architectural comparison

| Capability | Sutra (Local-First MCP) | Vendor-locked / Revit 2027-only MCP | Cloud AI Wrappers |
| --- | --- | --- | --- |
| **Revit version coverage** | **2023 – 2027** (+ Civil 3D & Navisworks) | 2027+ only | Varies (often cloud-bound) |
| **AI client freedom** | **Any MCP client** (Claude, Codex, Cursor, etc.) | Tied to vendor ecosystem | Locked to wrapper's built-in chat |
| **Composable code / sandbox** | **Hardened `Code Mode` JS** + owner-gated Python/C# | No custom code execution | Opaque server-side prompts |
| **Transactional QA & audit** | **`dry_run → commit → re-read`** + local `audit_log` | Limited | Often unverified one-shot writes |
| **IT & data privacy** | **0 open ports**, Named Pipes (SID ACL), 100% local | Cloud-dependent | Sends model context to 3rd-party SaaS |

> Corporate IT review? Share [docs/SECURITY-IT-ONEPAGER.md](docs/SECURITY-IT-ONEPAGER.md).

---

## Initial context footprint & AI modes

![Sutra Initial Context Footprint](docs/assets/token-comparison.svg)

Switch between **`codemode`** *(default)*, **`facade`**, and **`full`** via `SCIO_SCHEMA_MODE` or `%USERPROFILE%\.scio\settings.json` (`"schema_mode"`). Full guide: [docs/TOKEN-MODES.md](docs/TOKEN-MODES.md).

---

## Clean-Room Modular Architecture (190+ tools)

| Layer / Module | Role |
| --- | --- |
| **`Scio.Abstractions`** | Attribute-driven `[ScioTool]` contracts, reflection JSON Schema generation, and standardized verification envelopes. |
| **`Scio.Ipc`** | Length-prefixed Windows Named Pipes hardened with `PipeOptions.CurrentUserOnly` (`.NET 8/10`) and per-user SID `PipeSecurity` ACL (`.NET 4.8`), with cancellation, timeouts, and FIFO queuing. |
| **`Scio.Server`** | Standalone MCP stdio host (`codemode` / `facade` / `full`), hardened `CodeModeEngine`, local SQLite analytics (`scio_query_local`, `scio_report`, `scio_batch_audit`, `scio_progress_takeoff`), workflow recommender (`scio_suggest_workflow`), and opt-in telemetry (`scio_telemetry`, **OFF by default**). |
| **`Scio.Revit.Host` & `Sdk`** | Multi-target Revit add-in (`net48` for 2023–2024, `net8.0-windows` for 2025–2026, `net10.0-windows` for 2027) with dynamic module discovery. |
| **`Scio.Revit.Ui`** | Native **Sutra** ribbon tab, unified theme (`ScioTheme`), and AI client handoff tools. |
| **9 Domain Modules (118 tools)** | `CoreRead` (22), `ScioNative` (11), `Modeling` (19), `Documentation`, `AuditQa`, `Mep`, `Structure`, `CadIfc`, `IsoInterop`. |
| **`Scio.Revit.Python`** | Owner-gated isolated IronPython escape hatch (disabled by default). |

---

## Install & Build (Windows · Revit 2023–2027)

Close all Autodesk Revit sessions before installing.

### From release installer (recommended)
Download `sutra-revit-mcp-1.6.0-setup.exe` from [GitHub Releases](https://github.com/mpomav/sutra-revit-mcp/releases/latest) and run it. The installer automatically detects and upgrades previous Sutra/SCIO installations across all installed Revit versions (`2023–2027`).

### Build from source (requires .NET SDK)
```powershell
git clone https://github.com/mpomav/sutra-revit-mcp.git
cd sutra-revit-mcp
powershell -ExecutionPolicy Bypass -File .\build\build-all.ps1
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

### Connect your AI client
```powershell
# Claude Code
claude mcp add --scope user scio-revit -- "C:\Users\<you>\AppData\Local\Programs\Scio\MCP\server\scio-revit-mcp.exe"
```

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
     - `%LOCALAPPDATA%\Programs\Scio\MCP\`
3. **Installed from the portable `.zip` (Mark of the Web / MOTW):**
   - Run in PowerShell to unblock extracted files, then reopen Revit:
     ```powershell
     Get-ChildItem "$env:APPDATA\Autodesk\Revit\Addins\*\Scio" -Recurse -ErrorAction SilentlyContinue | Unblock-File
     Get-ChildItem "$env:LOCALAPPDATA\Programs\Scio\MCP" -Recurse -ErrorAction SilentlyContinue | Unblock-File
     ```

---

## Privacy, Security & Clean-Room Provenance

- **100% local execution:** your Revit models never leave your machine.
- **Hardened Code Mode:** `read_only` defaults to `true`, `scio_call_tool` and raw Python are blocked, with strict step/memory/timeout ceilings.
- **Opt-in telemetry (`scio_telemetry`):** **OFF by default** (`telemetry_opt_in: false`). When explicitly enabled by the owner, records only anonymous tool counts, timings, schema mode, 2-letter OS region, and version — never IPs, file paths, or model data.
- **Clean-room audited:** verified 0% upstream code reuse in [PROVENANCE.md](PROVENANCE.md) and `build/audit-clean-room.ps1`.

---

## License

Apache-2.0 — see [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
Copyright 2026 **Marco Poma · SCIO DC** (Lima, Peru).
