using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Timeliner;
using Newtonsoft.Json.Linq;

namespace Scio.Navisworks
{
    /// <summary>
    /// Clean-room Navisworks Manage TimeLiner (4D) command handlers:
    /// task hierarchy CRUD, selection/search attachment, task types &amp; appearances,
    /// CSV export, and date-driven 4D simulation &amp; viewport visualization.
    /// </summary>
    internal static class NavisTimelinerCommands
    {
        private static DocumentTimeliner RequireTimeliner(Document doc)
        {
            DocumentTimeliner tl = doc.GetTimeliner();
            if (tl == null)
                throw new InvalidOperationException("TimeLiner is unavailable in this Navisworks session.");
            return tl;
        }

        public static JObject Timeliner(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            DocumentTimeliner tl = RequireTimeliner(doc);
            string op = (args.Value<string>("operation") ?? "summary").Trim().ToLowerInvariant();

            switch (op)
            {
                case "summary":
                    return Summary(tl);
                case "list":
                    return ListTasks(doc, tl, args);
                case "export_csv":
                    return ExportCsv(doc, tl, args);
                case "create_task":
                    return CreateTask(doc, tl, args);
                case "update_task":
                    return UpdateTask(doc, tl, args);
                case "delete_task":
                    return DeleteTask(tl, args);
                case "attach_selection":
                    return AttachSelection(doc, tl, args);
                case "select_task_items":
                    return SelectTaskItems(doc, tl, args);
                case "recalculate":
                    return Recalculate(tl, args);
                case "create_task_type":
                    return CreateTaskType(tl, args);
                default:
                    throw new ArgumentException("Unsupported navis_timeliner operation: " + op);
            }
        }

        public static JObject Simulate(JObject args)
        {
            Document doc = NavisCommands.RequireDoc();
            DocumentTimeliner tl = RequireTimeliner(doc);
            string op = (args.Value<string>("operation") ?? "inspect_date").Trim().ToLowerInvariant();

            switch (op)
            {
                case "inspect_date":
                    return InspectDate(doc, tl, args);
                case "apply_date":
                    return ApplyDate(doc, tl, args);
                case "reset_view":
                    return ResetView(doc);
                case "select_by_date":
                    return SelectByDate(doc, tl, args);
                default:
                    throw new ArgumentException("Unsupported navis_timeliner_simulate operation: " + op);
            }
        }

        // ------------------------------------------------------------------
        // TimeLiner Management Operations
        // ------------------------------------------------------------------

        private static JObject Summary(DocumentTimeliner tl)
        {
            var flat = new List<TaskEntry>();
            CollectTasks(tl.TasksRoot, string.Empty, 0, flat);

            DateTime? minPlanned = null, maxPlanned = null;
            DateTime? minActual = null, maxActual = null;
            double totalMaterial = 0, totalLabor = 0, totalEquipment = 0, totalSubcontractor = 0, totalCost = 0;
            int attachedCount = 0, leafCount = 0;

            foreach (TaskEntry e in flat)
            {
                TimelinerTask t = e.Task;
                bool isLeaf = t.Children == null || t.Children.Count == 0;
                if (isLeaf) leafCount++;

                if (t.PlannedStartDate.HasValue && (!minPlanned.HasValue || t.PlannedStartDate.Value < minPlanned.Value))
                    minPlanned = t.PlannedStartDate.Value;
                if (t.PlannedEndDate.HasValue && (!maxPlanned.HasValue || t.PlannedEndDate.Value > maxPlanned.Value))
                    maxPlanned = t.PlannedEndDate.Value;
                if (t.ActualStartDate.HasValue && (!minActual.HasValue || t.ActualStartDate.Value < minActual.Value))
                    minActual = t.ActualStartDate.Value;
                if (t.ActualEndDate.HasValue && (!maxActual.HasValue || t.ActualEndDate.Value > maxActual.Value))
                    maxActual = t.ActualEndDate.Value;

                if (t.Selection != null && !t.Selection.IsClear)
                    attachedCount++;

                // Sum leaf costs to avoid double-counting summary rollups.
                if (isLeaf)
                {
                    if (t.MaterialCost.HasValue) totalMaterial += t.MaterialCost.Value;
                    if (t.LaborCost.HasValue) totalLabor += t.LaborCost.Value;
                    if (t.EquipmentCost.HasValue) totalEquipment += t.EquipmentCost.Value;
                    if (t.SubcontractorCost.HasValue) totalSubcontractor += t.SubcontractorCost.Value;
                    if (t.TotalCost.HasValue) totalCost += t.TotalCost.Value;
                }
            }

            var taskTypes = new JArray();
            if (tl.SimulationTaskTypes != null)
            {
                foreach (SavedItem si in tl.SimulationTaskTypes)
                {
                    if (si is SimulationTaskType stt)
                    {
                        taskTypes.Add(new JObject
                        {
                            ["name"] = stt.DisplayName ?? string.Empty,
                            ["start_appearance"] = FormatStatus(stt.StartStatus),
                            ["end_appearance"] = FormatStatus(stt.EndStatus)
                        });
                    }
                }
            }

            var appearances = new JArray();
            if (tl.SimulationAppearances != null)
            {
                foreach (SavedItem si in tl.SimulationAppearances)
                {
                    if (si is SimulationAppearance app)
                    {
                        appearances.Add(new JObject
                        {
                            ["name"] = app.DisplayName ?? string.Empty,
                            ["color_rgb"] = app.Color != null
                                ? new JArray(Math.Round(app.Color.R, 3), Math.Round(app.Color.G, 3), Math.Round(app.Color.B, 3))
                                : null,
                            ["transparency"] = Math.Round(app.Transparency, 3)
                        });
                    }
                }
            }

            var dataSources = new JArray();
            if (tl.DataSources != null)
            {
                foreach (SavedItem si in tl.DataSources)
                {
                    if (si is TimelinerDataSource ds)
                    {
                        dataSources.Add(new JObject
                        {
                            ["name"] = ds.DisplayName ?? string.Empty,
                            ["provider"] = ds.DataSourceProviderName ?? string.Empty,
                            ["project_id"] = ds.ProjectIdentifier ?? string.Empty,
                            ["last_sync"] = ds.LastSyncTime == default(DateTime) ? null : ds.LastSyncTime.ToString("o", CultureInfo.InvariantCulture)
                        });
                    }
                }
            }

            return new JObject
            {
                ["operation"] = "summary",
                ["total_tasks"] = flat.Count,
                ["root_task_count"] = tl.Tasks?.Count ?? 0,
                ["leaf_task_count"] = leafCount,
                ["tasks_with_selection"] = attachedCount,
                ["planned_range"] = new JObject
                {
                    ["start"] = FormatDate(minPlanned),
                    ["end"] = FormatDate(maxPlanned)
                },
                ["actual_range"] = new JObject
                {
                    ["start"] = FormatDate(minActual),
                    ["end"] = FormatDate(maxActual)
                },
                ["leaf_costs"] = new JObject
                {
                    ["material"] = Math.Round(totalMaterial, 2),
                    ["labor"] = Math.Round(totalLabor, 2),
                    ["equipment"] = Math.Round(totalEquipment, 2),
                    ["subcontractor"] = Math.Round(totalSubcontractor, 2),
                    ["total"] = Math.Round(totalCost, 2)
                },
                ["task_types"] = taskTypes,
                ["appearances"] = appearances,
                ["data_sources"] = dataSources
            };
        }

