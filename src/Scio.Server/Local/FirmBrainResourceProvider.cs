using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    public sealed class StandardProfileInfo
    {
        public string Name { get; set; } = string.Empty;
        public string Uri { get; set; } = string.Empty;
        public string MimeType { get; set; } = "application/json";
        public string Scope { get; set; } = "global";
        public string FilePath { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
    }

    /// <summary>
    /// Neutral, local-first Firm Brain standards provider exposed both via MCP Resources
    /// (sutra://standards/index, sutra://standards/<name>) and scio_standards tool.
    /// Never hardcodes any organization's standards; reads user/project files on demand.
    /// </summary>
    public static class FirmBrainResourceProvider
    {
        public const string UriPrefix = "sutra://standards/";
        public const string IndexUri = "sutra://standards/index";
        private static readonly Regex SafeProfileNameRx = new Regex(@"^[A-Za-z0-9._-]{1,80}$", RegexOptions.Compiled);
        private const int MaxFileBytes = 512 * 1024; // 512 KB cap to protect context

        public static string DefaultGlobalStandardsDir() => Path.Combine(ScioRuntimePaths.DataRoot, "standards");

        public static IReadOnlyList<StandardProfileInfo> DiscoverProfiles(
            string? globalDirOverride = null,
            string? projectDirOverride = null)
        {
            var map = new Dictionary<string, StandardProfileInfo>(StringComparer.OrdinalIgnoreCase);

            string globalDir = string.IsNullOrWhiteSpace(globalDirOverride)
                ? DefaultGlobalStandardsDir()
                : globalDirOverride!;
            ScanDirectory(globalDir, "global", map);

            string? envDir = Environment.GetEnvironmentVariable("SCIO_STANDARDS_DIR");
            if (!string.IsNullOrWhiteSpace(envDir))
                ScanDirectory(envDir!, "env", map);

            string projectDir = !string.IsNullOrWhiteSpace(projectDirOverride)
                ? projectDirOverride!
                : Path.Combine(Directory.GetCurrentDirectory(), ".sutra", "standards");
            ScanDirectory(projectDir, "project", map);

            return map.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static void AppendResources(JArray resources, string? globalDirOverride = null, string? projectDirOverride = null)
        {
            var profiles = DiscoverProfiles(globalDirOverride, projectDirOverride);
            resources.Add(new JObject
            {
                ["uri"] = IndexUri,
                ["name"] = "standards-index",
                ["mimeType"] = "application/json",
                ["description"] = $"Index of local BIM standard / BEP profiles ({profiles.Count} discovered)."
            });

            foreach (var p in profiles)
            {
                resources.Add(new JObject
                {
                    ["uri"] = p.Uri,
                    ["name"] = p.Name,
                    ["mimeType"] = p.MimeType,
                    ["description"] = string.IsNullOrWhiteSpace(p.Description)
                        ? $"Local BIM standard profile '{p.Name}' ({p.Scope})."
                        : p.Description
                });
            }
        }

        public static bool TryReadResource(
            string uri,
            out JObject? contentItem,
            out string? errorMessage,
            string? globalDirOverride = null,
            string? projectDirOverride = null)
        {
            contentItem = null;
            errorMessage = null;

            if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith(UriPrefix, StringComparison.Ordinal))
                return false;

            var profiles = DiscoverProfiles(globalDirOverride, projectDirOverride);

            if (string.Equals(uri, IndexUri, StringComparison.Ordinal))
            {
                var indexDoc = new JObject
                {
                    ["global_dir"] = string.IsNullOrWhiteSpace(globalDirOverride) ? DefaultGlobalStandardsDir() : globalDirOverride,
                    ["count"] = profiles.Count,
                    ["profiles"] = new JArray(profiles.Select(p => new JObject
                    {
                        ["name"] = p.Name,
                        ["uri"] = p.Uri,
                        ["scope"] = p.Scope,
                        ["mime_type"] = p.MimeType,
                        ["size_bytes"] = p.SizeBytes,
                        ["description"] = p.Description
                    }))
                };
                contentItem = new JObject
                {
                    ["uri"] = IndexUri,
                    ["mimeType"] = "application/json",
                    ["text"] = indexDoc.ToString(Formatting.Indented)
                };
                return true;
            }

            string requestedName = uri.Substring(UriPrefix.Length);
            if (!SafeProfileNameRx.IsMatch(requestedName) || requestedName.Contains(".."))
            {
                errorMessage = $"Invalid standard profile name: '{requestedName}'.";
                return true;
            }

            var match = profiles.FirstOrDefault(p => string.Equals(p.Name, requestedName, StringComparison.OrdinalIgnoreCase));
            if (match == null || !File.Exists(match.FilePath))
            {
                errorMessage = $"Standard profile not found: '{requestedName}'.";
                return true;
            }

            string text = ReadBoundedText(match.FilePath);
            contentItem = new JObject
            {
                ["uri"] = match.Uri,
                ["mimeType"] = match.MimeType,
                ["text"] = text
            };
            return true;
        }

        public static JObject? TryLoadStandardJson(
            string? profileName,
            string? globalDirOverride = null,
            string? projectDirOverride = null)
        {
            if (string.IsNullOrWhiteSpace(profileName)) return null;
            string clean = profileName!.Trim();
            if (!SafeProfileNameRx.IsMatch(clean) || clean.Contains("..")) return null;

            var match = DiscoverProfiles(globalDirOverride, projectDirOverride)
                .FirstOrDefault(p => string.Equals(p.Name, clean, StringComparison.OrdinalIgnoreCase));
            if (match == null || !string.Equals(match.MimeType, "application/json", StringComparison.OrdinalIgnoreCase))
                return null;

            try
            {
                return JObject.Parse(ReadBoundedText(match.FilePath));
            }
            catch
            {
                return null;
            }
        }

        public static JObject HandleTool(
            JObject? args,
            string? globalDirOverride = null,
            string? projectDirOverride = null)
        {
            string op = (args?.Value<string>("operation") ?? "list").Trim().ToLowerInvariant();
            string? name = args?.Value<string>("profile") ?? args?.Value<string>("name");

            switch (op)
            {
                case "list":
                {
                    var profiles = DiscoverProfiles(globalDirOverride, projectDirOverride);
                    return new JObject
                    {
                        ["operation"] = "list",
                        ["global_dir"] = string.IsNullOrWhiteSpace(globalDirOverride) ? DefaultGlobalStandardsDir() : globalDirOverride,
                        ["count"] = profiles.Count,
                        ["profiles"] = new JArray(profiles.Select(p => new JObject
                        {
                            ["name"] = p.Name,
                            ["uri"] = p.Uri,
                            ["scope"] = p.Scope,
                            ["mime_type"] = p.MimeType,
                            ["size_bytes"] = p.SizeBytes,
                            ["description"] = p.Description
                        }))
                    };
                }

                case "read":
                {
                    if (string.IsNullOrWhiteSpace(name))
                        throw new ToolRefusalException("Parameter 'profile' is required for operation 'read'.");
                    string uri = name!.StartsWith(UriPrefix, StringComparison.Ordinal) ? name : (UriPrefix + name.Trim());
                    TryReadResource(uri, out var item, out var err, globalDirOverride, projectDirOverride);
                    if (err != null || item == null)
                        throw new ToolRefusalException(err ?? $"Standard profile '{name}' not found.");
                    return new JObject
                    {
                        ["operation"] = "read",
                        ["uri"] = item["uri"],
                        ["mime_type"] = item["mimeType"],
                        ["content"] = item["text"]
                    };
                }

                case "validate":
                {
                    if (string.IsNullOrWhiteSpace(name))
                        throw new ToolRefusalException("Parameter 'profile' is required for operation 'validate'.");
                    var json = TryLoadStandardJson(name, globalDirOverride, projectDirOverride);
                    if (json == null)
                        throw new ToolRefusalException($"Profile '{name}' not found or is not valid JSON.");

                    var warnings = new JArray();
                    if (string.IsNullOrWhiteSpace(json.Value<string>("schema_version")))
                        warnings.Add("Missing recommended field 'schema_version'.");
                    if (string.IsNullOrWhiteSpace(json.Value<string>("name")))
                        warnings.Add("Missing recommended field 'name'.");
                    if (json["required_parameters"] == null && json["naming_rules"] == null && json["qa_gates"] == null)
                        warnings.Add("Profile defines none of 'required_parameters', 'naming_rules', or 'qa_gates'.");

                    return new JObject
                    {
                        ["operation"] = "validate",
                        ["profile"] = name,
                        ["valid"] = true,
                        ["warnings"] = warnings
                    };
                }

                default:
                    throw new ToolRefusalException($"Unsupported operation '{op}'. Expected: list, read, validate.");
            }
        }

        private static void ScanDirectory(string dir, string scope, Dictionary<string, StandardProfileInfo> map)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

            string fullRoot;
            try { fullRoot = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar; }
            catch { return; }

            foreach (string pattern in new[] { "*.json", "*.md" })
            {
                string[] files;
                try { files = Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly); }
                catch { continue; }

                foreach (string file in files)
                {
                    try
                    {
                        string fullPath = Path.GetFullPath(file);
                        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) continue;

                        string baseName = Path.GetFileNameWithoutExtension(file);
                        if (!SafeProfileNameRx.IsMatch(baseName) || string.Equals(baseName, "index", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var fi = new FileInfo(fullPath);
                        if (fi.Length > MaxFileBytes) continue;

                        bool isJson = string.Equals(fi.Extension, ".json", StringComparison.OrdinalIgnoreCase);
                        string desc = string.Empty;
                        if (isJson)
                        {
                            try
                            {
                                var parsed = JObject.Parse(File.ReadAllText(fullPath, Encoding.UTF8));
                                desc = parsed.Value<string>("description") ?? string.Empty;
                            }
                            catch { }
                        }

                        map[baseName] = new StandardProfileInfo
                        {
                            Name = baseName,
                            Uri = UriPrefix + baseName,
                            MimeType = isJson ? "application/json" : "text/markdown",
                            Scope = scope,
                            FilePath = fullPath,
                            Description = desc,
                            SizeBytes = fi.Length
                        };
                    }
                    catch { }
                }
            }
        }

        private static string ReadBoundedText(string path)
        {
            var fi = new FileInfo(path);
            if (fi.Length > MaxFileBytes)
                throw new ToolRefusalException($"Standard file exceeds {MaxFileBytes / 1024} KB limit.");
            return File.ReadAllText(path, Encoding.UTF8);
        }
    }
}
