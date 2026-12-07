using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    /// <summary>
    /// Host-agnostic local tool (works with Civil 3D, AutoCAD, Revit, or standalone)
    /// for configurable N-field deliverable/container nomenclature:
    /// generate, validate (single/batch/folder), parse, list_schemas, get_schema, save_schema, delete_schema.
    /// </summary>
    internal static class NamingTool
    {
        public static JObject Handle(JObject args, CancellationToken ct)
        {
            string op = (args.Value<string>("operation") ?? "generate").Trim().ToLowerInvariant();
            string? storePath = args.Value<string>("schema_path");

            switch (op)
            {
                case "list_schemas":
                    return ListSchemas(storePath);
                case "get_schema":
                    return GetSchema(args, storePath);
                case "save_schema":
                    return SaveSchema(args, storePath);
                case "delete_schema":
                    return DeleteSchema(args, storePath);
                case "generate":
                    return Generate(args, storePath);
                case "parse":
                    return Parse(args, storePath);
                case "validate":
                    return Validate(args, storePath, ct);
                default:
                    throw new ToolRefusalException(
                        $"Unsupported naming operation '{op}'. Expected: generate, validate, parse, list_schemas, get_schema, save_schema, delete_schema.");
            }
        }

        private static JObject ListSchemas(string? storePath)
        {
            var all = NamingSchemaEngine.LoadAllSchemas(storePath);
            var arr = new JArray();
            foreach (var kv in all.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                arr.Add(new JObject
                {
                    ["id"] = kv.Value.Id,
                    ["description"] = kv.Value.Description,
                    ["field_count"] = kv.Value.Fields.Count,
                    ["separator"] = kv.Value.Separator,
                    ["built_in"] = kv.Value.BuiltIn,
                    ["field_names"] = new JArray(kv.Value.Fields.Select(f => f.Name))
                });
            }

            return new JObject
            {
                ["operation"] = "list_schemas",
                ["store_path"] = string.IsNullOrWhiteSpace(storePath) ? NamingSchemaEngine.DefaultStorePath() : storePath,
                ["count"] = arr.Count,
                ["schemas"] = arr
            };
        }

        private static JObject GetSchema(JObject args, string? storePath)
        {
            NamingSchema schema = NamingSchemaEngine.ResolveSchema(args, storePath);
            return new JObject
            {
                ["operation"] = "get_schema",
                ["schema"] = schema.ToJson()
            };
        }

        private static JObject SaveSchema(JObject args, string? storePath)
        {
            string id = (args.Value<string>("schema") ?? args.Value<string>("id") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(id))
                throw new ToolRefusalException("save_schema requires 'schema' (or 'id').");

            NamingSchema schema = NamingSchema.FromJson(id, args, builtIn: false);
            NamingSchema saved = NamingSchemaEngine.SaveSchema(schema, storePath);
            return new JObject
            {
                ["operation"] = "save_schema",
                ["store_path"] = string.IsNullOrWhiteSpace(storePath) ? NamingSchemaEngine.DefaultStorePath() : storePath,
                ["schema"] = saved.ToJson()
            };
        }

        private static JObject DeleteSchema(JObject args, string? storePath)
        {
            string id = (args.Value<string>("schema") ?? args.Value<string>("id") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(id))
                throw new ToolRefusalException("delete_schema requires 'schema' (or 'id').");

            bool deleted = NamingSchemaEngine.DeleteSchema(id, storePath);
            return new JObject
            {
                ["operation"] = "delete_schema",
                ["schema_id"] = id,
                ["deleted"] = deleted
            };
        }

        private static JObject Generate(JObject args, string? storePath)
        {
            NamingSchema schema = NamingSchemaEngine.ResolveSchema(args, storePath);
            var values = args["values"] as JObject;
            var ordered = args["ordered_values"] as JArray;
            string? ext = args.Value<string>("extension");

            // Also support flat top-level field arguments for convenience
            if (values == null && ordered == null)
            {
                var flat = new JObject();
                foreach (var f in schema.Fields)
                {
                    JToken? tok = args[f.Name];
                    if (tok != null && tok.Type != JTokenType.Null)
                        flat[f.Name] = tok;
                }
                if (flat.Count > 0) values = flat;
            }

            JObject res = NamingSchemaEngine.Generate(schema, values, ordered, ext);
            res["operation"] = "generate";
            return res;
        }

        private static JObject Parse(JObject args, string? storePath)
        {
            string name = (args.Value<string>("name") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name))
                throw new ToolRefusalException("parse requires 'name'.");

            NamingSchema schema = NamingSchemaEngine.ResolveSchema(args, storePath);
            JObject res = NamingSchemaEngine.ParseAndValidate(schema, name);
            res["operation"] = "parse";
            return res;
        }

        private static JObject Validate(JObject args, string? storePath, CancellationToken ct)
        {
            string? explicitPattern = args.Value<string>("pattern");
            NamingSchema? schema = string.IsNullOrWhiteSpace(explicitPattern)
                ? NamingSchemaEngine.ResolveSchema(args, storePath)
                : null;
            Regex? explicitRx = !string.IsNullOrWhiteSpace(explicitPattern)
                ? new Regex(explicitPattern!, RegexOptions.Compiled)
                : null;

            string? folderPath = args.Value<string>("folder_path");
            if (!string.IsNullOrWhiteSpace(folderPath))
            {
                if (!Directory.Exists(folderPath))
                    throw new ToolRefusalException($"Folder not found: '{folderPath}'.");

                bool recursive = args.Value<bool?>("recursive") ?? true;
                int limit = Math.Max(1, Math.Min(5000, args.Value<int?>("limit") ?? 500));
                HashSet<string>? extFilter = null;
                if (args["extensions"] is JArray extArr && extArr.Count > 0)
                {
                    extFilter = new HashSet<string>(
                        extArr.Select(e =>
                        {
                            string s = (e?.ToString() ?? string.Empty).Trim();
                            return s.StartsWith(".", StringComparison.Ordinal) ? s : "." + s;
                        }),
                        StringComparer.OrdinalIgnoreCase);
                }

                var files = Directory.EnumerateFiles(
                    folderPath!,
                    "*.*",
                    recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);

                var items = new JArray();
                int total = 0, compliant = 0, nonCompliant = 0;

                foreach (string file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (file.EndsWith(".seal.json", StringComparison.OrdinalIgnoreCase)) continue;
                    if (extFilter != null && !extFilter.Contains(Path.GetExtension(file))) continue;

                    total++;
                    string fileName = Path.GetFileName(file);
                    JObject check = ValidateSingle(schema, explicitRx, explicitPattern, fileName);
                    bool ok = check.Value<bool>("valid");
                    if (ok) compliant++; else nonCompliant++;

                    if (!ok || items.Count < limit)
                    {
                        if (items.Count < limit)
                        {
                            check["relative_path"] = file.Substring(folderPath!.Length).TrimStart('\\', '/');
                            items.Add(check);
                        }
                    }
                }

                return new JObject
                {
                    ["operation"] = "validate",
                    ["folder_path"] = folderPath,
                    ["schema_id"] = schema?.Id ?? "_pattern",
                    ["total_files"] = total,
                    ["compliant_count"] = compliant,
                    ["non_compliant_count"] = nonCompliant,
                    ["items"] = items
                };
            }

            if (args["names"] is JArray namesArr && namesArr.Count > 0)
            {
                var items = new JArray();
                int compliant = 0, nonCompliant = 0;
                foreach (JToken t in namesArr)
                {
                    ct.ThrowIfCancellationRequested();
                    JObject check = ValidateSingle(schema, explicitRx, explicitPattern, t?.ToString() ?? string.Empty);
                    if (check.Value<bool>("valid")) compliant++; else nonCompliant++;
                    items.Add(check);
                }

                return new JObject
                {
                    ["operation"] = "validate",
                    ["schema_id"] = schema?.Id ?? "_pattern",
                    ["total"] = items.Count,
                    ["compliant_count"] = compliant,
                    ["non_compliant_count"] = nonCompliant,
                    ["items"] = items
                };
            }

            string single = (args.Value<string>("name") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(single))
                throw new ToolRefusalException("validate requires 'name', 'names', or 'folder_path'.");

            JObject singleRes = ValidateSingle(schema, explicitRx, explicitPattern, single);
            singleRes["operation"] = "validate";
            return singleRes;
        }

        private static JObject ValidateSingle(NamingSchema? schema, Regex? explicitRx, string? explicitPattern, string name)
        {
            if (schema != null)
                return NamingSchemaEngine.ParseAndValidate(schema, name);

            string stem = Path.GetFileNameWithoutExtension(name);
            bool ok = explicitRx!.IsMatch(stem);
            return new JObject
            {
                ["input"] = name,
                ["stem"] = stem,
                ["valid"] = ok,
                ["pattern"] = explicitPattern
            };
        }
    }
}