        private static JObject ListTasks(Document doc, DocumentTimeliner tl, JObject args)
        {
            string nameFilter = (args.Value<string>("name_filter") ?? string.Empty).Trim();
            string typeFilter = (args.Value<string>("task_type") ?? string.Empty).Trim();
            string parentPath = (args.Value<string>("parent_path") ?? string.Empty).Trim();
            int limit = Math.Max(1, Math.Min(5000, args.Value<int?>("limit") ?? 200));

            GroupItem startRoot = tl.TasksRoot;
            string basePrefix = string.Empty;
            if (!string.IsNullOrEmpty(parentPath))
            {
                TaskEntry parent = ResolveTask(tl, parentPath, null, null);
                if (parent == null)
                    throw new InvalidOperationException("Parent task not found: " + parentPath);
                startRoot = parent.Task;
                basePrefix = parent.IndexPath;
            }

            var flat = new List<TaskEntry>();
            CollectTasks(startRoot, basePrefix, 0, flat);

            var rows = new JArray();
            foreach (TaskEntry e in flat)
            {
                if (rows.Count >= limit) break;
                if (!NavisCommands.Matches(e.Task.DisplayName, nameFilter) &&
                    !NavisCommands.Matches(e.Task.DisplayId, nameFilter) &&
                    !NavisCommands.Matches(e.Task.SynchronizationId, nameFilter))
                    continue;
                if (!string.IsNullOrEmpty(typeFilter) &&
                    !NavisCommands.Matches(e.Task.SimulationTaskTypeName, typeFilter))
                    continue;

                rows.Add(SerializeTask(e));
            }

            return new JObject
            {
                ["operation"] = "list",
                ["total_matching"] = rows.Count,
                ["tasks"] = rows
            };
        }

        private static JObject ExportCsv(Document doc, DocumentTimeliner tl, JObject args)
        {
            string nameFilter = (args.Value<string>("name_filter") ?? string.Empty).Trim();
            string typeFilter = (args.Value<string>("task_type") ?? string.Empty).Trim();
            int limit = Math.Max(1, Math.Min(50000, args.Value<int?>("limit") ?? 5000));

            var flat = new List<TaskEntry>();
            CollectTasks(tl.TasksRoot, string.Empty, 0, flat);

            string dataRoot = Environment.GetEnvironmentVariable("SCIO_DATA_ROOT");
            if (string.IsNullOrWhiteSpace(dataRoot))
                dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scio");
            string salidas = Path.Combine(dataRoot, "salidas");
            Directory.CreateDirectory(salidas);

            string safeDoc = NavisCommands.Sanitize(Path.GetFileNameWithoutExtension(doc.Title));
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string csvPath = Path.Combine(salidas, "navis_timeliner_" + safeDoc + "_" + stamp + ".csv");

            var lines = new List<string>
            {
                "index_path,depth,display_id,sync_id,display_name,task_type,planned_start,planned_end,actual_start,actual_end,progress_percent,task_status,is_enabled,has_selection,selection_summary,material_cost,labor_cost,equipment_cost,subcontractor_cost,total_cost"
            };

            int exported = 0;
            foreach (TaskEntry e in flat)
            {
                if (exported >= limit) break;
                TimelinerTask t = e.Task;
                if (!NavisCommands.Matches(t.DisplayName, nameFilter) &&
                    !NavisCommands.Matches(t.DisplayId, nameFilter))
                    continue;
                if (!string.IsNullOrEmpty(typeFilter) &&
                    !NavisCommands.Matches(t.SimulationTaskTypeName, typeFilter))
                    continue;

                bool hasSel = t.Selection != null && !t.Selection.IsClear;
                lines.Add(string.Join(",",
                    NavisCommands.Csv(e.IndexPath),
                    e.Depth.ToString(CultureInfo.InvariantCulture),
                    NavisCommands.Csv(t.DisplayId),
                    NavisCommands.Csv(t.SynchronizationId),
                    NavisCommands.Csv(t.DisplayName),
                    NavisCommands.Csv(t.SimulationTaskTypeName),
                    NavisCommands.Csv(FormatDate(t.PlannedStartDate)),
                    NavisCommands.Csv(FormatDate(t.PlannedEndDate)),
                    NavisCommands.Csv(FormatDate(t.ActualStartDate)),
                    NavisCommands.Csv(FormatDate(t.ActualEndDate)),
                    t.ProgressPercent.HasValue ? t.ProgressPercent.Value.ToString("0.##", CultureInfo.InvariantCulture) : "",
                    NavisCommands.Csv(t.TaskStatus.ToString()),
                    t.IsEnabled ? "true" : "false",
                    hasSel ? "true" : "false",
                    NavisCommands.Csv(hasSel ? t.Selection.DisplayString : ""),
                    FormatCostCsv(t.MaterialCost),
                    FormatCostCsv(t.LaborCost),
                    FormatCostCsv(t.EquipmentCost),
                    FormatCostCsv(t.SubcontractorCost),
                    FormatCostCsv(t.TotalCost)));
                exported++;
            }

            File.WriteAllLines(csvPath, lines, new UTF8Encoding(false));
            return new JObject
            {
                ["operation"] = "export_csv",
                ["rows_exported"] = exported,
                ["csv_path"] = csvPath
            };
        }

