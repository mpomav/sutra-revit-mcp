using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Scio.Abstractions
{
    public sealed class NamingFieldSpec
    {
        public string Name { get; set; } = string.Empty;
        public string Pattern { get; set; } = @"^[A-Z0-9]{1,16}$";
        public string? DefaultValue { get; set; }
        public bool Required { get; set; } = true;
        public List<string>? AllowedValues { get; set; }
        public int? MinLength { get; set; }
        public int? MaxLength { get; set; }
        public string? Description { get; set; }

        public JObject ToJson()
        {
            var o = new JObject
            {
                ["name"] = Name,
                ["pattern"] = Pattern,
                ["required"] = Required
            };
            if (!string.IsNullOrEmpty(DefaultValue)) o["default_value"] = DefaultValue;
            if (AllowedValues != null && AllowedValues.Count > 0) o["allowed_values"] = new JArray(AllowedValues);
            if (MinLength.HasValue) o["min_length"] = MinLength.Value;
            if (MaxLength.HasValue) o["max_length"] = MaxLength.Value;
            if (!string.IsNullOrEmpty(Description)) o["description"] = Description;
            return o;
        }

        public static NamingFieldSpec FromJson(JToken token)
        {
            if (token is JValue val)
            {
                return new NamingFieldSpec { Name = (val.ToString() ?? string.Empty).Trim() };
            }
            if (!(token is JObject o))
                throw new ArgumentException("Each field specification must be a string or an object.");

            string name = (o.Value<string>("name") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name))
                throw new ArgumentException("Each field specification requires a non-empty 'name'.");

            var spec = new NamingFieldSpec
            {
                Name = name,
                Pattern = string.IsNullOrWhiteSpace(o.Value<string>("pattern")) ? @"^[A-Z0-9]{1,16}$" : o.Value<string>("pattern")!.Trim(),
                DefaultValue = o.Value<string>("default_value"),
                Required = o.Value<bool?>("required") ?? true,
                MinLength = o.Value<int?>("min_length"),
                MaxLength = o.Value<int?>("max_length"),
                Description = o.Value<string>("description")
            };

            if (o["allowed_values"] is JArray arr && arr.Count > 0)
            {
                spec.AllowedValues = arr
                    .Select(t => (t?.ToString() ?? string.Empty).Trim())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();
            }

            return spec;
        }
    }

    public sealed class NamingSchema
    {
        public string Id { get; set; } = "custom";
        public string Description { get; set; } = string.Empty;
        public string Separator { get; set; } = "-";
        public bool Uppercase { get; set; } = true;
        public bool BuiltIn { get; set; }
        public List<NamingFieldSpec> Fields { get; set; } = new List<NamingFieldSpec>();

        public JObject ToJson()
        {
            return new JObject
            {
                ["id"] = Id,
                ["description"] = Description,
                ["separator"] = Separator,
                ["uppercase"] = Uppercase,
                ["built_in"] = BuiltIn,
                ["field_count"] = Fields.Count,
                ["regex"] = NamingSchemaEngine.BuildRegex(this),
                ["fields"] = new JArray(Fields.Select(f => f.ToJson()))
            };
        }

        public static NamingSchema FromJson(string id, JObject o, bool builtIn = false)
        {
            var fieldsArr = o["fields"] as JArray;
            if (fieldsArr == null || fieldsArr.Count == 0)
                throw new ArgumentException("Naming schema requires a non-empty 'fields' array.");

            string? sep = o.Value<string>("separator");
            if (string.IsNullOrEmpty(sep)) sep = "-";

            return new NamingSchema
            {
                Id = string.IsNullOrWhiteSpace(id) ? (o.Value<string>("id") ?? "custom").Trim() : id.Trim(),
                Description = (o.Value<string>("description") ?? string.Empty).Trim(),
                Separator = sep!,
                Uppercase = o.Value<bool?>("uppercase") ?? true,
                BuiltIn = builtIn,
                Fields = fieldsArr.Select(NamingFieldSpec.FromJson).ToList()
            };
        }
    }

    /// <summary>
    /// Organisation-neutral, configurable N-field naming schema engine.
    /// Ships with standard generic presets (7-field ISO 19650, 9-field ISO 19650 extended,
    /// 10-field linear infrastructure) and supports arbitrary user-defined N-field schemas
    /// passed inline or persisted locally in %USERPROFILE%\.scio\naming-schemas.json.
    /// </summary>
    public static class NamingSchemaEngine
    {
        /// <summary>Test hook to isolate schema persistence from the user's profile.</summary>
        public static string? StorePathOverride { get; set; }

        public static string DefaultStorePath()
        {
            if (!string.IsNullOrWhiteSpace(StorePathOverride))
                return StorePathOverride!;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".scio", "naming-schemas.json");
        }

        public static IReadOnlyDictionary<string, NamingSchema> BuiltInPresets()
        {
            var map = new Dictionary<string, NamingSchema>(StringComparer.OrdinalIgnoreCase);

            map["iso19650"] = new NamingSchema
            {
                Id = "iso19650",
                Description = "Standard ISO 19650 7-field information container code (Project-Originator-Volume-Level-Type-Role-Number).",
                Separator = "-",
                Uppercase = true,
                BuiltIn = true,
                Fields = new List<NamingFieldSpec>
                {
                    new NamingFieldSpec { Name = "project", Pattern = @"^[A-Z0-9]{2,12}$", DefaultValue = "PRJ", Description = "Project code" },
                    new NamingFieldSpec { Name = "originator", Pattern = @"^[A-Z0-9]{2,8}$", DefaultValue = "ORG", Description = "Originator code" },
                    new NamingFieldSpec { Name = "volume", Pattern = @"^[A-Z0-9]{2,4}$", DefaultValue = "ZZ", Description = "Functional breakdown / volume" },
                    new NamingFieldSpec { Name = "level", Pattern = @"^[A-Z0-9]{2,4}$", DefaultValue = "ZZ", Description = "Spatial location / level" },
                    new NamingFieldSpec { Name = "type", Pattern = @"^[A-Z0-9]{2,4}$", DefaultValue = "M3", Description = "Information container type (M3, DR, SH, SP, etc.)" },
                    new NamingFieldSpec { Name = "role", Pattern = @"^[A-Z0-9]{1,4}$", DefaultValue = "A", Description = "Discipline / role code" },
                    new NamingFieldSpec { Name = "number", Pattern = @"^\d{4,6}$", DefaultValue = "0001", Description = "Sequential number" }
                }
            };

            map["iso19650_ext"] = new NamingSchema
            {
                Id = "iso19650_ext",
                Description = "Extended ISO 19650 9-field code adding suitability status and revision.",
                Separator = "-",
                Uppercase = true,
                BuiltIn = true,
                Fields = new List<NamingFieldSpec>
                {
                    new NamingFieldSpec { Name = "project", Pattern = @"^[A-Z0-9]{2,12}$", DefaultValue = "PRJ" },
                    new NamingFieldSpec { Name = "originator", Pattern = @"^[A-Z0-9]{2,8}$", DefaultValue = "ORG" },
                    new NamingFieldSpec { Name = "volume", Pattern = @"^[A-Z0-9]{2,4}$", DefaultValue = "ZZ" },
                    new NamingFieldSpec { Name = "level", Pattern = @"^[A-Z0-9]{2,4}$", DefaultValue = "ZZ" },
                    new NamingFieldSpec { Name = "type", Pattern = @"^[A-Z0-9]{2,4}$", DefaultValue = "M3" },
                    new NamingFieldSpec { Name = "role", Pattern = @"^[A-Z0-9]{1,4}$", DefaultValue = "A" },
                    new NamingFieldSpec { Name = "number", Pattern = @"^\d{4,6}$", DefaultValue = "0001" },
                    new NamingFieldSpec { Name = "status", Pattern = @"^[A-Z0-9]{2,4}$", DefaultValue = "S0", Description = "Suitability status (S0, S1, S2, S3, A1, etc.)" },
                    new NamingFieldSpec { Name = "revision", Pattern = @"^[PC]\d{2}$", DefaultValue = "P01", Description = "Revision code (P01, C01, etc.)" }
                }
            };

            map["infra_10"] = new NamingSchema
            {
                Id = "infra_10",
                Description = "Configurable 10-field linear infrastructure deliverable code (Project-Originator-FunctionalUnit-Location-Discipline-Subdiscipline-Type-Stage-Number-Revision).",
                Separator = "-",
                Uppercase = true,
                BuiltIn = true,
                Fields = new List<NamingFieldSpec>
                {
                    new NamingFieldSpec { Name = "project", Pattern = @"^[A-Z0-9]{2,12}$", DefaultValue = "PRJ", Description = "Project / corridor identifier" },
                    new NamingFieldSpec { Name = "originator", Pattern = @"^[A-Z0-9]{2,8}$", DefaultValue = "ORG", Description = "Originator / consultant code" },
                    new NamingFieldSpec { Name = "functional_unit", Pattern = @"^[A-Z0-9]{2,6}$", DefaultValue = "TR01", Description = "Functional unit / stretch / lot" },
                    new NamingFieldSpec { Name = "location", Pattern = @"^[A-Z0-9]{2,8}$", DefaultValue = "ZZ", Description = "Spatial sector / zone / station range" },
                    new NamingFieldSpec { Name = "discipline", Pattern = @"^[A-Z0-9]{2,4}$", DefaultValue = "CIV", Description = "Primary discipline" },
                    new NamingFieldSpec { Name = "subdiscipline", Pattern = @"^[A-Z0-9]{2,6}$", DefaultValue = "GEN", Description = "Sub-discipline / specialty" },
                    new NamingFieldSpec { Name = "type", Pattern = @"^[A-Z0-9]{2,4}$", DefaultValue = "M3", Description = "Deliverable / container type" },
                    new NamingFieldSpec { Name = "stage", Pattern = @"^[A-Z0-9]{2,6}$", DefaultValue = "ED", Description = "Project stage / phase" },
                    new NamingFieldSpec { Name = "number", Pattern = @"^\d{3,6}$", DefaultValue = "0001", Description = "Sequential deliverable number" },
                    new NamingFieldSpec { Name = "revision", Pattern = @"^[A-Z0-9]{2,4}$", DefaultValue = "R00", Description = "Revision / version tag" }
                }
            };

            return map;
        }

        public static Dictionary<string, NamingSchema> LoadAllSchemas(string? storePath = null)
        {
            var all = new Dictionary<string, NamingSchema>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in BuiltInPresets())
                all[kv.Key] = kv.Value;

            string path = string.IsNullOrWhiteSpace(storePath) ? DefaultStorePath() : storePath!;
            if (File.Exists(path))
            {
                try
                {
                    var root = JObject.Parse(File.ReadAllText(path));
                    var schemasObj = root["schemas"] as JObject ?? root;
                    foreach (var prop in schemasObj.Properties())
                    {
                        if (prop.Value is JObject so && so["fields"] is JArray)
                        {
                            all[prop.Name] = NamingSchema.FromJson(prop.Name, so, builtIn: false);
                        }
                    }
                }
                catch { }
            }

            return all;
        }

        public static NamingSchema ResolveSchema(JObject args, string? storePath = null)
        {
            // 1. Inline fields override
            if (args["fields"] is JArray inlineFields && inlineFields.Count > 0)
            {
                string? sep = args.Value<string>("separator");
                if (string.IsNullOrEmpty(sep)) sep = "-";
                return new NamingSchema
                {
                    Id = (args.Value<string>("schema") ?? "inline").Trim(),
                    Description = (args.Value<string>("description") ?? "Inline naming schema").Trim(),
                    Separator = sep!,
                    Uppercase = args.Value<bool?>("uppercase") ?? true,
                    BuiltIn = false,
                    Fields = inlineFields.Select(NamingFieldSpec.FromJson).ToList()
                };
            }

            // 2. Named schema (user-saved or built-in preset)
            string schemaId = (args.Value<string>("schema") ?? args.Value<string>("preset") ?? "iso19650").Trim();
            var all = LoadAllSchemas(storePath);
            if (!all.TryGetValue(schemaId, out NamingSchema? schema))
                throw new ArgumentException($"Unknown naming schema '{schemaId}'. Available schemas: {string.Join(", ", all.Keys.OrderBy(k => k))}");

            // Optional separator/uppercase overrides on top of resolved schema
            string? sepOverride = args.Value<string>("separator");
            bool? upperOverride = args.Value<bool?>("uppercase");
            if (!string.IsNullOrEmpty(sepOverride) || upperOverride.HasValue)
            {
                return new NamingSchema
                {
                    Id = schema.Id,
                    Description = schema.Description,
                    Separator = !string.IsNullOrEmpty(sepOverride) ? sepOverride! : schema.Separator,
                    Uppercase = upperOverride ?? schema.Uppercase,
                    BuiltIn = schema.BuiltIn,
                    Fields = schema.Fields
                };
            }

            return schema;
        }

        public static NamingSchema SaveSchema(NamingSchema schema, string? storePath = null)
        {
            if (string.IsNullOrWhiteSpace(schema.Id))
                throw new ArgumentException("Schema 'id' is required.");
            if (schema.Fields == null || schema.Fields.Count == 0)
                throw new ArgumentException("Schema requires at least one field.");

            string path = string.IsNullOrWhiteSpace(storePath) ? DefaultStorePath() : storePath!;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            JObject root = File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : new JObject();
            var schemasObj = root["schemas"] as JObject;
            if (schemasObj == null)
            {
                schemasObj = new JObject();
                root["schemas"] = schemasObj;
            }

            schema.BuiltIn = false;
            schemasObj[schema.Id] = schema.ToJson();
            root["updated_utc"] = DateTime.UtcNow.ToString("o");
            File.WriteAllText(path, root.ToString(Formatting.Indented));
            return schema;
        }

        public static bool DeleteSchema(string schemaId, string? storePath = null)
        {
            string path = string.IsNullOrWhiteSpace(storePath) ? DefaultStorePath() : storePath!;
            if (!File.Exists(path)) return false;

            var root = JObject.Parse(File.ReadAllText(path));
            var schemasObj = root["schemas"] as JObject;
            if (schemasObj == null || schemasObj[schemaId] == null) return false;

            schemasObj.Remove(schemaId);
            root["updated_utc"] = DateTime.UtcNow.ToString("o");
            File.WriteAllText(path, root.ToString(Formatting.Indented));
            return true;
        }

        public static string BuildRegex(NamingSchema schema)
        {
            string escapedSep = Regex.Escape(schema.Separator);
            var parts = new List<string>(schema.Fields.Count);
            foreach (var f in schema.Fields)
            {
                string p = (f.Pattern ?? @"^[A-Z0-9]{1,16}$").Trim();
                if (p.StartsWith("^", StringComparison.Ordinal)) p = p.Substring(1);
                if (p.EndsWith("$", StringComparison.Ordinal)) p = p.Substring(0, p.Length - 1);
                parts.Add("(" + p + ")");
            }
            return "^" + string.Join(escapedSep, parts) + "$";
        }

        public static JObject Generate(NamingSchema schema, JObject? values, JArray? orderedValues = null, string? extension = null)
        {
            var resolvedMap = new JObject();
            var parts = new List<string>(schema.Fields.Count);
            var violations = new JArray();

            for (int i = 0; i < schema.Fields.Count; i++)
            {
                NamingFieldSpec field = schema.Fields[i];
                string? raw = null;

                if (orderedValues != null && i < orderedValues.Count && orderedValues[i] != null && orderedValues[i].Type != JTokenType.Null)
                {
                    raw = orderedValues[i].ToString();
                }
                else if (values != null)
                {
                    JProperty? prop = values.Properties()
                        .FirstOrDefault(p => string.Equals(p.Name, field.Name, StringComparison.OrdinalIgnoreCase));
                    if (prop != null && prop.Value != null && prop.Value.Type != JTokenType.Null)
                        raw = prop.Value.ToString();
                }

                if (string.IsNullOrWhiteSpace(raw))
                    raw = field.DefaultValue ?? string.Empty;

                raw = (raw ?? string.Empty).Trim();
                if (schema.Uppercase) raw = raw.ToUpperInvariant();

                ValidateFieldValue(field, raw, schema.Uppercase, violations);
                resolvedMap[field.Name] = raw;
                parts.Add(raw);
            }

            string code = string.Join(schema.Separator, parts);
            if (!string.IsNullOrWhiteSpace(extension))
            {
                string ext = extension!.Trim();
                if (!ext.StartsWith(".", StringComparison.Ordinal)) ext = "." + ext;
                code += ext;
            }

            return new JObject
            {
                ["code"] = code,
                ["valid"] = violations.Count == 0,
                ["schema_id"] = schema.Id,
                ["field_count"] = schema.Fields.Count,
                ["separator"] = schema.Separator,
                ["fields"] = resolvedMap,
                ["violations"] = violations
            };
        }

        public static JObject ParseAndValidate(NamingSchema schema, string inputName)
        {
            string trimmed = (inputName ?? string.Empty).Trim();
            string stem = Path.GetFileName(trimmed);
            if (stem.Contains("."))
            {
                // Strip only known-style file extension (e.g. .dwg, .rvt, .ifc, .pdf, .xlsx, .csv)
                string ext = Path.GetExtension(stem);
                if (!string.IsNullOrEmpty(ext) && ext.Length <= 6 && Regex.IsMatch(ext, @"^\.[A-Za-z0-9]{1,5}$"))
                    stem = stem.Substring(0, stem.Length - ext.Length);
            }

            string[] tokens = string.IsNullOrEmpty(stem)
                ? Array.Empty<string>()
                : stem.Split(new[] { schema.Separator }, StringSplitOptions.None);

            var parsed = new JObject();
            var violations = new JArray();

            if (tokens.Length != schema.Fields.Count)
            {
                violations.Add(new JObject
                {
                    ["field"] = "_structure",
                    ["message"] = $"Expected {schema.Fields.Count} field(s) separated by '{schema.Separator}', found {tokens.Length}."
                });
            }

            int count = Math.Min(tokens.Length, schema.Fields.Count);
            for (int i = 0; i < count; i++)
            {
                NamingFieldSpec field = schema.Fields[i];
                string val = tokens[i];
                parsed[field.Name] = val;
                ValidateFieldValue(field, val, schema.Uppercase, violations);
            }

            for (int i = count; i < schema.Fields.Count; i++)
            {
                NamingFieldSpec field = schema.Fields[i];
                parsed[field.Name] = JValue.CreateNull();
                if (field.Required)
                {
                    violations.Add(new JObject
                    {
                        ["field"] = field.Name,
                        ["message"] = $"Missing required field '{field.Name}' (position {i + 1})."
                    });
                }
            }

            return new JObject
            {
                ["input"] = inputName,
                ["stem"] = stem,
                ["valid"] = violations.Count == 0,
                ["schema_id"] = schema.Id,
                ["expected_fields"] = schema.Fields.Count,
                ["actual_fields"] = tokens.Length,
                ["fields"] = parsed,
                ["violations"] = violations
            };
        }

        private static void ValidateFieldValue(NamingFieldSpec field, string value, bool requireUppercase, JArray violations)
        {
            if (string.IsNullOrEmpty(value))
            {
                if (field.Required)
                {
                    violations.Add(new JObject
                    {
                        ["field"] = field.Name,
                        ["message"] = $"Required field '{field.Name}' is empty."
                    });
                }
                return;
            }

            if (requireUppercase && value != value.ToUpperInvariant())
            {
                violations.Add(new JObject
                {
                    ["field"] = field.Name,
                    ["value"] = value,
                    ["message"] = $"Field '{field.Name}' must be uppercase."
                });
            }

            if (field.MinLength.HasValue && value.Length < field.MinLength.Value)
            {
                violations.Add(new JObject
                {
                    ["field"] = field.Name,
                    ["value"] = value,
                    ["message"] = $"Field '{field.Name}' length {value.Length} is shorter than minimum {field.MinLength.Value}."
                });
            }

            if (field.MaxLength.HasValue && value.Length > field.MaxLength.Value)
            {
                violations.Add(new JObject
                {
                    ["field"] = field.Name,
                    ["value"] = value,
                    ["message"] = $"Field '{field.Name}' length {value.Length} exceeds maximum {field.MaxLength.Value}."
                });
            }

            if (field.AllowedValues != null && field.AllowedValues.Count > 0)
            {
                StringComparison cmp = requireUppercase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                if (!field.AllowedValues.Any(v => string.Equals(v, value, cmp)))
                {
                    violations.Add(new JObject
                    {
                        ["field"] = field.Name,
                        ["value"] = value,
                        ["message"] = $"Field '{field.Name}' value '{value}' is not in allowed_values [{string.Join(", ", field.AllowedValues)}]."
                    });
                }
            }

            if (!string.IsNullOrWhiteSpace(field.Pattern))
            {
                RegexOptions opts = requireUppercase ? RegexOptions.None : RegexOptions.IgnoreCase;
                if (!Regex.IsMatch(value, field.Pattern, opts))
                {
                    violations.Add(new JObject
                    {
                        ["field"] = field.Name,
                        ["value"] = value,
                        ["message"] = $"Field '{field.Name}' value '{value}' does not match pattern '{field.Pattern}'."
                    });
                }
            }
        }
    }
}
