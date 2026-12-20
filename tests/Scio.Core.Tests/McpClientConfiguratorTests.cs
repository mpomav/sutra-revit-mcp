using System;
using System.IO;
using Newtonsoft.Json.Linq;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    public sealed class McpClientConfiguratorTests
    {
        private static string CreateTempDir(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"sutra_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        [Fact]
        public void Configure_HandlesJsoncCommentsPreservesOtherServersAndWritesBackups()
        {
            string tmp = CreateTempDir("mcpcfg");
            try
            {
                string userProf = Path.Combine(tmp, "User José");
                string appData = Path.Combine(userProf, "AppData", "Roaming");
                string localAppData = Path.Combine(userProf, "AppData", "Local");

                // Simulate VS Code mcp.json with JSONC comments + another server
                string vscodeDir = Path.Combine(appData, "Code", "User");
                Directory.CreateDirectory(vscodeDir);
                string vscodeCfg = Path.Combine(vscodeDir, "mcp.json");
                File.WriteAllText(vscodeCfg, "{\n  // User comment in VS Code\n  \"servers\": {\n    \"other-mcp\": { \"type\": \"stdio\", \"command\": \"node\", \"args\": [\"x.js\"] }\n  }\n}\n");

                // Simulate Claude Desktop MSIX + classic
                string msixDir = Path.Combine(localAppData, "Packages", "Claude_pzs8sxrjxfjjc");
                Directory.CreateDirectory(msixDir);
                Directory.CreateDirectory(Path.Combine(appData, "Claude"));

                // Simulate Codex TOML with existing unrelated server
                string codexDir = Path.Combine(userProf, ".codex");
                Directory.CreateDirectory(codexDir);
                string codexCfg = Path.Combine(codexDir, "config.toml");
                File.WriteAllText(codexCfg, "[mcp_servers.other]\ncommand = \"other.exe\"\n");

                string exe = @"C:\Users\User José\AppData\Local\Programs\Scio\MCP\server\scio-revit-mcp.exe";
                var res = McpClientConfigurator.Configure(
                    serverExe: exe,
                    clientsCsv: "vscode,claude-desktop,codex,cursor",
                    autoDetect: false,
                    schemaMode: "full",
                    forceSchemaMode: true,
                    userProfileOverride: userProf,
                    appDataOverride: appData,
                    localAppDataOverride: localAppData);

                Assert.Empty(res.Failed);
                Assert.Contains("VS Code", res.Configured);
                Assert.Contains("Claude Desktop", res.Configured);
                Assert.Contains("Codex CLI", res.Configured);
                Assert.Contains("Cursor", res.Configured);

                // Verify VS Code preserved other-mcp, wrote .bak, and registered under sutra with full mode
                Assert.True(File.Exists(vscodeCfg + ".bak"));
                var vsObj = JObject.Parse(File.ReadAllText(vscodeCfg));
                Assert.NotNull(vsObj["servers"]?["other-mcp"]);
                Assert.Null(vsObj["servers"]?["scio-revit"]);
                Assert.Equal("stdio", vsObj["servers"]?["sutra"]?.Value<string>("type"));
                Assert.Equal("full", vsObj["servers"]?["sutra"]?["env"]?.Value<string>("SCIO_SCHEMA_MODE"));

                // Verify Claude MSIX + classic both written
                Assert.True(File.Exists(Path.Combine(msixDir, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json")));
                Assert.True(File.Exists(Path.Combine(appData, "Claude", "claude_desktop_config.json")));

                // Verify Codex TOML preserved [mcp_servers.other] and added [mcp_servers.sutra]
                string toml = File.ReadAllText(codexCfg);
                Assert.Contains("[mcp_servers.other]", toml);
                Assert.Contains("[mcp_servers.sutra]", toml);
                Assert.DoesNotContain("scio-revit", toml.Replace(exe.Replace("\\", "\\\\"), ""));
                Assert.Contains("SCIO_SCHEMA_MODE = \"full\"", toml);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        [Fact]
        public void Configure_MigratesLegacyScioRevitAndCoexistsWithOtherRevitMcps()
        {
            string tmp = CreateTempDir("mcpcoexist");
            try
            {
                string userProf = Path.Combine(tmp, "User");
                string appData = Path.Combine(userProf, "AppData", "Roaming");
                string localAppData = Path.Combine(userProf, "AppData", "Local");

                // Claude Desktop with pyRevit + Horizun + legacy scio-revit
                string claudeDir = Path.Combine(appData, "Claude");
                Directory.CreateDirectory(claudeDir);
                string claudeCfg = Path.Combine(claudeDir, "claude_desktop_config.json");
                File.WriteAllText(claudeCfg, @"{""mcpServers"":{""revit-mcp-python"":{""command"":""uv"",""args"":[""run"",""main.py""]},""horizun"":{""command"":""node"",""args"":[""horizun.js""]},""scio-revit"":{""command"":""old.exe"",""args"":[],""env"":{""SCIO_CUSTOM_FLAG"":""1"",""SCIO_SCHEMA_MODE"":""facade""}}}}");

                // Antigravity with autodesk-revit + revit-mcp-python + nonicatab-revit
                string agyDir = Path.Combine(userProf, ".gemini", "antigravity");
                Directory.CreateDirectory(agyDir);
                string agyCfg = Path.Combine(agyDir, "mcp_config.json");
                File.WriteAllText(agyCfg, @"{""mcpServers"":{""autodesk-revit"":{""command"":""revit.exe""},""revit-mcp-python"":{""command"":""python""},""nonicatab-revit"":{""command"":""nonica.exe""}}}");

                string exe = @"C:\Users\User\AppData\Local\Programs\Scio\MCP\server\scio-revit-mcp.exe";
                var res = McpClientConfigurator.Configure(
                    serverExe: exe,
                    clientsCsv: "claude-desktop,antigravity",
                    autoDetect: false,
                    schemaMode: "codemode",
                    forceSchemaMode: false,
                    userProfileOverride: userProf,
                    appDataOverride: appData,
                    localAppDataOverride: localAppData);

                Assert.Empty(res.Failed);

                // Claude Desktop: legacy scio-revit migrated to sutra, custom env preserved, pyRevit & Horizun intact
                var cObj = JObject.Parse(File.ReadAllText(claudeCfg));
                var cSrvs = (JObject)cObj["mcpServers"]!;
                Assert.NotNull(cSrvs["revit-mcp-python"]);
                Assert.NotNull(cSrvs["horizun"]);
                Assert.Null(cSrvs["scio-revit"]);
                Assert.NotNull(cSrvs["sutra"]);
                Assert.Equal(exe, cSrvs["sutra"]!.Value<string>("command"));
                Assert.Equal("1", cSrvs["sutra"]!["env"]!.Value<string>("SCIO_CUSTOM_FLAG"));
                Assert.Equal("facade", cSrvs["sutra"]!["env"]!.Value<string>("SCIO_SCHEMA_MODE"));

                // Antigravity (legacy): sutra added alongside autodesk-revit, revit-mcp-python, nonicatab-revit
                var aObj = JObject.Parse(File.ReadAllText(agyCfg));
                var aSrvs = (JObject)aObj["mcpServers"]!;
                Assert.NotNull(aSrvs["autodesk-revit"]);
                Assert.NotNull(aSrvs["revit-mcp-python"]);
                Assert.NotNull(aSrvs["nonicatab-revit"]);
                Assert.NotNull(aSrvs["sutra"]);
                Assert.Equal("codemode", aSrvs["sutra"]!["env"]!.Value<string>("SCIO_SCHEMA_MODE"));

                // Antigravity (current ~/.gemini/config/mcp_config.json): always written too
                string agyCurrentCfg = Path.Combine(userProf, ".gemini", "config", "mcp_config.json");
                Assert.True(File.Exists(agyCurrentCfg));
                var aCurObj = JObject.Parse(File.ReadAllText(agyCurrentCfg));
                Assert.NotNull(aCurObj["mcpServers"]!["sutra"]);
                Assert.Equal(exe, aCurObj["mcpServers"]!["sutra"]!.Value<string>("command"));
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        [Fact]
        public void Configure_AutoDetectsAntigravityFromGeminiConfigAndMigratesLegacyKey()
        {
            string tmp = CreateTempDir("agy_cur");
            try
            {
                string userProf = Path.Combine(tmp, "User");
                string appData = Path.Combine(userProf, "AppData", "Roaming");
                string localAppData = Path.Combine(userProf, "AppData", "Local");

                // Only ~/.gemini/config exists (no ~/.gemini/antigravity)
                string agyCurrentDir = Path.Combine(userProf, ".gemini", "config");
                Directory.CreateDirectory(agyCurrentDir);
                string agyCurrentCfg = Path.Combine(agyCurrentDir, "mcp_config.json");
                File.WriteAllText(agyCurrentCfg, @"{""mcpServers"":{""codegraph"":{""command"":""codegraph""},""scio-revit"":{""command"":""old.exe"",""args"":[]}}}");

                string exe = @"C:UsersUserAppDataLocalProgramsScioMCPserverscio-revit-mcp.exe";
                var res = McpClientConfigurator.Configure(
                    serverExe: exe,
                    clientsCsv: null,
                    autoDetect: true,
                    schemaMode: "codemode",
                    forceSchemaMode: false,
                    userProfileOverride: userProf,
                    appDataOverride: appData,
                    localAppDataOverride: localAppData);

                Assert.Empty(res.Failed);
                Assert.Contains("Antigravity", res.Configured);

                var obj = JObject.Parse(File.ReadAllText(agyCurrentCfg));
                var srvs = (JObject)obj["mcpServers"]!;
                Assert.NotNull(srvs["codegraph"]);
                Assert.Null(srvs["scio-revit"]);
                Assert.NotNull(srvs["sutra"]);
                Assert.Equal(exe, srvs["sutra"]!.Value<string>("command"));

                // Must not create legacy folder when it did not exist
                Assert.False(File.Exists(Path.Combine(userProf, ".gemini", "antigravity", "mcp_config.json")));
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        [Fact]
        public void Configure_SupportsCustomConfigFoldersAndDirectFiles()
        {
            string tmp = CreateTempDir("custom_mcp");
            try
            {
                string userProf = Path.Combine(tmp, "User");
                string appData = Path.Combine(userProf, "AppData", "Roaming");
                string localAppData = Path.Combine(userProf, "AppData", "Local");

                // 1) Folder containing an existing claude_desktop_config.json
                string folderWithClaude = Path.Combine(tmp, "portable-claude");
                Directory.CreateDirectory(folderWithClaude);
                string claudeFile = Path.Combine(folderWithClaude, "claude_desktop_config.json");
                File.WriteAllText(claudeFile, @"{""mcpServers"":{""other"":{""command"":""other.exe""}}}");

                // 2) Empty folder -> should create mcp_config.json
                string emptyFolder = Path.Combine(tmp, "custom-agy");
                Directory.CreateDirectory(emptyFolder);

                // 3) Direct VS Code style file using "servers" root key
                string directVsCodeFile = Path.Combine(tmp, "User", "mcp.json");
                Directory.CreateDirectory(Path.GetDirectoryName(directVsCodeFile)!);
                File.WriteAllText(directVsCodeFile, @"{""servers"":{""existing"":{""type"":""stdio"",""command"":""node""}}}");

                // 4) Folder containing a Codex config.toml
                string codexCustomFolder = Path.Combine(tmp, "custom-codex");
                Directory.CreateDirectory(codexCustomFolder);
                string codexToml = Path.Combine(codexCustomFolder, "config.toml");
                File.WriteAllText(codexToml, "[mcp_servers.other]\ncommand = \"other.exe\"\n");

                string exe = @"C:\Users\User\AppData\Local\Programs\Scio\MCP\server\scio-revit-mcp.exe";
                var res = McpClientConfigurator.Configure(
                    serverExe: exe,
                    clientsCsv: "",
                    autoDetect: false,
                    schemaMode: "codemode",
                    forceSchemaMode: true,
                    userProfileOverride: userProf,
                    appDataOverride: appData,
                    localAppDataOverride: localAppData,
                    customConfigs: new[] { folderWithClaude, emptyFolder, directVsCodeFile, codexCustomFolder });

                Assert.Empty(res.Failed);
                Assert.Equal(4, res.Configured.Count);

                string tomlText = File.ReadAllText(codexToml);
                Assert.Contains("[mcp_servers.other]", tomlText);
                Assert.Contains("[mcp_servers.sutra]", tomlText);

                var cObj = JObject.Parse(File.ReadAllText(claudeFile));
                Assert.NotNull(cObj["mcpServers"]!["other"]);
                Assert.NotNull(cObj["mcpServers"]!["sutra"]);

                string createdFile = Path.Combine(emptyFolder, "mcp_config.json");
                Assert.True(File.Exists(createdFile));
                Assert.NotNull(JObject.Parse(File.ReadAllText(createdFile))["mcpServers"]!["sutra"]);

                var vObj = JObject.Parse(File.ReadAllText(directVsCodeFile));
                Assert.NotNull(vObj["servers"]!["existing"]);
                Assert.Equal("stdio", vObj["servers"]!["sutra"]!.Value<string>("type"));
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }
    }
}
