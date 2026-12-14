#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Scio.Server
{
    /// <summary>
    /// Clean-room Microsoft Project (.mpp via version-independent COM late-binding,
    /// and .xml via native MSPDI XML parser/writer) service for Sutra 4D workflows.
    /// Supports Project 2013–2024 / Microsoft 365 (32-bit and 64-bit) without PIA coupling.
    /// </summary>
    public static class MsProjectService
    {
        private static readonly XNamespace MspdiNs = "http://schemas.microsoft.com/project";

        // Standard MSPDI FieldID mapping for Task Text1..Text30.
        // Text1..Text10 = 188743731..188743740; Text11..Text30 = 188743997..188744016.
        private static readonly Dictionary<int, int> MspdiTextFieldIdToIndex = BuildMspdiTextFieldMap();
        private static readonly Dictionary<int, int> IndexToMspdiTextFieldId =
            MspdiTextFieldIdToIndex.ToDictionary(kv => kv.Value, kv => kv.Key);

        private static Dictionary<int, int> BuildMspdiTextFieldMap()
        {
            var map = new Dictionary<int, int>();
            for (int i = 1; i <= 10; i++) map[188743730 + i] = i;
            for (int i = 11; i <= 30; i++) map[188743986 + i] = i;
            return map;
        }

        public sealed class MspTaskRecord
        {
            public int UniqueId { get; set; }
            public int Id { get; set; }
            public string Wbs { get; set; } = string.Empty;
            public string OutlineNumber { get; set; } = string.Empty;
            public int OutlineLevel { get; set; }
            public string Name { get; set; } = string.Empty;
            public bool Summary { get; set; }
            public bool Milestone { get; set; }
            public string Start { get; set; }
            public string Finish { get; set; }
            public string ActualStart { get; set; }
            public string ActualFinish { get; set; }
            public string Duration { get; set; } = string.Empty;
            public double PercentComplete { get; set; }
            public double Cost { get; set; }
            public string ResourceNames { get; set; } = string.Empty;
            public string Notes { get; set; } = string.Empty;
            public Dictionary<string, string> TextFields { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public JObject ToJObject(bool includeEmptyTextFields = false)
            {
                var obj = new JObject
                {
                    ["unique_id"] = UniqueId,
                    ["id"] = Id,
                    ["wbs"] = Wbs ?? string.Empty,
                    ["outline_number"] = OutlineNumber ?? string.Empty,
                    ["outline_level"] = OutlineLevel,
                    ["name"] = Name ?? string.Empty,
                    ["summary"] = Summary,
                    ["milestone"] = Milestone,
                    ["start"] = Start,
                    ["finish"] = Finish,
                    ["actual_start"] = ActualStart,
                    ["actual_end"] = ActualFinish,
                    ["duration"] = Duration ?? string.Empty,
                    ["percent_complete"] = Math.Round(PercentComplete, 2),
                    ["cost"] = Math.Round(Cost, 2),
                    ["resource_names"] = ResourceNames ?? string.Empty
                };

                if (!string.IsNullOrWhiteSpace(Notes))
                    obj["notes"] = Notes;

                if (TextFields != null && TextFields.Count > 0)
                {
                    var tf = new JObject();
                    foreach (var kv in TextFields.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        if (includeEmptyTextFields || !string.IsNullOrEmpty(kv.Value))
                            tf[kv.Key] = kv.Value ?? string.Empty;
                    }
                    if (tf.Count > 0)
                        obj["text_fields"] = tf;
                }

                return obj;
            }
        }

        public sealed class MspResourceRecord
        {
            public int UniqueId { get; set; }
            public int Id { get; set; }
            public string Name { get; set; } = string.Empty;
            public string Type { get; set; } = string.Empty;
            public double Cost { get; set; }

            public JObject ToJObject() => new JObject
            {
                ["unique_id"] = UniqueId,
                ["id"] = Id,
                ["name"] = Name ?? string.Empty,
                ["type"] = Type ?? string.Empty,
                ["cost"] = Math.Round(Cost, 2)
            };
        }

        public sealed class MspProjectSnapshot
        {
            public string SourcePath { get; set; } = string.Empty;
            public string Backend { get; set; } = string.Empty;
            public string ProjectName { get; set; } = string.Empty;
            public string StartDate { get; set; }
            public string FinishDate { get; set; }
            public List<MspTaskRecord> Tasks { get; set; } = new List<MspTaskRecord>();
            public List<MspResourceRecord> Resources { get; set; } = new List<MspResourceRecord>();
        }

        // ------------------------------------------------------------------
        // Public Tool Entry Points
        // ------------------------------------------------------------------

        public static JObject Read(JObject args)
        {
            string filePath = RequireExistingFile(args);
            string nameFilter = (args.Value<string>("name_filter") ?? string.Empty).Trim();
            string wbsPrefix = (args.Value<string>("wbs_prefix") ?? string.Empty).Trim();
            bool leafOnly = args.Value<bool?>("leaf_only") == true;
            bool includeResources = args.Value<bool?>("include_resources") ?? true;
            int limit = Math.Max(1, Math.Min(10000, args.Value<int?>("limit") ?? 500));
            List<int> textIndices = ParseTextFieldIndices(args["text_fields"] as JArray);

            MspProjectSnapshot snap = LoadSnapshot(filePath, textIndices, includeResources);

            var filtered = new List<MspTaskRecord>();
            foreach (var t in snap.Tasks)
            {
                if (leafOnly && t.Summary) continue;
                if (!string.IsNullOrEmpty(wbsPrefix) &&
                    !(t.Wbs ?? string.Empty).StartsWith(wbsPrefix, StringComparison.OrdinalIgnoreCase) &&
                    !(t.OutlineNumber ?? string.Empty).StartsWith(wbsPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(nameFilter) &&
                    (t.Name ?? string.Empty).IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    (t.Wbs ?? string.Empty).IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                filtered.Add(t);
            }

            var tasksArr = new JArray();
            foreach (var t in filtered.Take(limit))
                tasksArr.Add(t.ToJObject());

            var resp = new JObject
            {
                ["operation"] = "read",
                ["file_path"] = snap.SourcePath,
                ["backend"] = snap.Backend,
                ["project_name"] = snap.ProjectName,
                ["project_start"] = snap.StartDate,
                ["project_finish"] = snap.FinishDate,
                ["total_tasks"] = snap.Tasks.Count,
                ["leaf_task_count"] = snap.Tasks.Count(t => !t.Summary),
                ["matching_tasks"] = filtered.Count,
                ["returned_tasks"] = tasksArr.Count,
                ["tasks"] = tasksArr
            };

            if (includeResources)
            {
                resp["resource_count"] = snap.Resources.Count;
                resp["resources"] = new JArray(snap.Resources.Take(limit).Select(r => r.ToJObject()));
            }

            return resp;
        }

        public static JObject WriteFields(JObject args)
        {
            string filePath = RequireExistingFile(args);
            var updatesArr = args["updates"] as JArray;
            if (updatesArr == null || updatesArr.Count == 0)
                throw new ArgumentException("updates (non-empty array of {unique_id, fields: {text1, text2, ...}}) is required.");

            bool dryRun = args.Value<bool?>("dry_run") ?? true;
            string providedToken = (args.Value<string>("confirmation_token") ?? string.Empty).Trim();
            bool createBackup = args.Value<bool?>("create_backup") ?? true;

            var normalizedUpdates = new List<(int UniqueId, Dictionary<string, string> Fields)>();
            foreach (JToken tok in updatesArr)
            {
                if (!(tok is JObject uo)) continue;
                int? uid = uo.Value<int?>("unique_id");
                if (!uid.HasValue || uid.Value <= 0)
                    throw new ArgumentException("Each update entry requires a positive integer 'unique_id'.");

                var fieldMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (uo["fields"] is JObject fObj)
                {
                    foreach (var p in fObj.Properties())
                        fieldMap[NormalizeTextFieldName(p.Name)] = p.Value.Type == JTokenType.Null ? string.Empty : (p.Value.Value<string>() ?? string.Empty);
                }
                else
                {
                    foreach (var p in uo.Properties())
                    {
                        if (string.Equals(p.Name, "unique_id", StringComparison.OrdinalIgnoreCase)) continue;
                        fieldMap[NormalizeTextFieldName(p.Name)] = p.Value.Type == JTokenType.Null ? string.Empty : (p.Value.Value<string>() ?? string.Empty);
                    }
                }

                if (fieldMap.Count == 0)
                    throw new ArgumentException($"Update for unique_id={uid.Value} has no fields to write.");

                normalizedUpdates.Add((uid.Value, fieldMap));
            }

            string expectedToken = ComputeConfirmationToken("scio_msp_write_fields", filePath, normalizedUpdates);
            if (!dryRun && !string.Equals(providedToken, expectedToken, StringComparison.Ordinal))
            {
                throw new ToolRefusalException(
                    "Invalid or missing confirmation_token. Run with dry_run=true first and pass the returned confirmation_token when dry_run=false.",
                    new JObject { ["expected_flow"] = "dry_run=true -> confirmation_token -> dry_run=false" });
            }

            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext == ".xml")
                return WriteFieldsMspdiXml(filePath, normalizedUpdates, dryRun, expectedToken, createBackup);
            if (ext == ".mpp")
                return WriteFieldsMppCom(filePath, normalizedUpdates, dryRun, expectedToken, createBackup);

            throw new ArgumentException("Unsupported MS Project file extension (expected .mpp or .xml): " + ext);
        }

        public static JObject AddTasks(JObject args)
        {
            string filePath = RequireExistingFile(args);
            var tasksArr = args["tasks"] as JArray;
            if (tasksArr == null || tasksArr.Count == 0)
                throw new ArgumentException("tasks (non-empty array of {name, after_unique_id?, start?, finish?, outline_level?, text1?, text2?, ...}) is required.");

            bool dryRun = args.Value<bool?>("dry_run") ?? true;
            string providedToken = (args.Value<string>("confirmation_token") ?? string.Empty).Trim();
            bool createBackup = args.Value<bool?>("create_backup") ?? true;

            var specs = new List<JObject>();
            foreach (JToken tok in tasksArr)
            {
                if (!(tok is JObject to)) continue;
                string name = (to.Value<string>("name") ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("Each task in 'tasks' requires a non-empty 'name'.");
                specs.Add(to);
            }

            string expectedToken = ComputeConfirmationToken("scio_msp_add_tasks", filePath, specs);
            if (!dryRun && !string.Equals(providedToken, expectedToken, StringComparison.Ordinal))
            {
                throw new ToolRefusalException(
                    "Invalid or missing confirmation_token. Run with dry_run=true first and pass the returned confirmation_token when dry_run=false.",
                    new JObject { ["expected_flow"] = "dry_run=true -> confirmation_token -> dry_run=false" });
            }

            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext == ".mpp")
                return AddTasksMppCom(filePath, specs, dryRun, expectedToken, createBackup);
            if (ext == ".xml")
                return AddTasksMspdiXml(filePath, specs, dryRun, expectedToken, createBackup);

            throw new ArgumentException("Unsupported MS Project file extension (expected .mpp or .xml): " + ext);
        }

        public static JObject Export(JObject args)
        {
            string filePath = RequireExistingFile(args);
            string format = (args.Value<string>("format") ?? "csv").Trim().ToLowerInvariant();
            bool loadToSqlite = args.Value<bool?>("load_to_sqlite") ?? (format == "csv");
            bool leafOnly = args.Value<bool?>("leaf_only") == true;
            List<int> textIndices = ParseTextFieldIndices(args["text_fields"] as JArray);
            if (textIndices.Count == 0)
                textIndices = new List<int> { 1, 2, 3, 4, 5 };

            MspProjectSnapshot snap = LoadSnapshot(filePath, textIndices, includeResources: true);

            string dataRoot = Environment.GetEnvironmentVariable("SCIO_DATA_ROOT");
            if (string.IsNullOrWhiteSpace(dataRoot))
                dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scio");
            string salidas = Path.Combine(dataRoot, "salidas");
            Directory.CreateDirectory(salidas);

            string safeBase = SanitizeFileName(Path.GetFileNameWithoutExtension(filePath));
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

            if (format == "xml" || format == "mspdi")
            {
                string xmlPath = Path.Combine(salidas, "msp_" + safeBase + "_" + stamp + ".xml");
                WriteMspdiXmlFile(xmlPath, snap);
                return new JObject
                {
                    ["operation"] = "export",
                    ["format"] = "mspdi_xml",
                    ["source_path"] = snap.SourcePath,
                    ["output_path"] = xmlPath,
                    ["task_count"] = snap.Tasks.Count,
                    ["resource_count"] = snap.Resources.Count
                };
            }

            if (format != "csv")
                throw new ArgumentException("Unsupported export format (expected 'csv' or 'xml'): " + format);

            string csvPath = Path.Combine(salidas, "msp_" + safeBase + "_" + stamp + ".csv");
            var headerCols = new List<string>
            {
                "unique_id", "id", "wbs", "outline_number", "outline_level", "name",
                "summary", "milestone", "start", "finish", "actual_start", "actual_finish",
                "duration", "percent_complete", "cost", "resource_names"
            };
            foreach (int ti in textIndices)
                headerCols.Add("text" + ti.ToString(CultureInfo.InvariantCulture));

            var lines = new List<string> { string.Join(",", headerCols) };
            int exported = 0;
            foreach (var t in snap.Tasks)
            {
                if (leafOnly && t.Summary) continue;
                var row = new List<string>
                {
                    t.UniqueId.ToString(CultureInfo.InvariantCulture),
                    t.Id.ToString(CultureInfo.InvariantCulture),
                    Csv(t.Wbs),
                    Csv(t.OutlineNumber),
                    t.OutlineLevel.ToString(CultureInfo.InvariantCulture),
                    Csv(t.Name),
                    t.Summary ? "true" : "false",
                    t.Milestone ? "true" : "false",
                    Csv(t.Start),
                    Csv(t.Finish),
                    Csv(t.ActualStart),
                    Csv(t.ActualFinish),
                    Csv(t.Duration),
                    t.PercentComplete.ToString("0.##", CultureInfo.InvariantCulture),
                    t.Cost.ToString("0.##", CultureInfo.InvariantCulture),
                    Csv(t.ResourceNames)
                };
                foreach (int ti in textIndices)
                {
                    string key = "text" + ti.ToString(CultureInfo.InvariantCulture);
                    t.TextFields.TryGetValue(key, out string tv);
                    row.Add(Csv(tv));
                }
                lines.Add(string.Join(",", row));
                exported++;
            }

            File.WriteAllLines(csvPath, lines, new UTF8Encoding(false));

            var resp = new JObject
            {
                ["operation"] = "export",
                ["format"] = "csv",
                ["source_path"] = snap.SourcePath,
                ["csv_path"] = csvPath,
                ["output_path"] = csvPath,
                ["rows_exported"] = exported
            };

            if (loadToSqlite)
            {
                try
                {
                    string runId = SqliteIngestor.TryIngestResultSync("scio_msp_export", resp, snap.ProjectName);
                    if (!string.IsNullOrEmpty(runId))
                        resp["sqlite_run_id"] = runId;
                }
                catch (Exception ex)
                {
                    resp["sqlite_ingest_warning"] = ex.Message;
                }
            }

            return resp;
        }

        // ------------------------------------------------------------------
        // Snapshot Loader (auto-selects MSPDI XML vs COM .mpp)
        // ------------------------------------------------------------------

        public static MspProjectSnapshot LoadSnapshot(string filePath, List<int> textIndices, bool includeResources)
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext == ".xml")
                return LoadFromMspdiXml(filePath, textIndices, includeResources);
            if (ext == ".mpp")
                return LoadFromMppCom(filePath, textIndices, includeResources);

            throw new ArgumentException("Unsupported MS Project file extension (expected .mpp or .xml): " + ext);
        }

        // ------------------------------------------------------------------
        // MSPDI XML Backend (pure C#, no MS Project installation required)
        // ------------------------------------------------------------------

        public static MspProjectSnapshot LoadFromMspdiXml(string filePath, List<int> textIndices, bool includeResources)
        {
            XDocument doc = XDocument.Load(filePath);
            XElement root = doc.Root ?? throw new InvalidOperationException("Empty MSPDI XML document.");
            XNamespace ns = root.Name.Namespace;

            var snap = new MspProjectSnapshot
            {
                SourcePath = filePath,
                Backend = "mspdi_xml",
                ProjectName = (string)root.Element(ns + "Name") ?? (string)root.Element(ns + "Title") ?? Path.GetFileNameWithoutExtension(filePath),
                StartDate = NormalizeIsoDate((string)root.Element(ns + "StartDate")),
                FinishDate = NormalizeIsoDate((string)root.Element(ns + "FinishDate"))
            };

            var resByUid = new Dictionary<int, string>();
            XElement resContainer = root.Element(ns + "Resources");
            if (resContainer != null)
            {
                foreach (XElement rEl in resContainer.Elements(ns + "Resource"))
                {
                    int uid = ParseInt((string)rEl.Element(ns + "UID"));
                    string rName = (string)rEl.Element(ns + "Name") ?? string.Empty;
                    if (uid > 0 && !string.IsNullOrWhiteSpace(rName))
                        resByUid[uid] = rName;

                    if (includeResources && !string.IsNullOrWhiteSpace(rName))
                    {
                        snap.Resources.Add(new MspResourceRecord
                        {
                            UniqueId = uid,
                            Id = ParseInt((string)rEl.Element(ns + "ID")),
                            Name = rName,
                            Type = (string)rEl.Element(ns + "Type") ?? string.Empty,
                            Cost = ParseDouble((string)rEl.Element(ns + "Cost")) / 100.0
                        });
                    }
                }
            }

            // Map TaskUID -> assigned resource names
            var taskResources = new Dictionary<int, List<string>>();
            XElement assignContainer = root.Element(ns + "Assignments");
            if (assignContainer != null)
            {
                foreach (XElement aEl in assignContainer.Elements(ns + "Assignment"))
                {
                    int tUid = ParseInt((string)aEl.Element(ns + "TaskUID"));
                    int rUid = ParseInt((string)aEl.Element(ns + "ResourceUID"));
                    if (tUid > 0 && resByUid.TryGetValue(rUid, out string rName))
                    {
                        if (!taskResources.TryGetValue(tUid, out var list))
                        {
                            list = new List<string>();
                            taskResources[tUid] = list;
                        }
                        if (!list.Contains(rName, StringComparer.OrdinalIgnoreCase))
                            list.Add(rName);
                    }
                }
            }

            HashSet<int> wantedText = textIndices != null && textIndices.Count > 0 ? new HashSet<int>(textIndices) : null;
            XElement tasksContainer = root.Element(ns + "Tasks");
            if (tasksContainer != null)
            {
                foreach (XElement tEl in tasksContainer.Elements(ns + "Task"))
                {
                    int id = ParseInt((string)tEl.Element(ns + "ID"));
                    if (id == 0) continue; // Project summary row 0

                    int uid = ParseInt((string)tEl.Element(ns + "UID"));
                    var rec = new MspTaskRecord
                    {
                        UniqueId = uid,
                        Id = id,
                        Wbs = (string)tEl.Element(ns + "WBS") ?? string.Empty,
                        OutlineNumber = (string)tEl.Element(ns + "OutlineNumber") ?? string.Empty,
                        OutlineLevel = ParseInt((string)tEl.Element(ns + "OutlineLevel")),
                        Name = (string)tEl.Element(ns + "Name") ?? string.Empty,
                        Summary = string.Equals((string)tEl.Element(ns + "Summary"), "1", StringComparison.Ordinal),
                        Milestone = string.Equals((string)tEl.Element(ns + "Milestone"), "1", StringComparison.Ordinal),
                        Start = NormalizeIsoDate((string)tEl.Element(ns + "Start")),
                        Finish = NormalizeIsoDate((string)tEl.Element(ns + "Finish")),
                        ActualStart = NormalizeIsoDate((string)tEl.Element(ns + "ActualStart")),
                        ActualFinish = NormalizeIsoDate((string)tEl.Element(ns + "ActualFinish")),
                        Duration = (string)tEl.Element(ns + "Duration") ?? string.Empty,
                        PercentComplete = ParseDouble((string)tEl.Element(ns + "PercentComplete")),
                        Cost = ParseDouble((string)tEl.Element(ns + "Cost")) / 100.0,
                        Notes = (string)tEl.Element(ns + "Notes") ?? string.Empty,
                        ResourceNames = taskResources.TryGetValue(uid, out var rList) ? string.Join("; ", rList) : string.Empty
                    };

                    foreach (XElement ea in tEl.Elements(ns + "ExtendedAttribute"))
                    {
                        int fieldId = ParseInt((string)ea.Element(ns + "FieldID"));
                        if (MspdiTextFieldIdToIndex.TryGetValue(fieldId, out int idx))
                        {
                            if (wantedText == null || wantedText.Contains(idx))
                                rec.TextFields["text" + idx.ToString(CultureInfo.InvariantCulture)] = (string)ea.Element(ns + "Value") ?? string.Empty;
                        }
                    }

                    snap.Tasks.Add(rec);
                }
            }

            return snap;
        }

        private static JObject WriteFieldsMspdiXml(
            string filePath,
            List<(int UniqueId, Dictionary<string, string> Fields)> updates,
            bool dryRun,
            string token,
            bool createBackup)
        {
            XDocument doc = XDocument.Load(filePath);
            XElement root = doc.Root ?? throw new InvalidOperationException("Empty MSPDI XML document.");
            XNamespace ns = root.Name.Namespace;
            XElement tasksEl = root.Element(ns + "Tasks") ?? throw new InvalidOperationException("MSPDI XML has no <Tasks> element.");

            var taskByUid = new Dictionary<int, XElement>();
            foreach (XElement tEl in tasksEl.Elements(ns + "Task"))
                taskByUid[ParseInt((string)tEl.Element(ns + "UID"))] = tEl;

            var preview = new JArray();
            var missingUids = new JArray();
            int changedTasks = 0;

            foreach (var upd in updates)
            {
                if (!taskByUid.TryGetValue(upd.UniqueId, out XElement tEl))
                {
                    missingUids.Add(upd.UniqueId);
                    continue;
                }

                var fieldDiffs = new JObject();
                foreach (var kv in upd.Fields)
                {
                    if (!TryParseTextFieldIndex(kv.Key, out int textIdx) ||
                        !IndexToMspdiTextFieldId.TryGetValue(textIdx, out int fieldId))
                        throw new ArgumentException("Unsupported MSPDI field (expected text1..text30): " + kv.Key);

                    string fieldIdStr = fieldId.ToString(CultureInfo.InvariantCulture);
                    XElement existingEa = tEl.Elements(ns + "ExtendedAttribute")
                        .FirstOrDefault(e => string.Equals((string)e.Element(ns + "FieldID"), fieldIdStr, StringComparison.Ordinal));
                    string oldVal = (string)existingEa?.Element(ns + "Value") ?? string.Empty;

                    fieldDiffs[kv.Key] = new JObject { ["old"] = oldVal, ["new"] = kv.Value };

                    if (!dryRun)
                    {
                        if (existingEa != null)
                        {
                            XElement valEl = existingEa.Element(ns + "Value");
                            if (valEl != null) valEl.Value = kv.Value;
                            else existingEa.Add(new XElement(ns + "Value", kv.Value));
                        }
                        else
                        {
                            tEl.Add(new XElement(ns + "ExtendedAttribute",
                                new XElement(ns + "FieldID", fieldIdStr),
                                new XElement(ns + "Value", kv.Value)));
                        }
                    }
                }

                changedTasks++;
                preview.Add(new JObject
                {
                    ["unique_id"] = upd.UniqueId,
                    ["name"] = (string)tEl.Element(ns + "Name") ?? string.Empty,
                    ["fields"] = fieldDiffs
                });
            }

            string backupPath = null;
            if (!dryRun && changedTasks > 0)
            {
                if (createBackup)
                {
                    backupPath = filePath + ".bak";
                    File.Copy(filePath, backupPath, overwrite: true);
                }
                doc.Save(filePath);
            }

            var resp = new JObject
            {
                ["operation"] = "write_fields",
                ["backend"] = "mspdi_xml",
                ["file_path"] = filePath,
                ["dry_run"] = dryRun,
                ["applied"] = !dryRun && changedTasks > 0,
                ["updated_tasks"] = changedTasks,
                ["missing_unique_ids"] = missingUids,
                ["changes"] = preview
            };
            if (dryRun) resp["confirmation_token"] = token;
            if (!string.IsNullOrEmpty(backupPath)) resp["backup_path"] = backupPath;
            return resp;
        }

        private static JObject AddTasksMspdiXml(
            string filePath,
            List<JObject> specs,
            bool dryRun,
            string token,
            bool createBackup)
        {
            XDocument doc = XDocument.Load(filePath);
            XElement root = doc.Root ?? throw new InvalidOperationException("Empty MSPDI XML document.");
            XNamespace ns = root.Name.Namespace;
            XElement tasksEl = root.Element(ns + "Tasks") ?? throw new InvalidOperationException("MSPDI XML has no <Tasks> element.");

            var allTasks = tasksEl.Elements(ns + "Task").ToList();
            int nextUid = allTasks.Select(t => ParseInt((string)t.Element(ns + "UID"))).DefaultIfEmpty(0).Max() + 1;
            int nextId = allTasks.Select(t => ParseInt((string)t.Element(ns + "ID"))).DefaultIfEmpty(0).Max() + 1;
            var byUid = allTasks.ToDictionary(t => ParseInt((string)t.Element(ns + "UID")), t => t);

            var added = new JArray();
            foreach (JObject spec in specs)
            {
                string name = (spec.Value<string>("name") ?? string.Empty).Trim();
                int? afterUid = spec.Value<int?>("after_unique_id") ?? spec.Value<int?>("copy_dates_from_unique_id");
                XElement refEl = afterUid.HasValue && byUid.TryGetValue(afterUid.Value, out XElement r) ? r : null;

                string start = NormalizeIsoDate(spec.Value<string>("start")) ?? NormalizeIsoDate((string)refEl?.Element(ns + "Start"));
                string finish = NormalizeIsoDate(spec.Value<string>("finish")) ?? NormalizeIsoDate((string)refEl?.Element(ns + "Finish"));
                int outlineLevel = spec.Value<int?>("outline_level") ?? (refEl != null ? ParseInt((string)refEl.Element(ns + "OutlineLevel")) : 1);

                int newUid = nextUid++;
                int newId = nextId++;

                if (!dryRun)
                {
                    var newTask = new XElement(ns + "Task",
                        new XElement(ns + "UID", newUid),
                        new XElement(ns + "ID", newId),
                        new XElement(ns + "Name", name),
                        new XElement(ns + "Type", 0),
                        new XElement(ns + "Summary", 0),
                        new XElement(ns + "OutlineLevel", outlineLevel));
                    if (!string.IsNullOrEmpty(start)) newTask.Add(new XElement(ns + "Start", start));
                    if (!string.IsNullOrEmpty(finish)) newTask.Add(new XElement(ns + "Finish", finish));

                    foreach (var kv in ExtractTextFieldsFromSpec(spec))
                    {
                        if (TryParseTextFieldIndex(kv.Key, out int ti) && IndexToMspdiTextFieldId.TryGetValue(ti, out int fid))
                        {
                            newTask.Add(new XElement(ns + "ExtendedAttribute",
                                new XElement(ns + "FieldID", fid),
                                new XElement(ns + "Value", kv.Value)));
                        }
                    }

                    if (refEl != null) refEl.AddAfterSelf(newTask);
                    else tasksEl.Add(newTask);
                    byUid[newUid] = newTask;
                }

                added.Add(new JObject
                {
                    ["unique_id"] = newUid,
                    ["id"] = newId,
                    ["name"] = name,
                    ["outline_level"] = outlineLevel,
                    ["start"] = start,
                    ["finish"] = finish,
                    ["after_unique_id"] = afterUid
                });
            }

            string backupPath = null;
            if (!dryRun && added.Count > 0)
            {
                if (createBackup)
                {
                    backupPath = filePath + ".bak";
                    File.Copy(filePath, backupPath, overwrite: true);
                }
                doc.Save(filePath);
            }

            var resp = new JObject
            {
                ["operation"] = "add_tasks",
                ["backend"] = "mspdi_xml",
                ["file_path"] = filePath,
                ["dry_run"] = dryRun,
                ["applied"] = !dryRun && added.Count > 0,
                ["added_count"] = added.Count,
                ["tasks"] = added
            };
            if (dryRun) resp["confirmation_token"] = token;
            if (!string.IsNullOrEmpty(backupPath)) resp["backup_path"] = backupPath;
            return resp;
        }

        private static void WriteMspdiXmlFile(string xmlPath, MspProjectSnapshot snap)
        {
            var tasksEl = new XElement(MspdiNs + "Tasks");
            foreach (var t in snap.Tasks)
            {
                var tEl = new XElement(MspdiNs + "Task",
                    new XElement(MspdiNs + "UID", t.UniqueId),
                    new XElement(MspdiNs + "ID", t.Id),
                    new XElement(MspdiNs + "Name", t.Name ?? string.Empty),
                    new XElement(MspdiNs + "WBS", t.Wbs ?? string.Empty),
                    new XElement(MspdiNs + "OutlineNumber", t.OutlineNumber ?? string.Empty),
                    new XElement(MspdiNs + "OutlineLevel", t.OutlineLevel),
                    new XElement(MspdiNs + "Summary", t.Summary ? 1 : 0),
                    new XElement(MspdiNs + "Milestone", t.Milestone ? 1 : 0),
                    new XElement(MspdiNs + "PercentComplete", Math.Round(t.PercentComplete, 0)));
                if (!string.IsNullOrEmpty(t.Start)) tEl.Add(new XElement(MspdiNs + "Start", t.Start));
                if (!string.IsNullOrEmpty(t.Finish)) tEl.Add(new XElement(MspdiNs + "Finish", t.Finish));
                if (!string.IsNullOrEmpty(t.ActualStart)) tEl.Add(new XElement(MspdiNs + "ActualStart", t.ActualStart));
                if (!string.IsNullOrEmpty(t.ActualFinish)) tEl.Add(new XElement(MspdiNs + "ActualFinish", t.ActualFinish));

                foreach (var kv in t.TextFields)
                {
                    if (!string.IsNullOrEmpty(kv.Value) &&
                        TryParseTextFieldIndex(kv.Key, out int ti) &&
                        IndexToMspdiTextFieldId.TryGetValue(ti, out int fid))
                    {
                        tEl.Add(new XElement(MspdiNs + "ExtendedAttribute",
                            new XElement(MspdiNs + "FieldID", fid),
                            new XElement(MspdiNs + "Value", kv.Value)));
                    }
                }
                tasksEl.Add(tEl);
            }

            var resourcesEl = new XElement(MspdiNs + "Resources");
            foreach (var r in snap.Resources)
            {
                resourcesEl.Add(new XElement(MspdiNs + "Resource",
                    new XElement(MspdiNs + "UID", r.UniqueId),
                    new XElement(MspdiNs + "ID", r.Id),
                    new XElement(MspdiNs + "Name", r.Name ?? string.Empty)));
            }

            var projectEl = new XElement(MspdiNs + "Project",
                new XElement(MspdiNs + "Name", snap.ProjectName ?? string.Empty),
                tasksEl,
                resourcesEl);
            if (!string.IsNullOrEmpty(snap.StartDate)) projectEl.AddFirst(new XElement(MspdiNs + "StartDate", snap.StartDate));
            if (!string.IsNullOrEmpty(snap.FinishDate)) projectEl.AddFirst(new XElement(MspdiNs + "FinishDate", snap.FinishDate));

            new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), projectEl).Save(xmlPath);
        }

        // ------------------------------------------------------------------
        // MS Project COM Backend (.mpp via late-binding on STA thread)
        // ------------------------------------------------------------------

        private static T RunOnStaThread<T>(Func<T> action)
        {
            T result = default;
            Exception captured = null;
            var thread = new Thread(() =>
            {
                try { result = action(); }
                catch (Exception ex) { captured = ex; }
            });
            thread.IsBackground = true;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (captured != null) throw new InvalidOperationException(captured.Message, captured);
            return result;
        }

        private static object CreateMsProjectComApp()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                throw new PlatformNotSupportedException("Direct .mpp COM automation requires Windows with Microsoft Project installed. Export to MSPDI .xml for cross-platform reading.");

            Type progType = Type.GetTypeFromProgID("MSProject.Application");
            if (progType == null)
                throw new InvalidOperationException("Microsoft Project is not installed or registered (COM ProgID 'MSProject.Application' not found). Export the schedule to MSPDI XML (.xml) to read it without MS Project.");

            return Activator.CreateInstance(progType);
        }

        private static MspProjectSnapshot LoadFromMppCom(string filePath, List<int> textIndices, bool includeResources)
        {
            List<int> indicesToRead = textIndices != null && textIndices.Count > 0
                ? textIndices
                : Enumerable.Range(1, 10).ToList();

            return RunOnStaThread(() =>
            {
                object app = null;
                object project = null;
                try
                {
                    app = CreateMsProjectComApp();
                    SetComProp(app, "Visible", false);
                    SetComProp(app, "DisplayAlerts", false);

                    // FileOpenEx(Name, ReadOnly:=true)
                    InvokeCom(app, "FileOpenEx", filePath, true);
                    project = GetComProp(app, "ActiveProject");
                    if (project == null)
                        throw new InvalidOperationException("MS Project failed to open: " + filePath);

                    var snap = new MspProjectSnapshot
                    {
                        SourcePath = filePath,
                        Backend = "msproject_com",
                        ProjectName = Convert.ToString(GetComProp(project, "Name"), CultureInfo.InvariantCulture) ?? Path.GetFileNameWithoutExtension(filePath),
                        StartDate = FormatComDate(GetComProp(project, "ProjectStart")),
                        FinishDate = FormatComDate(GetComProp(project, "ProjectFinish"))
                    };

                    object tasks = GetComProp(project, "Tasks");
                    int taskCount = Convert.ToInt32(GetComProp(tasks, "Count"), CultureInfo.InvariantCulture);
                    for (int i = 1; i <= taskCount; i++)
                    {
                        object t = GetComIndexed(tasks, i);
                        if (t == null) continue;
                        try
                        {
                            var rec = new MspTaskRecord
                            {
                                UniqueId = SafeComInt(t, "UniqueID"),
                                Id = SafeComInt(t, "ID"),
                                Wbs = SafeComStr(t, "WBS"),
                                OutlineNumber = SafeComStr(t, "OutlineNumber"),
                                OutlineLevel = SafeComInt(t, "OutlineLevel"),
                                Name = SafeComStr(t, "Name"),
                                Summary = SafeComBool(t, "Summary"),
                                Milestone = SafeComBool(t, "Milestone"),
                                Start = FormatComDate(GetComPropSafe(t, "Start")),
                                Finish = FormatComDate(GetComPropSafe(t, "Finish")),
                                ActualStart = FormatComDate(GetComPropSafe(t, "ActualStart")),
                                ActualFinish = FormatComDate(GetComPropSafe(t, "ActualFinish")),
                                Duration = SafeComStr(t, "Duration"),
                                PercentComplete = SafeComDouble(t, "PercentComplete"),
                                Cost = SafeComDouble(t, "Cost"),
                                ResourceNames = SafeComStr(t, "ResourceNames"),
                                Notes = SafeComStr(t, "Notes")
                            };

                            foreach (int ti in indicesToRead)
                            {
                                string val = SafeComStr(t, "Text" + ti.ToString(CultureInfo.InvariantCulture));
                                if (!string.IsNullOrEmpty(val))
                                    rec.TextFields["text" + ti.ToString(CultureInfo.InvariantCulture)] = val;
                            }

                            snap.Tasks.Add(rec);
                        }
                        finally { SafeReleaseCom(t); }
                    }
                    SafeReleaseCom(tasks);

                    if (includeResources)
                    {
                        object resources = GetComProp(project, "Resources");
                        int resCount = Convert.ToInt32(GetComProp(resources, "Count"), CultureInfo.InvariantCulture);
                        for (int i = 1; i <= resCount; i++)
                        {
                            object r = GetComIndexed(resources, i);
                            if (r == null) continue;
                            try
                            {
                                snap.Resources.Add(new MspResourceRecord
                                {
                                    UniqueId = SafeComInt(r, "UniqueID"),
                                    Id = SafeComInt(r, "ID"),
                                    Name = SafeComStr(r, "Name"),
                                    Type = SafeComStr(r, "Type"),
                                    Cost = SafeComDouble(r, "Cost")
                                });
                            }
                            finally { SafeReleaseCom(r); }
                        }
                        SafeReleaseCom(resources);
                    }

                    // pjDoNotSave = 0
                    try { InvokeCom(app, "FileCloseEx", 0); } catch { }
                    return snap;
                }
                finally
                {
                    SafeReleaseCom(project);
                    if (app != null)
                    {
                        try { InvokeCom(app, "Quit", 0); } catch { }
                        SafeReleaseCom(app);
                    }
                }
            });
        }

        private static JObject WriteFieldsMppCom(
            string filePath,
            List<(int UniqueId, Dictionary<string, string> Fields)> updates,
            bool dryRun,
            string token,
            bool createBackup)
        {
            return RunOnStaThread(() =>
            {
                string backupPath = null;
                if (!dryRun && createBackup)
                {
                    backupPath = filePath + ".bak";
                    File.Copy(filePath, backupPath, overwrite: true);
                }

                object app = null;
                object project = null;
                try
                {
                    app = CreateMsProjectComApp();
                    SetComProp(app, "Visible", false);
                    SetComProp(app, "DisplayAlerts", false);

                    InvokeCom(app, "FileOpenEx", filePath, dryRun);
                    project = GetComProp(app, "ActiveProject");
                    if (project == null)
                        throw new InvalidOperationException("MS Project failed to open: " + filePath);

                    object tasks = GetComProp(project, "Tasks");
                    var byUid = new Dictionary<int, object>();
                    int count = Convert.ToInt32(GetComProp(tasks, "Count"), CultureInfo.InvariantCulture);
                    for (int i = 1; i <= count; i++)
                    {
                        object t = GetComIndexed(tasks, i);
                        if (t == null) continue;
                        byUid[SafeComInt(t, "UniqueID")] = t;
                    }

                    var preview = new JArray();
                    var missingUids = new JArray();
                    int changedTasks = 0;

                    foreach (var upd in updates)
                    {
                        if (!byUid.TryGetValue(upd.UniqueId, out object t))
                        {
                            missingUids.Add(upd.UniqueId);
                            continue;
                        }

                        var diffs = new JObject();
                        foreach (var kv in upd.Fields)
                        {
                            string comProp = ToComFieldPropertyName(kv.Key);
                            string oldVal = SafeComStr(t, comProp);
                            if (!dryRun)
                                SetComProp(t, comProp, kv.Value);
                            string readBack = dryRun ? kv.Value : SafeComStr(t, comProp);
                            diffs[kv.Key] = new JObject { ["old"] = oldVal, ["new"] = readBack };
                        }

                        changedTasks++;
                        preview.Add(new JObject
                        {
                            ["unique_id"] = upd.UniqueId,
                            ["name"] = SafeComStr(t, "Name"),
                            ["fields"] = diffs
                        });
                    }

                    foreach (var t in byUid.Values) SafeReleaseCom(t);
                    SafeReleaseCom(tasks);

                    if (!dryRun && changedTasks > 0)
                        InvokeCom(app, "FileSave");

                    try { InvokeCom(app, "FileCloseEx", 0); } catch { }

                    var resp = new JObject
                    {
                        ["operation"] = "write_fields",
                        ["backend"] = "msproject_com",
                        ["file_path"] = filePath,
                        ["dry_run"] = dryRun,
                        ["applied"] = !dryRun && changedTasks > 0,
                        ["updated_tasks"] = changedTasks,
                        ["missing_unique_ids"] = missingUids,
                        ["changes"] = preview
                    };
                    if (dryRun) resp["confirmation_token"] = token;
                    if (!string.IsNullOrEmpty(backupPath)) resp["backup_path"] = backupPath;
                    return resp;
                }
                finally
                {
                    SafeReleaseCom(project);
                    if (app != null)
                    {
                        try { InvokeCom(app, "Quit", 0); } catch { }
                        SafeReleaseCom(app);
                    }
                }
            });
        }

        private static JObject AddTasksMppCom(
            string filePath,
            List<JObject> specs,
            bool dryRun,
            string token,
            bool createBackup)
        {
            return RunOnStaThread(() =>
            {
                string backupPath = null;
                if (!dryRun && createBackup)
                {
                    backupPath = filePath + ".bak";
                    File.Copy(filePath, backupPath, overwrite: true);
                }

                object app = null;
                object project = null;
                try
                {
                    app = CreateMsProjectComApp();
                    SetComProp(app, "Visible", false);
                    SetComProp(app, "DisplayAlerts", false);

                    InvokeCom(app, "FileOpenEx", filePath, dryRun);
                    project = GetComProp(app, "ActiveProject");
                    if (project == null)
                        throw new InvalidOperationException("MS Project failed to open: " + filePath);

                    object tasks = GetComProp(project, "Tasks");
                    var added = new JArray();

                    foreach (JObject spec in specs)
                    {
                        string name = (spec.Value<string>("name") ?? string.Empty).Trim();
                        int? afterUid = spec.Value<int?>("after_unique_id") ?? spec.Value<int?>("copy_dates_from_unique_id");

                        object refTask = null;
                        int? insertBeforeId = null;
                        string inheritedStart = null;
                        string inheritedFinish = null;
                        int? inheritedLevel = null;

                        if (afterUid.HasValue)
                        {
                            try { refTask = GetComProp(tasks, "UniqueID", afterUid.Value); } catch { refTask = null; }
                            if (refTask != null)
                            {
                                int refId = SafeComInt(refTask, "ID");
                                int totalNow = Convert.ToInt32(GetComProp(tasks, "Count"), CultureInfo.InvariantCulture);
                                if (refId > 0 && refId < totalNow)
                                    insertBeforeId = refId + 1;
                                inheritedStart = FormatComDate(GetComPropSafe(refTask, "Start"));
                                inheritedFinish = FormatComDate(GetComPropSafe(refTask, "Finish"));
                                inheritedLevel = SafeComInt(refTask, "OutlineLevel");
                                SafeReleaseCom(refTask);
                            }
                        }

                        string start = NormalizeIsoDate(spec.Value<string>("start")) ?? inheritedStart;
                        string finish = NormalizeIsoDate(spec.Value<string>("finish")) ?? inheritedFinish;
                        int outlineLevel = spec.Value<int?>("outline_level") ?? inheritedLevel ?? 1;

                        if (dryRun)
                        {
                            added.Add(new JObject
                            {
                                ["name"] = name,
                                ["after_unique_id"] = afterUid,
                                ["outline_level"] = outlineLevel,
                                ["start"] = start,
                                ["finish"] = finish
                            });
                            continue;
                        }

                        object created = insertBeforeId.HasValue
                            ? InvokeCom(tasks, "Add", name, insertBeforeId.Value)
                            : InvokeCom(tasks, "Add", name);
                        try
                        {
                            if (outlineLevel > 0)
                            {
                                try { SetComProp(created, "OutlineLevel", outlineLevel); } catch { }
                            }
                            if (!string.IsNullOrEmpty(start) && DateTime.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime sdt))
                                SetComProp(created, "Start", sdt);
                            if (!string.IsNullOrEmpty(finish) && DateTime.TryParse(finish, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime fdt))
                                SetComProp(created, "Finish", fdt);

                            foreach (var kv in ExtractTextFieldsFromSpec(spec))
                                SetComProp(created, ToComFieldPropertyName(kv.Key), kv.Value);

                            added.Add(new JObject
                            {
                                ["unique_id"] = SafeComInt(created, "UniqueID"),
                                ["id"] = SafeComInt(created, "ID"),
                                ["name"] = SafeComStr(created, "Name"),
                                ["outline_level"] = SafeComInt(created, "OutlineLevel"),
                                ["start"] = FormatComDate(GetComPropSafe(created, "Start")),
                                ["finish"] = FormatComDate(GetComPropSafe(created, "Finish"))
                            });
                        }
                        finally { SafeReleaseCom(created); }
                    }

                    SafeReleaseCom(tasks);

                    if (!dryRun && added.Count > 0)
                        InvokeCom(app, "FileSave");

                    try { InvokeCom(app, "FileCloseEx", 0); } catch { }

                    var resp = new JObject
                    {
                        ["operation"] = "add_tasks",
                        ["backend"] = "msproject_com",
                        ["file_path"] = filePath,
                        ["dry_run"] = dryRun,
                        ["applied"] = !dryRun && added.Count > 0,
                        ["added_count"] = added.Count,
                        ["tasks"] = added
                    };
                    if (dryRun) resp["confirmation_token"] = token;
                    if (!string.IsNullOrEmpty(backupPath)) resp["backup_path"] = backupPath;
                    return resp;
                }
                finally
                {
                    SafeReleaseCom(project);
                    if (app != null)
                    {
                        try { InvokeCom(app, "Quit", 0); } catch { }
                        SafeReleaseCom(app);
                    }
                }
            });
        }

        // ------------------------------------------------------------------
        // COM Reflection & Utility Helpers
        // ------------------------------------------------------------------

        private static object GetComProp(object target, string name, params object[] args)
            => target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, args.Length == 0 ? null : args);

        private static object GetComPropSafe(object target, string name)
        {
            try { return GetComProp(target, name); } catch { return null; }
        }

        private static object GetComIndexed(object target, int index)
            => target.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, target, new object[] { index });

        private static void SetComProp(object target, string name, object value)
            => target.GetType().InvokeMember(name, BindingFlags.SetProperty, null, target, new[] { value });

        private static object InvokeCom(object target, string name, params object[] args)
            => target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args.Length == 0 ? null : args);

        private static void SafeReleaseCom(object obj)
        {
            if (obj != null && RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && Marshal.IsComObject(obj))
            {
                try { Marshal.FinalReleaseComObject(obj); } catch { }
            }
        }

        private static string SafeComStr(object t, string prop)
            => Convert.ToString(GetComPropSafe(t, prop), CultureInfo.InvariantCulture) ?? string.Empty;

        private static int SafeComInt(object t, string prop)
        {
            object v = GetComPropSafe(t, prop);
            if (v == null) return 0;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        private static double SafeComDouble(object t, string prop)
        {
            object v = GetComPropSafe(t, prop);
            if (v == null) return 0.0;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0.0; }
        }

        private static bool SafeComBool(object t, string prop)
        {
            object v = GetComPropSafe(t, prop);
            if (v == null) return false;
            try { return Convert.ToBoolean(v, CultureInfo.InvariantCulture); } catch { return false; }
        }

        private static string FormatComDate(object v)
        {
            if (v == null) return null;
            if (v is DateTime dt)
                return dt.Year < 1900 ? null : dt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            string s = Convert.ToString(v, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(s) || string.Equals(s, "NA", StringComparison.OrdinalIgnoreCase))
                return null;
            return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed)
                ? parsed.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
                : null;
        }

        private static string RequireExistingFile(JObject args)
        {
            string filePath = (args?.Value<string>("file_path") ?? args?.Value<string>("path") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("file_path is required.");
            if (!File.Exists(filePath))
                throw new FileNotFoundException("MS Project file not found: " + filePath, filePath);
            return Path.GetFullPath(filePath);
        }

        private static List<int> ParseTextFieldIndices(JArray arr)
        {
            var indices = new List<int>();
            if (arr == null) return indices;
            foreach (JToken tok in arr)
            {
                if (tok.Type == JTokenType.Integer)
                {
                    int n = tok.Value<int>();
                    if (n >= 1 && n <= 30 && !indices.Contains(n)) indices.Add(n);
                }
                else
                {
                    string s = (tok.Value<string>() ?? string.Empty).Trim();
                    if (TryParseTextFieldIndex(s, out int n) && !indices.Contains(n))
                        indices.Add(n);
                }
            }
            return indices;
        }

        private static string NormalizeTextFieldName(string raw)
        {
            string s = (raw ?? string.Empty).Trim().ToLowerInvariant().Replace(" ", "");
            if (s.StartsWith("texto", StringComparison.Ordinal))
                s = "text" + s.Substring(5);
            return s;
        }

        private static bool TryParseTextFieldIndex(string name, out int index)
        {
            index = 0;
            string norm = NormalizeTextFieldName(name);
            if (!norm.StartsWith("text", StringComparison.Ordinal)) return false;
            return int.TryParse(norm.Substring(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out index) &&
                   index >= 1 && index <= 30;
        }

        private static string ToComFieldPropertyName(string key)
        {
            string norm = NormalizeTextFieldName(key);
            if (TryParseTextFieldIndex(norm, out int idx))
                return "Text" + idx.ToString(CultureInfo.InvariantCulture);
            switch (norm)
            {
                case "name": return "Name";
                case "notes": return "Notes";
                case "wbs": return "WBS";
                case "percent_complete": return "PercentComplete";
                default:
                    throw new ArgumentException("Unsupported MS Project field: " + key + " (supported: text1..text30, texto1..texto30, name, notes, wbs, percent_complete).");
            }
        }

        private static Dictionary<string, string> ExtractTextFieldsFromSpec(JObject spec)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (spec["fields"] is JObject fObj)
            {
                foreach (var p in fObj.Properties())
                    map[NormalizeTextFieldName(p.Name)] = p.Value.Type == JTokenType.Null ? string.Empty : (p.Value.Value<string>() ?? string.Empty);
            }
            foreach (var p in spec.Properties())
            {
                if (TryParseTextFieldIndex(p.Name, out _))
                    map[NormalizeTextFieldName(p.Name)] = p.Value.Type == JTokenType.Null ? string.Empty : (p.Value.Value<string>() ?? string.Empty);
            }
            return map;
        }

        private static string ComputeConfirmationToken(string toolName, string filePath, object payload)
        {
            string canonical = toolName + "|" + filePath.ToLowerInvariant() + "|" + JsonConvert.SerializeObject(payload, Formatting.None);
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical));
                return "msp_" + BitConverter.ToString(hash, 0, 8).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string NormalizeIsoDate(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (DateTime.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
                return dt.Year < 1900 ? null : dt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            return null;
        }

        private static int ParseInt(string s)
            => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;

        private static double ParseDouble(string s)
            => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;

        private static string Csv(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "project";
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.ToString().Trim('_');
        }
    }
}
