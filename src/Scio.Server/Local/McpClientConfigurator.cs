using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Scio.Server
{
    public sealed class McpConfigureResult
    {
        public List<string> Configured { get; } = new List<string>();
        public List<string> Failed { get; } = new List<string>();
        public string Summary => string.Join(", ", Configured);
    }

    /// <summary>
    /// Native, GPO-proof MCP client configurator invoked via:
    ///   scio-revit-mcp.exe --configure-clients [--server-exe <path>] [--clients <csv>] [--auto-detect] [--schema-mode <mode>] [--summary-file <path>]
    /// Preserves all unrelated MCP servers, handles JSONC comments (VS Code/Cursor), creates .bak backups,
    /// and writes atomically with retries for OneDrive/AV resilience.
    /// </summary>
    public static class McpClientConfigurator
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonLoadSettings JsoncSettings = new JsonLoadSettings
        {
            CommentHandling = CommentHandling.Ignore,
            LineInfoHandling = LineInfoHandling.Ignore
        };
        public const string ServerKey = "sutra";
        public const string LegacyServerKey = "scio-revit";

        private static readonly Regex CodexSectionHeaderRx =
            new Regex(@"^\s*\[mcp_servers\.(?:""(?:sutra|scio-revit)""|sutra|scio-revit)(?:\.env)?\]\s*$", RegexOptions.Compiled);

        public static bool TryRunFromCliArgs(string[]? args, out int exitCode)
        {
            exitCode = 0;
            if (args == null || args.Length == 0 ||
                !string.Equals(args[0], "--configure-clients", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string serverExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "Scio", "MCP", "server", "scio-revit-mcp.exe");
            string clientsCsv = string.Empty;
            bool autoDetect = false;
            string schemaMode = "codemode";
            bool forceSchemaMode = false;
            string summaryFile = string.Empty;
            var customConfigs = new List<string>();

            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--auto-detect", StringComparison.OrdinalIgnoreCase))
                {
                    autoDetect = true;
                }
                else if (string.Equals(a, "--force-schema-mode", StringComparison.OrdinalIgnoreCase))
                {
                    forceSchemaMode = true;
                }
                else if (i + 1 < args.Length)
                {
                    if (string.Equals(a, "--server-exe", StringComparison.OrdinalIgnoreCase)) serverExe = args[++i];
                    else if (string.Equals(a, "--clients", StringComparison.OrdinalIgnoreCase)) clientsCsv = args[++i];
                    else if (string.Equals(a, "--custom-config", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (string part in args[++i].Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string trimmed = part.Trim();
                            if (!string.IsNullOrEmpty(trimmed)) customConfigs.Add(trimmed);
                        }
                    }
                    else if (string.Equals(a, "--schema-mode", StringComparison.OrdinalIgnoreCase))
                    {
                        schemaMode = NormalizeSchemaMode(args[++i]);
                        forceSchemaMode = true;
                    }
                    else if (string.Equals(a, "--summary-file", StringComparison.OrdinalIgnoreCase)) summaryFile = args[++i];
                }
            }

            try
            {
                var res = Configure(serverExe, clientsCsv, autoDetect, schemaMode, forceSchemaMode, customConfigs: customConfigs);
                if (!string.IsNullOrWhiteSpace(summaryFile))
                {
                    WriteAtomicUtf8(summaryFile, res.Summary);
                }
                exitCode = (res.Configured.Count == 0 && res.Failed.Count > 0) ? 1 : 0;
            }
            catch (Exception ex)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(summaryFile))
                        WriteAtomicUtf8(summaryFile, $"error: {ex.Message}");
                }
                catch { }
                exitCode = 1;
            }
            return true;
        }

        public static string NormalizeSchemaMode(string? raw)
        {
            string norm = (raw ?? "codemode").Trim().ToLowerInvariant();
            if (norm == "code_mode" || norm == "code-mode") norm = "codemode";
            return (norm == "full" || norm == "facade" || norm == "codemode") ? norm : "codemode";
        }

        public static McpConfigureResult Configure(
            string serverExe,
            string? clientsCsv,
            bool autoDetect,
            string schemaMode = "codemode",
            bool forceSchemaMode = false,
            string? userProfileOverride = null,
            string? appDataOverride = null,
            string? localAppDataOverride = null,
            IEnumerable<string>? customConfigs = null)
        {
            var result = new McpConfigureResult();
            string mode = NormalizeSchemaMode(schemaMode);
            string userProfile = string.IsNullOrWhiteSpace(userProfileOverride)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : userProfileOverride!;
            string appData = string.IsNullOrWhiteSpace(appDataOverride)
                ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
                : appDataOverride!;
            string localAppData = string.IsNullOrWhiteSpace(localAppDataOverride)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : localAppDataOverride!;

            var requested = new List<string>();
            if (!string.IsNullOrWhiteSpace(clientsCsv))
            {
                requested.AddRange(clientsCsv!.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(c => c.Trim().ToLowerInvariant())
                    .Where(c => !string.IsNullOrEmpty(c)));
            }
            else if (autoDetect)
            {
                if (Directory.Exists(Path.Combine(appData, "Claude")) || GetClaudeMsixDirs(localAppData).Count > 0)
                    requested.Add("claude-desktop");
                if (File.Exists(Path.Combine(userProfile, ".claude.json")) || Directory.Exists(Path.Combine(userProfile, ".claude")))
                    requested.Add("claude-code");
                if (Directory.Exists(Path.Combine(userProfile, ".gemini", "config")) ||
                    Directory.Exists(Path.Combine(userProfile, ".gemini", "antigravity")) ||
                    Directory.Exists(Path.Combine(localAppData, "Programs", "Antigravity")))
                    requested.Add("antigravity");
                if (Directory.Exists(Path.Combine(userProfile, ".gemini")))
                    requested.Add("gemini-cli");
                if (Directory.Exists(Path.Combine(userProfile, ".cursor")))
                    requested.Add("cursor");
                if (Directory.Exists(Path.Combine(userProfile, ".codeium", "windsurf")))
                    requested.Add("windsurf");
                if (Directory.Exists(Path.Combine(appData, "Code", "User")))
                    requested.Add("vscode");
                if (Directory.Exists(Path.Combine(userProfile, ".codex")))
                    requested.Add("codex");
            }

            foreach (string client in requested.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    switch (client)
                    {
                        case "claude-desktop":
                        {
                            var paths = new List<string>();
                            foreach (string pkg in GetClaudeMsixDirs(localAppData))
                                paths.Add(Path.Combine(pkg, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json"));
                            paths.Add(Path.Combine(appData, "Claude", "claude_desktop_config.json"));
                            foreach (string p in paths.Distinct(StringComparer.OrdinalIgnoreCase))
                                UpdateJsonMcpConfig(p, serverExe, mode, forceSchemaMode, rootKey: "mcpServers", includeTypeStdio: false);
                            result.Configured.Add("Claude Desktop");
                            break;
                        }
                        case "claude-code":
                            UpdateJsonMcpConfig(Path.Combine(userProfile, ".claude.json"), serverExe, mode, forceSchemaMode, "mcpServers", false);
                            result.Configured.Add("Claude Code");
                            break;
                        case "antigravity":
                            foreach (string p in GetAntigravityConfigPaths(userProfile))
                                UpdateJsonMcpConfig(p, serverExe, mode, forceSchemaMode, "mcpServers", false);
                            result.Configured.Add("Antigravity");
                            break;
                        case "gemini-cli":
                            UpdateJsonMcpConfig(Path.Combine(userProfile, ".gemini", "settings.json"), serverExe, mode, forceSchemaMode, "mcpServers", false);
                            result.Configured.Add("Gemini CLI");
                            break;
                        case "cursor":
                            UpdateJsonMcpConfig(Path.Combine(userProfile, ".cursor", "mcp.json"), serverExe, mode, forceSchemaMode, "mcpServers", false);
                            result.Configured.Add("Cursor");
                            break;
                        case "windsurf":
                            UpdateJsonMcpConfig(Path.Combine(userProfile, ".codeium", "windsurf", "mcp_config.json"), serverExe, mode, forceSchemaMode, "mcpServers", false);
                            result.Configured.Add("Windsurf");
                            break;
                        case "vscode":
                            UpdateJsonMcpConfig(Path.Combine(appData, "Code", "User", "mcp.json"), serverExe, mode, forceSchemaMode, "servers", includeTypeStdio: true);
                            result.Configured.Add("VS Code");
                            break;
                        case "codex":
                            UpdateCodexToml(Path.Combine(userProfile, ".codex", "config.toml"), serverExe, mode);
                            result.Configured.Add("Codex CLI");
                            break;
                    }
                }
                catch (Exception ex)
                {
                    result.Failed.Add($"{client} ({ex.Message})");
                }
            }

            if (customConfigs != null)
            {
                foreach (string rawPath in customConfigs.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var resolvedFiles = ResolveCustomConfigPaths(rawPath);
                        foreach (string file in resolvedFiles)
                        {
                            if (file.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
                            {
                                UpdateCodexToml(file, serverExe, mode);
                            }
                            else
                            {
                                (string rootKey, bool includeTypeStdio) = DetectJsonConfigSchema(file);
                                UpdateJsonMcpConfig(file, serverExe, mode, forceSchemaMode, rootKey, includeTypeStdio);
                            }
                        }
                        string label = resolvedFiles.Count == 1
                            ? $"Custom ({Path.GetFileName(resolvedFiles[0])})"
                            : $"Custom ({resolvedFiles.Count} files)";
                        result.Configured.Add(label);
                    }
                    catch (Exception ex)
                    {
                        result.Failed.Add($"custom:{rawPath} ({ex.Message})");
                    }
                }
            }

            return result;
        }

        public static void UpdateJsonMcpConfig(
            string configPath,
            string serverExe,
            string schemaMode,
            bool forceSchemaMode,
            string rootKey,
            bool includeTypeStdio)
        {
            JObject root = new JObject();
            if (File.Exists(configPath))
            {
                string raw = File.ReadAllText(configPath, Encoding.UTF8);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    // Newtonsoft.Json handles JSONC comments and trailing commas cleanly
                    root = JObject.Parse(raw, JsoncSettings);
                }
            }

            if (root[rootKey] is not JObject servers)
            {
                servers = new JObject();
                root[rootKey] = servers;
            }

            var envObj = new JObject();
            if (servers[LegacyServerKey] is JObject legacyEntry && legacyEntry["env"] is JObject legacyEnv)
            {
                foreach (var prop in legacyEnv.Properties())
                    envObj[prop.Name] = prop.Value.DeepClone();
            }
            if (servers[ServerKey] is JObject existingEntry && existingEntry["env"] is JObject existingEnv)
            {
                foreach (var prop in existingEnv.Properties())
                    envObj[prop.Name] = prop.Value.DeepClone();
            }

            if (forceSchemaMode || envObj["SCIO_SCHEMA_MODE"] == null)
                envObj["SCIO_SCHEMA_MODE"] = schemaMode;

            var entry = new JObject();
            if (includeTypeStdio)
                entry["type"] = "stdio";
            entry["command"] = serverExe;
            entry["args"] = new JArray();
            entry["env"] = envObj;

            servers[ServerKey] = entry;
            servers.Remove(LegacyServerKey);
            WriteAtomicUtf8(configPath, root.ToString(Formatting.Indented) + "\n");
        }

        public static void UpdateCodexToml(string configPath, string serverExe, string schemaMode)
        {
            string escapedExe = serverExe.Replace("\\", "\\\\");
            string block =
                "[mcp_servers.sutra]\n" +
                $"command = \"{escapedExe}\"\n" +
                "args = []\n\n" +
                "[mcp_servers.sutra.env]\n" +
                $"SCIO_SCHEMA_MODE = \"{schemaMode}\"\n";

            if (!File.Exists(configPath))
            {
                WriteAtomicUtf8(configPath, block);
                return;
            }

            var lines = File.ReadAllLines(configPath, Encoding.UTF8);
            var outLines = new List<string>();
            bool skip = false;
            foreach (string line in lines)
            {
                if (line.TrimStart().StartsWith("[", StringComparison.Ordinal))
                {
                    if (CodexSectionHeaderRx.IsMatch(line))
                    {
                        skip = true;
                        continue;
                    }
                    skip = false;
                }
                if (!skip) outLines.Add(line);
            }

            while (outLines.Count > 0 && string.IsNullOrWhiteSpace(outLines[outLines.Count - 1]))
                outLines.RemoveAt(outLines.Count - 1);

            var sb = new StringBuilder();
            if (outLines.Count > 0)
            {
                sb.Append(string.Join("\n", outLines));
                sb.Append("\n\n");
            }
            sb.Append(block);
            WriteAtomicUtf8(configPath, sb.ToString());
        }

        public static List<string> GetAntigravityConfigPaths(string userProfile)
        {
            var paths = new List<string>
            {
                Path.Combine(userProfile, ".gemini", "config", "mcp_config.json")
            };
            string legacyDir = Path.Combine(userProfile, ".gemini", "antigravity");
            if (Directory.Exists(legacyDir))
                paths.Add(Path.Combine(legacyDir, "mcp_config.json"));
            return paths;
        }

        public static List<string> ResolveCustomConfigPaths(string inputPath)
        {
            string expanded = Environment.ExpandEnvironmentVariables(inputPath.Trim().Trim('"'));
            if (File.Exists(expanded) ||
                expanded.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                expanded.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
                return new List<string> { expanded };

            // Directory path: look for existing known MCP JSON/TOML files inside it, or default to mcp_config.json
            string[] candidates = { "mcp_config.json", "claude_desktop_config.json", "mcp.json", "settings.json", ".claude.json", "config.toml" };
            var found = new List<string>();
            if (Directory.Exists(expanded))
            {
                foreach (string name in candidates)
                {
                    string candidatePath = Path.Combine(expanded, name);
                    if (File.Exists(candidatePath))
                        found.Add(candidatePath);
                }
            }
            if (found.Count > 0)
                return found;

            return new List<string> { Path.Combine(expanded, "mcp_config.json") };
        }

        private static (string rootKey, bool includeTypeStdio) DetectJsonConfigSchema(string configPath)
        {
            try
            {
                if (File.Exists(configPath))
                {
                    string raw = File.ReadAllText(configPath, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        var obj = JObject.Parse(raw, JsoncSettings);
                        if (obj["servers"] is JObject && obj["mcpServers"] == null)
                            return ("servers", true);
                        if (obj["mcpServers"] is JObject)
                            return ("mcpServers", false);
                    }
                }
            }
            catch { }

            string fileName = Path.GetFileName(configPath);
            string parentName = Path.GetFileName(Path.GetDirectoryName(configPath) ?? string.Empty);
            if (string.Equals(fileName, "mcp.json", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(parentName, "User", StringComparison.OrdinalIgnoreCase))
            {
                return ("servers", true);
            }
            return ("mcpServers", false);
        }

        private static List<string> GetClaudeMsixDirs(string localAppData)
        {
            var pkgsRoot = Path.Combine(localAppData, "Packages");
            if (!Directory.Exists(pkgsRoot)) return new List<string>();
            try
            {
                return Directory.GetDirectories(pkgsRoot, "Claude_*").ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        private static void WriteAtomicUtf8(string path, string content)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir!);

            if (File.Exists(path))
            {
                try { File.Copy(path, path + ".bak", overwrite: true); } catch { }
            }

            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Utf8NoBom);

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                    return;
                }
                catch when (attempt < 3)
                {
                    Thread.Sleep(300);
                }
            }
            // Final fallback: direct overwrite
            File.Copy(tmp, path, overwrite: true);
            try { File.Delete(tmp); } catch { }
        }
    }
}
