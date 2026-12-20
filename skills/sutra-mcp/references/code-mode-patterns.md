# Sutra Code Mode — Sandbox API & Patterns

`scio_code_mode` executes a short JavaScript-subset script locally inside `Scio.Server` (`CodeModeEngine`), orchestrating multiple Sutra tools in a single turn and returning only the compact final payload.

## 1. Input Parameters

| Parameter | Type | Default | Limits / Notes |
|---|---|---|---|
| `code` | string (required) | — | JS-subset script. End with `return ...;` for the final JSON payload. |
| `inputs` | object | `{}` | Optional JSON object exposed inside the script as `inputs`. |
| `read_only` | boolean | `true` | **Fail-closed:** when `true`, refuses any mutating, destructive, or uncontracted tool call. Set `false` explicitly only when committing writes. |
| `max_tool_calls` | integer | `25` | Range: `1`–`100`. |
| `max_steps` | integer | `150000` | Range: `100`–`500000` AST evaluation steps. |
| `timeout_ms` | integer | `30000` | Range: `100`–`120000` ms. |
| `max_output_bytes` | integer | `32768` | Range: `512`–`131072` bytes UTF-8. |
| `trace_mode` | enum | `"full"` | `"full"`, `"errors"` (only failed/blocked steps), or `"none"` (omit trace array to save tokens on batch runs). |

## 2. Sandbox API Inside `code`

- `scio.call(name, args)` (aliases: `call(name, args)` or `scio.<tool>(args)`)
  - Returns the tool's `data` payload **directly** (no `{ok}` wrapper).
  - **Throws** an exception if the tool fails or is blocked.
- `scio.tryCall(name, args)`
  - Returns `{ ok, data, error }` without aborting the script on failure. Ideal for loops where individual items may fail or be skipped.
- `scio.search(query)`
  - Searches the tool catalog inside the script.
- `scio.describe(name)`
  - Fetches a tool's schema inside the script.
- Supported JS features include standard loops, array/object helpers, bitwise & exponentiation operators (`|`, `&`, `^`, `~`, `<<`, `>>`, `>>>`, `**`), and ReDoS-safe regex literals (`/pattern/flags`, 200 ms timeout) with `.test()`, `.exec()`, `replace`, `replaceAll`, `split`, `match`, `search`.
- Blocked inside sandbox: recursive `scio_code_mode`, `scio_execute_csharp`, and `scio_call_tool`.
- Conditionally allowed (`read_only: false` + owner authorization required): `scio_execute_python`, `scio_promote_script` (`list`/`show`/`invocation`), and `scio_cad_run_lisp`.

---

## 3. Reusable Script Templates

### Pattern A — Session Health & Model Snapshot (Read-Only)
```js
const health = scio.call("scio_health", {});
const info = scio.call("get_document_info", {});
const levels = scio.call("scio_query_model", { entity: "levels" });
return {
  document: health.document || info.title,
  revit_year: health.revit_year,
  busy: health.busy,
  levels: (levels.items || levels.levels || []).map(l => ({
    id: l.id, name: l.name, elevation_mm: l.elevation_mm
  }))
};
```

### Pattern B — Filter & Aggregate Elements Without Bloating Chat
```js
const res = scio.call("scio_list_elements", {
  category: inputs.category || "Structural Columns"
});
const items = res.elements || res.items || [];
const byLevel = {};
for (const el of items) {
  const lvl = el.level || "(No Level)";
  byLevel[lvl] = (byLevel[lvl] || 0) + 1;
}
return { total: items.length, by_level: byLevel };
```

### Pattern C — Resilient Batch Loop with `scio.tryCall`
Use `trace_mode: "errors"` so successful iterations do not inflate the response.
```js
const results = [];
const errors = [];
for (const id of inputs.element_ids) {
  const r = scio.tryCall("scio_rebar_inspect", { host_id: id });
  if (r.ok) {
    results.push({ host_id: id, total_kg: r.data.total_weight_kg || 0, sets: (r.data.sets || []).length });
  } else {
    errors.push({ host_id: id, error: r.error });
  }
}
return { inspected: results.length, failed: errors.length, results, errors };
```

### Pattern D — Dry-Run Rehearsal Before Mutating
Always pass `dry_run: true` first (`read_only: false` is required because the tool is classified as `RW`, even though `dry_run: true` rolls back / does not commit).
```js
const preview = scio.call("scio_rebar_column", {
  host_ids: inputs.host_ids,
  preset: inputs.preset || "A",
  dry_run: true
});
return {
  dry_run: true,
  confirmation_token: preview.confirmation_token,
  summary: preview.summary || preview
};
```

### Pattern E — Local SQLite Rollup (`scio_query_local`)
```js
const rows = scio.call("scio_query_local", {
  sql: "SELECT category, COUNT(*) AS qty, ROUND(SUM(volume_m3), 2) AS vol_m3 FROM takeoff_items WHERE run_id = (SELECT MAX(run_id) FROM takeoff_runs) GROUP BY category ORDER BY vol_m3 DESC"
});
return rows;
```

## 4. Common Pitfalls to Avoid

1. **Forgetting `return`:** A script without `return ...;` returns `null`.
2. **Expecting `{ok, data}` from `scio.call`:** `scio.call` unwraps `data` directly; use `scio.tryCall` if you need `{ok, data, error}`.
3. **Leaving `trace_mode: "full"` on large loops:** Always switch to `trace_mode: "errors"` or `"none"` when looping over >5 items.
4. **Ignoring `host_busy`:** If Sutra reports `host_busy`, wait or check `scio_health` / `scio_job_status` rather than retrying in a tight loop.