        private static JObject CreateTask(Document doc, DocumentTimeliner tl, JObject args)
        {
            string displayName = (args.Value<string>("display_name") ?? args.Value<string>("task_name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(displayName))
                throw new ArgumentException("display_name is required when operation='create_task'.");

            GroupItem parent = tl.TasksRoot;
            string parentPath = (args.Value<string>("parent_path") ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(parentPath))
            {
                TaskEntry p = ResolveTask(tl, parentPath, null, null);
                if (p == null)
                    throw new InvalidOperationException("Parent task not found: " + parentPath);
                parent = p.Task;
            }

            var task = new TimelinerTask
            {
                DisplayName = displayName,
                IsEnabled = args.Value<bool?>("is_enabled") ?? true
            };

            ApplyTaskFields(task, args);

            // Optional inline selection attachment on create.
            string selectionSetName = (args.Value<string>("selection_set") ?? string.Empty).Trim();
            bool useCurrent = args.Value<bool?>("use_current_selection") == true;
            if (!string.IsNullOrEmpty(selectionSetName))
            {
                AttachSelectionSetToTask(doc, task, selectionSetName);
            }
            else if (useCurrent)
            {
                ModelItemCollection cur = doc.CurrentSelection?.SelectedItems;
                if (cur != null && cur.Count > 0)
                    task.Selection.CopyFrom(cur);
            }

            int insertIndex = parent.Children?.Count ?? 0;
            tl.TaskAddCopy(parent, task);

            // Recalculate parent summary if added under a summary task.
            if (parent is TimelinerTask parentTask)
            {
                TryRecalculateSummaryTask(tl, parentPath);
            }

            string createdPath = string.IsNullOrEmpty(parentPath)
                ? insertIndex.ToString(CultureInfo.InvariantCulture)
                : parentPath + "." + insertIndex.ToString(CultureInfo.InvariantCulture);

            TaskEntry created = ResolveTask(tl, createdPath, displayName, null);
            return new JObject
            {
                ["operation"] = "create_task",
                ["created"] = true,
                ["task"] = created != null ? SerializeTask(created) : new JObject { ["display_name"] = displayName, ["index_path"] = createdPath }
            };
        }

        private static JObject UpdateTask(Document doc, DocumentTimeliner tl, JObject args)
        {
            TaskEntry target = RequireTargetTask(tl, args);
            TimelinerTask copy = target.Task.CreateCopy();

            string newName = (args.Value<string>("display_name") ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(newName))
                copy.DisplayName = newName;

            if (args["is_enabled"] != null)
                copy.IsEnabled = args.Value<bool>("is_enabled");

            ApplyTaskFields(copy, args);

            // Apply updated values via TaskEdit (preserves children).
            tl.TaskEdit(target.Parent, target.IndexInParent, copy);

            if (target.Parent is TimelinerTask)
            {
                int dot = target.IndexPath.LastIndexOf('.');
                if (dot > 0)
                    TryRecalculateSummaryTask(tl, target.IndexPath.Substring(0, dot));
            }

            TaskEntry refreshed = ResolveTask(tl, target.IndexPath, null, null);
            return new JObject
            {
                ["operation"] = "update_task",
                ["updated"] = true,
                ["task"] = refreshed != null ? SerializeTask(refreshed) : new JObject { ["index_path"] = target.IndexPath }
            };
        }

        private static JObject DeleteTask(DocumentTimeliner tl, JObject args)
        {
            TaskEntry target = RequireTargetTask(tl, args);
            string deletedName = target.Task.DisplayName ?? string.Empty;
            string deletedPath = target.IndexPath;

            tl.TaskRemoveAt(target.Parent, target.IndexInParent);

            return new JObject
            {
                ["operation"] = "delete_task",
                ["deleted"] = true,
                ["deleted_path"] = deletedPath,
                ["deleted_name"] = deletedName
            };
        }

        private static JObject AttachSelection(Document doc, DocumentTimeliner tl, JObject args)
        {
            TaskEntry target = RequireTargetTask(tl, args);
            string mode = (args.Value<string>("attach_mode") ?? "selection_set").Trim().ToLowerInvariant();
            TimelinerTask copy = target.Task.CreateCopy();
            int attachedItemCount = 0;

            if (mode == "clear")
            {
                copy.Selection.Clear();
            }
            else if (mode == "selection_set")
            {
                string setName = (args.Value<string>("selection_set") ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(setName))
                    throw new ArgumentException("selection_set is required when attach_mode='selection_set'.");
                attachedItemCount = AttachSelectionSetToTask(doc, copy, setName);
            }
            else if (mode == "current_selection")
            {
                ModelItemCollection cur = doc.CurrentSelection?.SelectedItems;
                if (cur == null || cur.Count == 0)
                    throw new InvalidOperationException("Current Navisworks selection is empty.");
                copy.Selection.CopyFrom(cur);
                attachedItemCount = cur.Count;
            }
            else if (mode == "search")
            {
                string nameContains = (args.Value<string>("search_name_contains") ?? string.Empty).Trim();
                string category = (args.Value<string>("search_category") ?? string.Empty).Trim();
                string property = (args.Value<string>("search_property") ?? string.Empty).Trim();
                string valueContains = (args.Value<string>("search_value") ?? string.Empty).Trim();
                int searchLimit = Math.Max(1, Math.Min(5000, args.Value<int?>("limit") ?? 1000));

                var hits = NavisCommands.FindItemsFast(doc, nameContains, category, property, valueContains, searchLimit);
                var col = new ModelItemCollection();
                foreach (ModelItem mi in hits) col.Add(mi);
                copy.Selection.CopyFrom(col);
                attachedItemCount = col.Count;
            }
            else
            {
                throw new ArgumentException("Unsupported attach_mode: " + mode);
            }

            tl.TaskEdit(target.Parent, target.IndexInParent, copy);

            return new JObject
            {
                ["operation"] = "attach_selection",
                ["attach_mode"] = mode,
                ["task_path"] = target.IndexPath,
                ["task_name"] = target.Task.DisplayName ?? string.Empty,
                ["attached_item_count"] = attachedItemCount,
                ["selection_summary"] = copy.Selection.IsClear ? "" : (copy.Selection.DisplayString ?? "")
            };
        }

        private static JObject SelectTaskItems(Document doc, DocumentTimeliner tl, JObject args)
        {
            TaskEntry target = RequireTargetTask(tl, args);
            ModelItemCollection items = GetTaskItems(doc, target.Task);
            doc.CurrentSelection.CopyFrom(items);

            return new JObject
            {
                ["operation"] = "select_task_items",
                ["task_path"] = target.IndexPath,
                ["task_name"] = target.Task.DisplayName ?? string.Empty,
                ["selected_count"] = items.Count
            };
        }

        private static void TryRecalculateSummaryTask(DocumentTimeliner tl, string taskPath)
        {
            try
            {
                TaskEntry entry = ResolveTask(tl, taskPath, null, null);
                if (entry == null) return;
                TimelinerTask copy = entry.Task.CreateCopy();
                DocumentTimeliner.TaskSummaryHierarchyRecalculateDates(copy);
                DocumentTimeliner.TaskSummaryHierarchyRecalculateCosts(copy);
                tl.TaskReplaceWithCopy(entry.Parent, entry.IndexInParent, copy);
            }
            catch { }
        }

        private static JObject Recalculate(DocumentTimeliner tl, JObject args)
        {
            int recalculated = 0;
            if (tl.Tasks != null)
            {
                for (int i = 0; i < tl.Tasks.Count; i++)
                {
                    if (tl.Tasks[i] is TimelinerTask rootTask)
                    {
                        TimelinerTask copy = rootTask.CreateCopy();
                        DocumentTimeliner.TaskSummaryHierarchyRecalculateDates(copy);
                        DocumentTimeliner.TaskSummaryHierarchyRecalculateCosts(copy);
                        tl.TaskReplaceWithCopy(i, copy);
                        recalculated++;
                    }
                }
            }

            string sortBy = (args.Value<string>("sort_by") ?? string.Empty).Trim();
            bool sorted = false;
            if (!string.IsNullOrEmpty(sortBy) && Enum.TryParse(sortBy, true, out TaskField field))
            {
                bool asc = args.Value<bool?>("ascending") ?? true;
                tl.TasksSort(field, asc);
                sorted = true;
            }

            return new JObject
            {
                ["operation"] = "recalculate",
                ["root_hierarchies_recalculated"] = recalculated,
                ["sorted"] = sorted,
                ["sort_by"] = sorted ? sortBy : null
            };
        }

        private static JObject CreateTaskType(DocumentTimeliner tl, JObject args)
        {
            string name = (args.Value<string>("task_type") ?? args.Value<string>("display_name") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("task_type (or display_name) is required when operation='create_task_type'.");

            SimulationTaskType existing = tl.SimulationTaskTypeFindByDisplayName(name);
            if (existing != null)
            {
                return new JObject
                {
                    ["operation"] = "create_task_type",
                    ["created"] = false,
                    ["already_exists"] = true,
                    ["name"] = existing.DisplayName ?? name
                };
            }

            string startAppName = (args.Value<string>("start_appearance") ?? string.Empty).Trim();
            string endAppName = (args.Value<string>("end_appearance") ?? string.Empty).Trim();

            // Optionally create a custom SimulationAppearance if start_color_rgb is provided.
            if (args["start_color_rgb"] is JArray rgb && rgb.Count >= 3)
            {
                string customAppName = string.IsNullOrEmpty(startAppName) ? name + " (Active)" : startAppName;
                if (tl.SimulationAppearanceFindByDisplayName(customAppName) == null)
                {
                    double r = Clamp01(rgb[0].Value<double>());
                    double g = Clamp01(rgb[1].Value<double>());
                    double b = Clamp01(rgb[2].Value<double>());
                    double transp = Clamp01(args.Value<double?>("start_transparency") ?? 0.5);
                    var app = new SimulationAppearance(customAppName, new Color(r, g, b), transp);
                    tl.SimulationAppearanceAddCopy(app);
                }
                startAppName = customAppName;
            }

            var stt = new SimulationTaskType { DisplayName = name };
            if (!string.IsNullOrEmpty(startAppName))
            {
                stt.StartStatus.AppearanceMode = SimulationAppearanceMode.UserAppearance;
                stt.StartStatus.SimulationAppearanceName = startAppName;
            }
            if (!string.IsNullOrEmpty(endAppName))
            {
                if (string.Equals(endAppName, "hidden", StringComparison.OrdinalIgnoreCase))
                {
                    stt.EndStatus.AppearanceMode = SimulationAppearanceMode.Hidden;
                }
                else if (string.Equals(endAppName, "default", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(endAppName, "model", StringComparison.OrdinalIgnoreCase))
                {
                    stt.EndStatus.AppearanceMode = SimulationAppearanceMode.Default;
                }
                else
                {
                    stt.EndStatus.AppearanceMode = SimulationAppearanceMode.UserAppearance;
                    stt.EndStatus.SimulationAppearanceName = endAppName;
                }
            }

            tl.SimulationTaskTypeAddCopy(stt);
            return new JObject
            {
                ["operation"] = "create_task_type",
                ["created"] = true,
                ["name"] = name,
                ["start_appearance"] = FormatStatus(stt.StartStatus),
                ["end_appearance"] = FormatStatus(stt.EndStatus)
            };
        }

        // ------------------------------------------------------------------
        // 4D Simulation & Date-Driven Visualization Operations
        // ------------------------------------------------------------------

        private static JObject InspectDate(Document doc, DocumentTimeliner tl, JObject args)
        {
            DateTime simDate = ParseRequiredDate(args, "date");
            string dateMode = (args.Value<string>("date_mode") ?? "planned").Trim().ToLowerInvariant();
            int limit = Math.Max(1, Math.Min(2000, args.Value<int?>("limit") ?? 200));

            var flat = new List<TaskEntry>();
            CollectTasks(tl.TasksRoot, string.Empty, 0, flat);

            int notStarted = 0, inProgress = 0, completed = 0, undated = 0;
            double plannedCostToDate = 0, actualCostToDate = 0;
            var activeTasks = new JArray();
            var completedTasks = new JArray();
            var upcomingTasks = new JArray();

            foreach (TaskEntry e in flat)
            {
                TimelinerTask t = e.Task;
                if (!t.IsEnabled) continue;
                bool isLeaf = t.Children == null || t.Children.Count == 0;
                if (!isLeaf) continue;

                string state = EvaluateTaskStateAtDate(t, simDate, dateMode, out double fraction);
                double taskCost = t.TotalCost ?? ((t.MaterialCost ?? 0) + (t.LaborCost ?? 0) + (t.EquipmentCost ?? 0) + (t.SubcontractorCost ?? 0));

                if (dateMode == "actual")
                    actualCostToDate += taskCost * fraction;
                else
                    plannedCostToDate += taskCost * fraction;

                if (dateMode == "planned_vs_actual")
                {
                    EvaluateTaskStateAtDate(t, simDate, "actual", out double actFrac);
                    actualCostToDate += taskCost * actFrac;
                }

                JObject row = new JObject
                {
                    ["index_path"] = e.IndexPath,
                    ["display_name"] = t.DisplayName ?? string.Empty,
                    ["display_id"] = t.DisplayId ?? string.Empty,
                    ["task_type"] = t.SimulationTaskTypeName ?? string.Empty,
                    ["state"] = state,
                    ["fraction_complete_at_date"] = Math.Round(fraction * 100.0, 1),
                    ["planned_start"] = FormatDate(t.PlannedStartDate),
                    ["planned_end"] = FormatDate(t.PlannedEndDate),
                    ["actual_start"] = FormatDate(t.ActualStartDate),
                    ["actual_end"] = FormatDate(t.ActualEndDate),
                    ["has_selection"] = t.Selection != null && !t.Selection.IsClear
                };

                if (t.PlannedEndDate.HasValue && t.ActualEndDate.HasValue)
                    row["end_variance_days"] = Math.Round((t.ActualEndDate.Value - t.PlannedEndDate.Value).TotalDays, 2);

                switch (state)
                {
                    case "in_progress":
                        inProgress++;
                        if (activeTasks.Count < limit) activeTasks.Add(row);
                        break;
                    case "completed":
                        completed++;
                        if (completedTasks.Count < limit) completedTasks.Add(row);
                        break;
                    case "not_started":
                        notStarted++;
                        if (upcomingTasks.Count < limit) upcomingTasks.Add(row);
                        break;
                    default:
                        undated++;
                        break;
                }
            }

            return new JObject
            {
                ["operation"] = "inspect_date",
                ["date"] = simDate.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                ["date_mode"] = dateMode,
                ["counts"] = new JObject
                {
                    ["in_progress"] = inProgress,
                    ["completed"] = completed,
                    ["not_started"] = notStarted,
                    ["undated"] = undated
                },
                ["cumulative_cost_at_date"] = new JObject
                {
                    ["planned"] = Math.Round(plannedCostToDate, 2),
                    ["actual"] = Math.Round(actualCostToDate, 2)
                },
                ["active_tasks"] = activeTasks,
                ["completed_tasks"] = completedTasks,
                ["upcoming_tasks"] = upcomingTasks
            };
        }

        private static JObject ApplyDate(Document doc, DocumentTimeliner tl, JObject args)
        {
            DateTime simDate = ParseRequiredDate(args, "date");
            string dateMode = (args.Value<string>("date_mode") ?? "planned").Trim().ToLowerInvariant();
            bool resetFirst = args.Value<bool?>("reset_first") ?? true;

            if (resetFirst)
            {
                doc.Models.ResetAllHidden();
                doc.Models.ResetAllTemporaryMaterials();
            }

            var flat = new List<TaskEntry>();
            CollectTasks(tl.TasksRoot, string.Empty, 0, flat);

            var toHide = new ModelItemCollection();
            var toShowDefault = new ModelItemCollection();
            var activeGroups = new Dictionary<string, (Color Color, double Transparency, ModelItemCollection Items)>(StringComparer.OrdinalIgnoreCase);

            int tasksApplied = 0, activeTaskCount = 0, completedTaskCount = 0, notStartedTaskCount = 0;

            foreach (TaskEntry e in flat)
            {
                TimelinerTask t = e.Task;
                if (!t.IsEnabled) continue;
                if (t.Selection == null || t.Selection.IsClear) continue;

                string state = EvaluateTaskStateAtDate(t, simDate, dateMode, out _);
                if (state == "undated") continue;

                ModelItemCollection items = GetTaskItems(doc, t);
                if (items.Count == 0) continue;
                tasksApplied++;

                string taskTypeName = (t.SimulationTaskTypeName ?? "Construct").Trim();
                bool isDemolish = taskTypeName.IndexOf("demol", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isTemporary = taskTypeName.IndexOf("temp", StringComparison.OrdinalIgnoreCase) >= 0;

                if (state == "not_started")
                {
                    notStartedTaskCount++;
                    if (isDemolish)
                        toShowDefault.AddRange(items);
                    else
                        toHide.AddRange(items);
                }
                else if (state == "in_progress")
                {
                    activeTaskCount++;
                    ResolveActiveAppearance(tl, taskTypeName, isDemolish, isTemporary, out Color color, out double transp);
                    string key = taskTypeName + "|" + color.R.ToString("0.##", CultureInfo.InvariantCulture) + "|" + transp.ToString("0.##", CultureInfo.InvariantCulture);
                    if (!activeGroups.TryGetValue(key, out var grp))
                    {
                        grp = (color, transp, new ModelItemCollection());
                        activeGroups[key] = grp;
                    }
                    grp.Items.AddRange(items);
                }
                else if (state == "completed")
                {
                    completedTaskCount++;
                    if (isDemolish || isTemporary)
                        toHide.AddRange(items);
                    else
                        toShowDefault.AddRange(items);
                }
            }

            if (toHide.Count > 0)
                doc.Models.SetHidden(toHide, true);

            if (toShowDefault.Count > 0)
            {
                doc.Models.SetHidden(toShowDefault, false);
                doc.Models.ResetTemporaryMaterials(toShowDefault);
            }

            int highlightedItems = 0;
            foreach (var kv in activeGroups.Values)
            {
                if (kv.Items.Count == 0) continue;
                doc.Models.SetHidden(kv.Items, false);
                doc.Models.OverrideTemporaryColor(kv.Items, kv.Color);
                doc.Models.OverrideTemporaryTransparency(kv.Items, kv.Transparency);
                highlightedItems += kv.Items.Count;
            }

            return new JObject
            {
                ["operation"] = "apply_date",
                ["date"] = simDate.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                ["date_mode"] = dateMode,
                ["tasks_with_geometry_applied"] = tasksApplied,
                ["task_states"] = new JObject
                {
                    ["in_progress"] = activeTaskCount,
                    ["completed"] = completedTaskCount,
                    ["not_started"] = notStartedTaskCount
                },
                ["items_hidden"] = toHide.Count,
                ["items_highlighted_in_progress"] = highlightedItems,
                ["items_shown_completed"] = toShowDefault.Count
            };
        }

        private static JObject ResetView(Document doc)
        {
            doc.Models.ResetAllHidden();
            doc.Models.ResetAllTemporaryMaterials();
            return new JObject
            {
                ["operation"] = "reset_view",
                ["reset"] = true
            };
        }

        private static JObject SelectByDate(Document doc, DocumentTimeliner tl, JObject args)
        {
            DateTime simDate = ParseRequiredDate(args, "date");
            string dateMode = (args.Value<string>("date_mode") ?? "planned").Trim().ToLowerInvariant();
            string stateFilter = (args.Value<string>("state_filter") ?? "in_progress").Trim().ToLowerInvariant();

            var flat = new List<TaskEntry>();
            CollectTasks(tl.TasksRoot, string.Empty, 0, flat);

            var selected = new ModelItemCollection();
            int matchedTasks = 0;
            foreach (TaskEntry e in flat)
            {
                TimelinerTask t = e.Task;
                if (!t.IsEnabled || t.Selection == null || t.Selection.IsClear) continue;

                string state = EvaluateTaskStateAtDate(t, simDate, dateMode, out _);
                if (stateFilter != "all" && !string.Equals(state, stateFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                ModelItemCollection items = GetTaskItems(doc, t);
                if (items.Count > 0)
                {
                    selected.AddRange(items);
                    matchedTasks++;
                }
            }

            doc.CurrentSelection.CopyFrom(selected);
            return new JObject
            {
                ["operation"] = "select_by_date",
                ["date"] = simDate.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                ["date_mode"] = dateMode,
                ["state_filter"] = stateFilter,
                ["matched_tasks"] = matchedTasks,
                ["selected_count"] = selected.Count
            };
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private sealed class TaskEntry
        {
            public string IndexPath;
            public int Depth;
            public GroupItem Parent;
            public int IndexInParent;
            public TimelinerTask Task;
        }

        private static void CollectTasks(GroupItem group, string prefix, int depth, List<TaskEntry> acc)
        {
            if (group?.Children == null) return;
            for (int i = 0; i < group.Children.Count; i++)
            {
                if (group.Children[i] is TimelinerTask t)
                {
                    string path = string.IsNullOrEmpty(prefix)
                        ? i.ToString(CultureInfo.InvariantCulture)
                        : prefix + "." + i.ToString(CultureInfo.InvariantCulture);
                    acc.Add(new TaskEntry
                    {
                        IndexPath = path,
                        Depth = depth,
                        Parent = group,
                        IndexInParent = i,
                        Task = t
                    });
                    if (t.Children != null && t.Children.Count > 0)
                        CollectTasks(t, path, depth + 1, acc);
                }
            }
        }

        private static TaskEntry RequireTargetTask(DocumentTimeliner tl, JObject args)
        {
            string taskPath = (args.Value<string>("task_path") ?? string.Empty).Trim();
            string taskName = (args.Value<string>("task_name") ?? string.Empty).Trim();
            string syncId = (args.Value<string>("sync_id") ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(taskPath) && string.IsNullOrEmpty(taskName) && string.IsNullOrEmpty(syncId))
                throw new ArgumentException("One of task_path, task_name, or sync_id is required.");

            TaskEntry entry = ResolveTask(tl, taskPath, taskName, syncId);
            if (entry == null)
                throw new InvalidOperationException("TimeLiner task not found (" + (taskPath != "" ? taskPath : taskName != "" ? taskName : syncId) + ").");
            return entry;
        }

        private static TaskEntry ResolveTask(DocumentTimeliner tl, string indexPath, string taskName, string syncId)
        {
            var flat = new List<TaskEntry>();
            CollectTasks(tl.TasksRoot, string.Empty, 0, flat);

            if (!string.IsNullOrEmpty(indexPath))
            {
                var byPath = flat.FirstOrDefault(e => string.Equals(e.IndexPath, indexPath, StringComparison.OrdinalIgnoreCase));
                if (byPath != null) return byPath;
                // Fallback: allow passing a task DisplayName into parent_path/task_path for ergonomics.
                var byNameFallback = flat.FirstOrDefault(e => string.Equals(e.Task.DisplayName, indexPath, StringComparison.OrdinalIgnoreCase));
                if (byNameFallback != null) return byNameFallback;
            }
            if (!string.IsNullOrEmpty(syncId))
            {
                var bySync = flat.FirstOrDefault(e => string.Equals(e.Task.SynchronizationId, syncId, StringComparison.OrdinalIgnoreCase));
                if (bySync != null) return bySync;
            }
            if (!string.IsNullOrEmpty(taskName))
            {
                var exact = flat.FirstOrDefault(e => string.Equals(e.Task.DisplayName, taskName, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
                var partial = flat.FirstOrDefault(e => NavisCommands.Matches(e.Task.DisplayName, taskName));
                if (partial != null) return partial;
            }
            return null;
        }

        private static void ApplyTaskFields(TimelinerTask task, JObject args)
        {
            if (args["display_id"] != null) task.DisplayId = args.Value<string>("display_id") ?? string.Empty;
            if (args["sync_id"] != null) task.SynchronizationId = args.Value<string>("sync_id") ?? string.Empty;
            if (args["task_type"] != null) task.SimulationTaskTypeName = args.Value<string>("task_type") ?? string.Empty;

            if (TryParseOptionalDate(args, "planned_start", out DateTime? ps)) task.PlannedStartDate = ps;
            if (TryParseOptionalDate(args, "planned_end", out DateTime? pe)) task.PlannedEndDate = pe;
            if (TryParseOptionalDate(args, "actual_start", out DateTime? aStart)) task.ActualStartDate = aStart;
            if (TryParseOptionalDate(args, "actual_end", out DateTime? aEnd)) task.ActualEndDate = aEnd;

            if (args["progress_percent"] != null && args["progress_percent"].Type != JTokenType.Null)
                task.ProgressPercent = Math.Max(0.0, Math.Min(100.0, args.Value<double>("progress_percent")));

            if (args["material_cost"] != null && args["material_cost"].Type != JTokenType.Null)
                task.MaterialCost = args.Value<double>("material_cost");
            if (args["labor_cost"] != null && args["labor_cost"].Type != JTokenType.Null)
                task.LaborCost = args.Value<double>("labor_cost");
            if (args["equipment_cost"] != null && args["equipment_cost"].Type != JTokenType.Null)
                task.EquipmentCost = args.Value<double>("equipment_cost");
            if (args["subcontractor_cost"] != null && args["subcontractor_cost"].Type != JTokenType.Null)
                task.SubcontractorCost = args.Value<double>("subcontractor_cost");

            if (args["user_fields"] is JObject uf)
            {
                for (int i = 1; i <= 10; i++)
                {
                    string key = "user" + i.ToString(CultureInfo.InvariantCulture);
                    if (uf[key] != null)
                        task.SetUserFieldByIndex(i, uf.Value<string>(key) ?? string.Empty);
                }
            }
        }

        private static int AttachSelectionSetToTask(Document doc, TimelinerTask task, string setName)
        {
            var list = new List<(string Path, SelectionSet Set)>();
            NavisCommands.CollectSelectionSets(doc.SelectionSets?.RootItem, string.Empty, list);

            var match = list.FirstOrDefault(x =>
                string.Equals(x.Set.DisplayName, setName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.Path, setName, StringComparison.OrdinalIgnoreCase));
            if (match.Set == null)
                throw new InvalidOperationException("Selection/Search Set not found: " + setName);

            SelectionSource src = doc.SelectionSets.CreateSelectionSource(match.Set);
            var sources = new SelectionSourceCollection { src };
            task.Selection.CopyFrom(sources);

            try { return match.Set.GetSelectedItems()?.Count ?? 0; }
            catch { return 0; }
        }

        private static ModelItemCollection GetTaskItems(Document doc, TimelinerTask task)
        {
            if (task?.Selection == null || task.Selection.IsClear)
                return new ModelItemCollection();
            try
            {
                return task.Selection.GetSelectedItems(doc) ?? new ModelItemCollection();
            }
            catch
            {
                return new ModelItemCollection();
            }
        }

        private static string EvaluateTaskStateAtDate(TimelinerTask task, DateTime simDate, string dateMode, out double fraction)
        {
            DateTime? start;
            DateTime? end;

            if (dateMode == "actual")
            {
                start = task.ActualStartDate;
                end = task.ActualEndDate;
            }
            else
            {
                start = task.PlannedStartDate ?? task.ActualStartDate;
                end = task.PlannedEndDate ?? task.ActualEndDate;
            }

            if (!start.HasValue && !end.HasValue)
            {
                fraction = 0.0;
                return "undated";
            }

            DateTime s = start ?? end.Value;
            DateTime e = end ?? start.Value;
            if (e < s) e = s;

            if (simDate < s)
            {
                fraction = 0.0;
                return "not_started";
            }
            if (simDate >= e)
            {
                fraction = 1.0;
                return "completed";
            }

            double totalTicks = (e - s).TotalSeconds;
            fraction = totalTicks > 0 ? Math.Max(0.0, Math.Min(1.0, (simDate - s).TotalSeconds / totalTicks)) : 1.0;
            return "in_progress";
        }

        private static void ResolveActiveAppearance(
            DocumentTimeliner tl,
            string taskTypeName,
            bool isDemolish,
            bool isTemporary,
            out Color color,
            out double transparency)
        {
            try
            {
                SimulationTaskType stt = tl.SimulationTaskTypeFindByDisplayName(taskTypeName);
                if (stt?.StartStatus != null &&
                    stt.StartStatus.AppearanceMode == SimulationAppearanceMode.UserAppearance &&
                    !string.IsNullOrEmpty(stt.StartStatus.SimulationAppearanceName))
                {
                    SimulationAppearance app = tl.SimulationAppearanceFindByDisplayName(stt.StartStatus.SimulationAppearanceName);
                    if (app?.Color != null)
                    {
                        color = app.Color;
                        transparency = Clamp01(app.Transparency);
                        return;
                    }
                }
            }
            catch { }

            if (isDemolish)
            {
                color = new Color(0.9, 0.15, 0.15);
                transparency = 0.45;
            }
            else if (isTemporary)
            {
                color = new Color(0.95, 0.78, 0.1);
                transparency = 0.45;
            }
            else
            {
                color = new Color(0.15, 0.78, 0.35);
                transparency = 0.55;
            }
        }

        private static JObject SerializeTask(TaskEntry e)
        {
            TimelinerTask t = e.Task;
            bool hasSel = t.Selection != null && !t.Selection.IsClear;

            var userFields = new JObject();
            for (int i = 1; i <= 10; i++)
            {
                try
                {
                    string v = t.GetUserFieldByIndex(i);
                    if (!string.IsNullOrEmpty(v))
                        userFields["user" + i.ToString(CultureInfo.InvariantCulture)] = v;
                }
                catch { }
            }

            var obj = new JObject
            {
                ["index_path"] = e.IndexPath,
                ["depth"] = e.Depth,
                ["display_name"] = t.DisplayName ?? string.Empty,
                ["display_id"] = t.DisplayId ?? string.Empty,
                ["sync_id"] = t.SynchronizationId ?? string.Empty,
                ["task_type"] = t.SimulationTaskTypeName ?? string.Empty,
                ["is_enabled"] = t.IsEnabled,
                ["task_status"] = t.TaskStatus.ToString(),
                ["planned_start"] = FormatDate(t.PlannedStartDate),
                ["planned_end"] = FormatDate(t.PlannedEndDate),
                ["actual_start"] = FormatDate(t.ActualStartDate),
                ["actual_end"] = FormatDate(t.ActualEndDate),
                ["progress_percent"] = t.ProgressPercent.HasValue ? Math.Round(t.ProgressPercent.Value, 2) : (double?)null,
                ["has_selection"] = hasSel,
                ["selection_summary"] = hasSel ? (t.Selection.DisplayString ?? string.Empty) : string.Empty,
                ["children_count"] = t.Children?.Count ?? 0,
                ["costs"] = new JObject
                {
                    ["material"] = t.MaterialCost,
                    ["labor"] = t.LaborCost,
                    ["equipment"] = t.EquipmentCost,
                    ["subcontractor"] = t.SubcontractorCost,
                    ["total"] = t.TotalCost
                }
            };

            if (userFields.Count > 0)
                obj["user_fields"] = userFields;

            return obj;
        }

        private static DateTime ParseRequiredDate(JObject args, string key)
        {
            string raw = (args.Value<string>(key) ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(raw))
                throw new ArgumentException(key + " is required (ISO format YYYY-MM-DD or YYYY-MM-DDTHH:MM:SS).");
            if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime dt))
                throw new ArgumentException("Invalid date format for '" + key + "': " + raw);
            return dt;
        }

        private static bool TryParseOptionalDate(JObject args, string key, out DateTime? value)
        {
            value = null;
            JToken tok = args[key];
            if (tok == null) return false;
            if (tok.Type == JTokenType.Null) return true;
            string raw = (tok.Value<string>() ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(raw)) return true;
            if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime dt))
                throw new ArgumentException("Invalid date format for '" + key + "': " + raw);
            value = dt;
            return true;
        }

        private static string FormatDate(DateTime? dt)
            => dt.HasValue ? dt.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : null;

        private static string FormatCostCsv(double? cost)
            => cost.HasValue ? cost.Value.ToString("0.##", CultureInfo.InvariantCulture) : "";

        private static string FormatStatus(SimulationStatus st)
        {
            if (st == null) return "None";
            return st.AppearanceMode == SimulationAppearanceMode.UserAppearance
                ? (st.SimulationAppearanceName ?? "UserAppearance")
                : st.AppearanceMode.ToString();
        }

        private static double Clamp01(double v) => v < 0.0 ? 0.0 : (v > 1.0 ? 1.0 : v);
    }
}
