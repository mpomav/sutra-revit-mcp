#nullable disable
// -----------------------------------------------------------------------------
// SCIO Revit MCP - Local-First BI Star-Schema, Cut-Off History & Power BI Export
//
// Operates strictly on %USERPROFILE%\.scio\scio_local.db (zero Revit UI cost,
// zero external PostgreSQL required). Produces Power BI Desktop star-schema
// CSVs (fact_metrados, dim_partidas, dim_cortes, curva_s), DAX measures, and a
// repeatable JSON cut-off log.
// -----------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    public static class BiExportTool
    {
        private static readonly Regex IsoDateRegex = new Regex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled);

        public static JObject Handle(JObject args, CancellationToken ct, string dbPathOverride = null, string outputDirOverride = null)
        {
            ct.ThrowIfCancellationRequested();
            args = args ?? new JObject();

            string operation = (args.Value<string>("operation") ?? "list_cutoffs").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(dbPathOverride))
                SqliteIngestor.EnsureBiSchema();

            switch (operation)
            {
                case "tag_cutoff":
                    return HandleTagCutoff(args);
                case "list_cutoffs":
                    return HandleListCutoffs(args);
                case "scurve":
                    return HandleSCurve(args);
                case "export_powerbi":
                    return HandleExportPowerBi(args, ct);
                case "export_web_bundle":
                    return HandleExportWebBundle(args, ct, dbPathOverride, outputDirOverride);
                default:
                    throw new ToolRefusalException("operation must be one of: tag_cutoff, list_cutoffs, scurve, export_powerbi, export_web_bundle.");
            }
        }

        private static JObject HandleTagCutoff(JObject args)
        {
            string runId = RunRefResolver.SanitizeId(args.Value<string>("run_id"));
            string modelName = args.Value<string>("model_name");
            if (string.IsNullOrEmpty(runId))
            {
                JObject listRes = SqliteIngestor.ListRuns("scio_metrado_partidas", modelName, 1);
                var runRows = listRes["rows"] as JArray;
                if (runRows != null && runRows.Count > 0)
                    runId = runRows[0].Value<string>("run_id");
            }

            string cutoffDate = (args.Value<string>("cutoff_date") ?? DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Trim();
            if (!IsoDateRegex.IsMatch(cutoffDate))
                throw new ToolRefusalException("cutoff_date must use ISO format YYYY-MM-DD.");

            string cutoffLabel = (args.Value<string>("cutoff_label") ?? $"Corte-{cutoffDate}").Trim();
            double? plannedPct = args["planned_pct"] != null && args["planned_pct"].Type != JTokenType.Null
                ? args.Value<double?>("planned_pct")
                : null;
            if (plannedPct.HasValue && (plannedPct.Value < 0 || plannedPct.Value > 100))
                throw new ToolRefusalException("planned_pct must be between 0 and 100.");

            string notes = (args.Value<string>("notes") ?? string.Empty).Trim();
            return SqliteIngestor.UpsertRunCutoff(runId, cutoffDate, cutoffLabel, plannedPct, notes);
        }

        private static JObject HandleListCutoffs(JObject args)
        {
            string modelFilter = BuildModelWhereClause(args.Value<string>("model_name"));
            int limit = Math.Max(1, Math.Min(500, args.Value<int?>("limit") ?? 50));
            string sql = $"SELECT run_id, command, model_name, cutoff_date, cutoff_label, planned_pct, timestamp_utc, total_rows, notes FROM v_bi_dim_cutoff {modelFilter} ORDER BY cutoff_date ASC, timestamp_utc ASC";
            JObject qr = SqliteIngestor.QueryReadOnly(sql, limit);
            return new JObject
            {
                ["operation"] = "list_cutoffs",
                ["cutoffs"] = qr["rows"] ?? new JArray(),
                ["count"] = qr.Value<int?>("row_count") ?? 0,
                ["views_available"] = new JArray("v_bi_dim_cutoff", "v_bi_dim_partida", "v_bi_fact_takeoff", "v_bi_scurve")
            };
        }

        private static JObject HandleSCurve(JObject args)
        {
            string modelFilter = BuildModelWhereClause(args.Value<string>("model_name"));
            int limit = Math.Max(1, Math.Min(500, args.Value<int?>("limit") ?? 100));
            string sql = $"SELECT run_id, cutoff_date, cutoff_label, model_name, planned_pct, timestamp_utc, total_elements, total_volume_m3, total_area_m2, total_length_m FROM v_bi_scurve {modelFilter}";
            JObject qr = SqliteIngestor.QueryReadOnly(sql, limit);
            var rawRows = (qr["rows"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();

            double maxVol = rawRows.Count > 0 ? rawRows.Max(r => r.Value<double?>("total_volume_m3") ?? 0.0) : 0.0;
            double? targetTotalVolume = args.Value<double?>("target_total_volume_m3");
            double denomVol = (targetTotalVolume.HasValue && targetTotalVolume.Value > 0) ? targetTotalVolume.Value : maxVol;

            var series = new JArray();
            double prevVol = 0.0;
            for (int i = 0; i < rawRows.Count; i++)
            {
                var r = rawRows[i];
                double vol = r.Value<double?>("total_volume_m3") ?? 0.0;
                double deltaVol = i == 0 ? vol : Math.Round(vol - prevVol, 4);
                prevVol = vol;

                double? actualPct = denomVol > 1e-9 ? Math.Round((vol / denomVol) * 100.0, 2) : (double?)null;
                double? plannedPct = r["planned_pct"] != null && r["planned_pct"].Type != JTokenType.Null
                    ? r.Value<double?>("planned_pct")
                    : null;
                double? variancePct = (actualPct.HasValue && plannedPct.HasValue)
                    ? Math.Round(actualPct.Value - plannedPct.Value, 2)
                    : (double?)null;

                series.Add(new JObject
                {
                    ["cutoff_index"] = i + 1,
                    ["run_id"] = r["run_id"],
                    ["cutoff_date"] = r["cutoff_date"],
                    ["cutoff_label"] = r["cutoff_label"],
                    ["model_name"] = r["model_name"],
                    ["total_elements"] = r["total_elements"],
                    ["total_volume_m3"] = Math.Round(vol, 4),
                    ["delta_volume_m3"] = Math.Round(deltaVol, 4),
                    ["total_area_m2"] = Math.Round(r.Value<double?>("total_area_m2") ?? 0.0, 4),
                    ["total_length_m"] = Math.Round(r.Value<double?>("total_length_m") ?? 0.0, 4),
                    ["actual_pct"] = actualPct.HasValue ? (JToken)actualPct.Value : JValue.CreateNull(),
                    ["planned_pct"] = plannedPct.HasValue ? (JToken)plannedPct.Value : JValue.CreateNull(),
                    ["variance_pct"] = variancePct.HasValue ? (JToken)variancePct.Value : JValue.CreateNull()
                });
            }

            return new JObject
            {
                ["operation"] = "scurve",
                ["cutoff_count"] = series.Count,
                ["reference_volume_m3"] = Math.Round(denomVol, 4),
                ["series"] = series
            };
        }

        private static JObject HandleExportPowerBi(JObject args, CancellationToken ct)
        {
            if (!ScioRuntimePaths.AllowsExternalSideEffect(PermissionProfile.SafeWrite, out string deny))
                throw new ToolRefusalException(deny);

            ct.ThrowIfCancellationRequested();
            string modelName = args.Value<string>("model_name");
            string modelFilter = BuildModelWhereClause(modelName);

            JObject dimCortes = SqliteIngestor.QueryReadOnly(
                $"SELECT run_id, command, model_name, cutoff_date, cutoff_label, planned_pct, timestamp_utc, total_rows, notes FROM v_bi_dim_cutoff {modelFilter} ORDER BY cutoff_date ASC, timestamp_utc ASC",
                1000);
            JObject dimPartidas = SqliteIngestor.QueryReadOnly(
                "SELECT partida, categoria, nivel FROM v_bi_dim_partida ORDER BY partida ASC, categoria ASC, nivel ASC",
                5000);
            JObject factTakeoff = SqliteIngestor.QueryReadOnly(
                $"SELECT run_id, cutoff_date, cutoff_label, model_name, partida, categoria, nivel, element_count, volumen_m3, area_m2, longitud_m FROM v_bi_fact_takeoff {modelFilter} ORDER BY cutoff_date ASC, partida ASC",
                50000);
            JObject scurve = HandleSCurve(args);

            string folderName = SanitizeFolderName(args.Value<string>("folder_name"));
            if (string.IsNullOrWhiteSpace(folderName))
                folderName = "bi_powerbi_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

            string outDir = Path.Combine(ScioPaths.SalidasDir(), folderName);
            Directory.CreateDirectory(outDir);

            string dimCortesPath = Path.Combine(outDir, "dim_cortes.csv");
            string dimPartidasPath = Path.Combine(outDir, "dim_partidas.csv");
            string factPath = Path.Combine(outDir, "fact_metrados.csv");
            string scurvePath = Path.Combine(outDir, "curva_s.csv");
            string daxPath = Path.Combine(outDir, "medidas_avance.dax");
            string logPath = Path.Combine(outDir, "bitacora_corte.json");

            WriteQueryCsv(dimCortesPath, dimCortes);
            WriteQueryCsv(dimPartidasPath, dimPartidas);
            WriteQueryCsv(factPath, factTakeoff);
            WriteSCurveCsv(scurvePath, scurve["series"] as JArray ?? new JArray());
            File.WriteAllText(daxPath, BuildDaxMeasures(), new UTF8Encoding(false));

            var logObj = new JObject
            {
                ["generated_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["generator"] = "Sutra scio_bi_export",
                ["model_filter"] = modelName ?? string.Empty,
                ["sqlite_db"] = SqliteIngestor.GetDatabasePath(),
                ["row_counts"] = new JObject
                {
                    ["dim_cortes"] = dimCortes.Value<int?>("row_count") ?? 0,
                    ["dim_partidas"] = dimPartidas.Value<int?>("row_count") ?? 0,
                    ["fact_metrados"] = factTakeoff.Value<int?>("row_count") ?? 0,
                    ["curva_s"] = (scurve["series"] as JArray)?.Count ?? 0
                },
                ["files"] = new JObject
                {
                    ["dim_cortes"] = dimCortesPath,
                    ["dim_partidas"] = dimPartidasPath,
                    ["fact_metrados"] = factPath,
                    ["curva_s"] = scurvePath,
                    ["medidas_avance_dax"] = daxPath
                },
                ["powerbi_relationships"] = new JArray
                {
                    "fact_metrados[run_id] -> dim_cortes[run_id] (Many-to-One)",
                    "fact_metrados[partida] -> dim_partidas[partida] (Many-to-One)"
                }
            };
            File.WriteAllText(logPath, logObj.ToString(Formatting.Indented), new UTF8Encoding(false));

            return new JObject
            {
                ["operation"] = "export_powerbi",
                ["output_dir"] = outDir,
                ["files"] = new JObject
                {
                    ["dim_cortes"] = dimCortesPath,
                    ["dim_partidas"] = dimPartidasPath,
                    ["fact_metrados"] = factPath,
                    ["curva_s"] = scurvePath,
                    ["medidas_avance_dax"] = daxPath,
                    ["bitacora_corte"] = logPath
                },
                ["row_counts"] = logObj["row_counts"],
                ["powerbi_relationships"] = logObj["powerbi_relationships"]
            };
        }

        private static string BuildModelWhereClause(string modelName)
        {
            if (string.IsNullOrWhiteSpace(modelName)) return string.Empty;
            string safe = modelName.Trim().Replace("\0", string.Empty).Replace("'", "''");
            return $"WHERE model_name = '{safe}'";
        }

        private static JObject HandleExportWebBundle(JObject args, CancellationToken ct, string dbPathOverride, string outputDirOverride)
        {
            ct.ThrowIfCancellationRequested();
            string dbPath = string.IsNullOrWhiteSpace(dbPathOverride) ? SqliteIngestor.GetDatabasePath() : dbPathOverride;
            string modelName = args.Value<string>("model_name");
            string modelFilter = BuildModelWhereClause(modelName);
            int maxRows = Math.Max(100, Math.Min(50000, args.Value<int?>("max_rows") ?? 10000));

            string folderName = SanitizeFolderName(args.Value<string>("output_dir"));
            if (string.IsNullOrWhiteSpace(folderName))
                folderName = "web_bundle_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

            string outDir = string.IsNullOrWhiteSpace(outputDirOverride)
                ? Path.Combine(ScioPaths.SalidasDir(), folderName)
                : outputDirOverride;
            Directory.CreateDirectory(outDir);

            var metradosQr = SqliteIngestor.ExecuteSelectOnPath(
                dbPath,
                $"SELECT run_id, cutoff_date, cutoff_label, model_name, partida, categoria, nivel, element_count, volumen_m3, area_m2, longitud_m FROM v_bi_fact_takeoff {modelFilter}",
                maxRows);
            var elementsQr = SqliteIngestor.ExecuteSelectOnPath(
                dbPath,
                $"SELECT run_id, element_id, unique_id, documento, categoria, familia, tipo, nivel FROM censo_elements ORDER BY id DESC LIMIT {maxRows}",
                maxRows);
            var qaQr = SqliteIngestor.ExecuteSelectOnPath(
                dbPath,
                $"SELECT run_id, finding_id, check_name, severity, count, summary FROM audit_findings ORDER BY id DESC LIMIT {maxRows}",
                maxRows);
            var auditSummary = AuditLogTool.Handle(new JObject { ["operation"] = "summary" }, ct, dbPathOverride: dbPath);

            var metradosRows = metradosQr["rows"] as JArray ?? new JArray();
            var elementRows = elementsQr["rows"] as JArray ?? new JArray();
            var qaRows = qaQr["rows"] as JArray ?? new JArray();

            string metradosPath = Path.Combine(outDir, "metrados.json");
            string elementsPath = Path.Combine(outDir, "elements.json");
            string qaPath = Path.Combine(outDir, "qa_findings.json");
            string auditPath = Path.Combine(outDir, "audit_summary.json");

            File.WriteAllText(metradosPath, metradosRows.ToString(Formatting.Indented), Encoding.UTF8);
            File.WriteAllText(elementsPath, elementRows.ToString(Formatting.Indented), Encoding.UTF8);
            File.WriteAllText(qaPath, qaRows.ToString(Formatting.Indented), Encoding.UTF8);
            File.WriteAllText(auditPath, auditSummary.ToString(Formatting.Indented), Encoding.UTF8);

            var filesManifest = new JArray
            {
                BuildFileEntry("metrados.json", metradosPath, metradosRows.Count),
                BuildFileEntry("elements.json", elementsPath, elementRows.Count),
                BuildFileEntry("qa_findings.json", qaPath, qaRows.Count),
                BuildFileEntry("audit_summary.json", auditPath, auditSummary.Value<int?>("total_events") ?? 0)
            };

            string geometryPath = args.Value<string>("geometry_path");
            string bundledGeometryRel = null;
            if (!string.IsNullOrWhiteSpace(geometryPath) && File.Exists(geometryPath))
            {
                string ext = Path.GetExtension(geometryPath).ToLowerInvariant();
                if (ext == ".ifc" || ext == ".glb" || ext == ".gltf" || ext == ".json")
                {
                    string geomDir = Path.Combine(outDir, "geometry");
                    Directory.CreateDirectory(geomDir);
                    string leaf = Path.GetFileName(geometryPath);
                    string dest = Path.Combine(geomDir, leaf);
                    File.Copy(geometryPath, dest, overwrite: true);
                    bundledGeometryRel = "geometry/" + leaf;
                    filesManifest.Add(BuildFileEntry(bundledGeometryRel, dest, 1));
                }
            }

            var manifest = new JObject
            {
                ["schema_version"] = "1.0",
                ["format"] = "sutra-web-bundle",
                ["generated_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["model_name"] = string.IsNullOrWhiteSpace(modelName) ? "all" : modelName,
                ["geometry_file"] = bundledGeometryRel,
                ["counts"] = new JObject
                {
                    ["metrados"] = metradosRows.Count,
                    ["elements"] = elementRows.Count,
                    ["qa_findings"] = qaRows.Count,
                    ["audit_events"] = auditSummary.Value<int?>("total_events") ?? 0
                },
                ["files"] = filesManifest
            };

            string manifestPath = Path.Combine(outDir, "bundle.manifest.json");
            File.WriteAllText(manifestPath, manifest.ToString(Formatting.Indented), Encoding.UTF8);

            return new JObject
            {
                ["operation"] = "export_web_bundle",
                ["bundle_dir"] = outDir,
                ["manifest_path"] = manifestPath,
                ["geometry_file"] = bundledGeometryRel,
                ["counts"] = manifest["counts"]
            };
        }

        private static JObject BuildFileEntry(string relativePath, string fullPath, int records)
        {
            var fi = new FileInfo(fullPath);
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(fullPath);
            byte[] hash = sha.ComputeHash(fs);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return new JObject
            {
                ["path"] = relativePath,
                ["bytes"] = fi.Length,
                ["records"] = records,
                ["sha256"] = sb.ToString()
            };
        }

        private static string SanitizeFolderName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var sb = new StringBuilder();
            foreach (char c in raw.Trim())
            {
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                    sb.Append(c);
            }
            return sb.ToString();
        }

        private static void WriteQueryCsv(string path, JObject queryResult)
        {
            var cols = (queryResult["columns"] as JArray)?.Select(c => c.ToString()).ToList() ?? new List<string>();
            var rows = (queryResult["rows"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();

            var sb = new StringBuilder();
            if (cols.Count > 0)
            {
                sb.AppendLine(string.Join(",", cols.Select(CsvString)));
                foreach (var r in rows)
                {
                    sb.AppendLine(string.Join(",", cols.Select(c => CsvCell(r[c]))));
                }
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        }

        private static void WriteSCurveCsv(string path, JArray series)
        {
            string[] cols =
            {
                "cutoff_index", "run_id", "cutoff_date", "cutoff_label", "model_name",
                "total_elements", "total_volume_m3", "delta_volume_m3",
                "total_area_m2", "total_length_m", "actual_pct", "planned_pct", "variance_pct"
            };
            var sb = new StringBuilder();
            sb.AppendLine(string.Join(",", cols));
            foreach (var r in series.OfType<JObject>())
            {
                sb.AppendLine(string.Join(",", cols.Select(c => CsvCell(r[c]))));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        }

        private static string CsvCell(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return string.Empty;
            string s = token.Type == JTokenType.Float || token.Type == JTokenType.Integer
                ? Convert.ToString(((JValue)token).Value, CultureInfo.InvariantCulture)
                : token.ToString();
            return CsvString(s);
        }

        private static string CsvString(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        private static string BuildDaxMeasures() => @"-- Sutra MCP — Medidas DAX base para Power BI Desktop (Modelo Estrella)
-- Relaciones recomendadas:
--   fact_metrados[run_id]  -> dim_cortes[run_id]   (Varios a Uno)
--   fact_metrados[partida] -> dim_partidas[partida] (Varios a Uno)

Volumen Total (m3) =
SUM ( fact_metrados[volumen_m3] )

Area Total (m2) =
SUM ( fact_metrados[area_m2] )

Longitud Total (m) =
SUM ( fact_metrados[longitud_m] )

Elementos Metrados =
SUM ( fact_metrados[element_count] )

Avance Fisico (%) =
DIVIDE (
    [Volumen Total (m3)],
    CALCULATE ( [Volumen Total (m3)], ALL ( dim_cortes ) ),
    0
)

Avance Programado (%) =
AVERAGE ( dim_cortes[planned_pct] ) / 100

Variacion Curva S (pp) =
( [Avance Fisico (%)] - [Avance Programado (%)] ) * 100

Volumen Corte Anterior (m3) =
VAR FechaActual = MAX ( dim_cortes[cutoff_date] )
VAR FechaAnterior =
    CALCULATE (
        MAX ( dim_cortes[cutoff_date] ),
        FILTER ( ALL ( dim_cortes ), dim_cortes[cutoff_date] < FechaActual )
    )
RETURN
    IF (
        ISBLANK ( FechaAnterior ),
        BLANK (),
        CALCULATE (
            [Volumen Total (m3)],
            FILTER ( ALL ( dim_cortes ), dim_cortes[cutoff_date] = FechaAnterior )
        )
    )

Delta Volumen vs Corte Anterior (m3) =
[Volumen Total (m3)] - [Volumen Corte Anterior (m3)]
";
    }
}
