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

                // Verify VS Code preserved other-mcp, wrote .bak, and set full mode
                Assert.True(File.Exists(vscodeCfg + ".bak"));
                var vsObj = JObject.Parse(File.ReadAllText(vscodeCfg));
                Assert.NotNull(vsObj["servers"]?["other-mcp"]);
                Assert.Equal("stdio", vsObj["servers"]?["scio-revit"]?.Value<string>("type"));
                Assert.Equal("full", vsObj["servers"]?["scio-revit"]?["env"]?.Value<string>("SCIO_SCHEMA_MODE"));

                // Verify Claude MSIX + classic both written
                Assert.True(File.Exists(Path.Combine(msixDir, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json")));
                Assert.True(File.Exists(Path.Combine(appData, "Claude", "claude_desktop_config.json")));

                // Verify Codex TOML preserved [mcp_servers.other] and added quoted scio-revit
                string toml = File.ReadAllText(codexCfg);
                Assert.Contains("[mcp_servers.other]", toml);
                Assert.Contains("[mcp_servers.\"scio-revit\"]", toml);
                Assert.Contains("SCIO_SCHEMA_MODE = \"full\"", toml);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }
    }
}
