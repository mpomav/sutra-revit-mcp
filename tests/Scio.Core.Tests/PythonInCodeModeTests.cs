using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Server;
using Xunit;

namespace Scio.Core.Tests
{
    [Collection("ProcessState")]
    public sealed class PythonInCodeModeTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _settingsPath;
        private readonly string _allowedRoot;
        private readonly string _outsideRoot;
        private readonly string _dbPath;

        public PythonInCodeModeTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "sutra-py-cm-" + Guid.NewGuid().ToString("N"));
            _allowedRoot = Path.Combine(_tempDir, "allowed_scripts");
            _outsideRoot = Path.Combine(_tempDir, "outside_scripts");
            Directory.CreateDirectory(_allowedRoot);
            Directory.CreateDirectory(_outsideRoot);
            _settingsPath = Path.Combine(_tempDir, "settings.json");
            _dbPath = Path.Combine(_tempDir, "audit.db");
            SutraSettings.SettingsPathOverride = _settingsPath;
        }

        public void Dispose()
        {
            SutraSettings.SettingsPathOverride = null;
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
            }
            catch { }
        }

        private static ServerToolRegistry CreateRegistryWithPythonDescriptor()
        {
            var reg = new ServerToolRegistry { MockMode = true };
            reg.TraceRecorder.Enabled = false;
            _ = new McpStdioHost(reg, "codemode");
            reg.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_execute_python",
                Pack = "unsafe_code",
                ReadOnly = false,
                Description = "Execute authorized IronPython script.",
                InputSchema = JObject.Parse(@"{
  ""type"": ""object"",
  ""properties"": {
    ""code"": { ""type"": ""string"" },
    ""code_path"": { ""type"": ""string"" },
    ""script_path"": { ""type"": ""string"" },
    ""args"": { ""type"": ""object"" },
    ""dry_run"": { ""type"": ""boolean"" },
    ""target_document"": { ""type"": ""string"" }
  },
  ""additionalProperties"": false
}")
            });
            return reg;
        }

        [Fact]
        public void Approval_persists_to_settings_json_and_audit_access_reads_it_live()
        {
            var reg = CreateRegistryWithPythonDescriptor();

            var before = AuditAccessTool.HandleAuditAccess(reg);
            Assert.False(before.Value<bool>("python_authorized"));
            Assert.Equal("SafeWrite", before.Value<string>("permission_profile"));

            // Simulate owner approving UnsafeCode in Revit ribbon
            SutraSettings.PersistPermissionProfile(PermissionProfile.UnsafeCode);

            var after = AuditAccessTool.HandleAuditAccess(reg);
            Assert.True(after.Value<bool>("python_authorized"));
            Assert.Equal("UnsafeCode", after.Value<string>("permission_profile"));
            Assert.Equal(PermissionProfile.UnsafeCode, SutraSettings.ReadPersistedPermissionProfile());

            // Revoking returns to SafeWrite
            SutraSettings.PersistPermissionProfile(PermissionProfile.SafeWrite);
            var revoked = AuditAccessTool.HandleAuditAccess(reg);
            Assert.False(revoked.Value<bool>("python_authorized"));
            Assert.Equal("SafeWrite", revoked.Value<string>("permission_profile"));
        }

        [Fact]
        public async Task CodeMode_allows_authorized_inline_python_when_read_only_false_and_blocks_when_read_only_true()
        {
            SutraSettings.PersistPermissionProfile(PermissionProfile.UnsafeCode);
            var reg = CreateRegistryWithPythonDescriptor();

            // 1. read_only = true MUST still block Python
            var roResp = await reg.DispatchAsync(new ToolRequest
            {
                RequestId = "py-ro",
                Tool = CodeModeTool.ToolName,
                Arguments = new JObject
                {
                    ["read_only"] = true,
                    ["code"] = "return scio.call('scio_execute_python', { code: 'print(doc.Title)' });"
                }
            }, CancellationToken.None);
            Assert.False(roResp.Ok);
            Assert.Contains("read_only=true", roResp.Error?.Message ?? string.Empty);

            // 2. read_only = false + python_authorized = true MUST allow inline Python
            var rwResp = await reg.DispatchAsync(new ToolRequest
            {
                RequestId = "py-rw",
                Tool = CodeModeTool.ToolName,
                Arguments = new JObject
                {
                    ["read_only"] = false,
                    ["code"] = "return scio.call('scio_execute_python', { code: 'print(doc.Title)', dry_run: true });"
                }
            }, CancellationToken.None);
            Assert.True(rwResp.Ok, rwResp.Error?.Message);
        }

        [Fact]
        public async Task CodeMode_enforces_allowed_script_roots_for_external_py_files()
        {
            SutraSettings.PersistPermissionProfile(PermissionProfile.UnsafeCode);
            var settingsObj = SutraSettings.ReadSettingsObject();
            settingsObj["allowed_script_roots"] = new JArray(_allowedRoot);
            File.WriteAllText(_settingsPath, settingsObj.ToString());

            string goodScript = Path.Combine(_allowedRoot, "armado.py");
            string badScript = Path.Combine(_outsideRoot, "evil.py");
            File.WriteAllText(goodScript, "print('ok')\n");
            File.WriteAllText(badScript, "print('nope')\n");

            var reg = CreateRegistryWithPythonDescriptor();

            // Outside allowed_script_roots -> rejected with clear message
            var badResp = await reg.DispatchAsync(new ToolRequest
            {
                RequestId = "py-bad-root",
                Tool = CodeModeTool.ToolName,
                Arguments = new JObject
                {
                    ["read_only"] = false,
                    ["code"] = $"return scio.call('scio_execute_python', {{ code_path: {Newtonsoft.Json.JsonConvert.ToString(badScript)} }});"
                }
            }, CancellationToken.None);
            Assert.False(badResp.Ok);
            Assert.Contains("allowed_script_roots", badResp.Error?.Message ?? string.Empty);

            // Inside allowed_script_roots -> allowed
            var goodResp = await reg.DispatchAsync(new ToolRequest
            {
                RequestId = "py-good-root",
                Tool = CodeModeTool.ToolName,
                Arguments = new JObject
                {
                    ["read_only"] = false,
                    ["code"] = $"return scio.call('scio_execute_python', {{ script_path: {Newtonsoft.Json.JsonConvert.ToString(goodScript)}, dry_run: true }});"
                }
            }, CancellationToken.None);
            Assert.True(goodResp.Ok, goodResp.Error?.Message);
        }

        [Fact]
        public async Task CodeMode_allows_promote_script_read_ops_when_authorized_and_blocks_approve()
        {
            SutraSettings.PersistPermissionProfile(PermissionProfile.UnsafeCode);
            var reg = CreateRegistryWithPythonDescriptor();

            var listResp = await reg.DispatchAsync(new ToolRequest
            {
                RequestId = "prom-list",
                Tool = CodeModeTool.ToolName,
                Arguments = new JObject
                {
                    ["read_only"] = false,
                    ["code"] = "return scio.call('scio_promote_script', { operation: 'list' });"
                }
            }, CancellationToken.None);
            Assert.True(listResp.Ok, listResp.Error?.Message);

            var approveResp = await reg.DispatchAsync(new ToolRequest
            {
                RequestId = "prom-approve",
                Tool = CodeModeTool.ToolName,
                Arguments = new JObject
                {
                    ["read_only"] = false,
                    ["code"] = "return scio.call('scio_promote_script', { operation: 'approve', id: 'gen-1' });"
                }
            }, CancellationToken.None);
            Assert.False(approveResp.Ok);
            Assert.Contains("blocked", approveResp.Error?.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void AuditLog_records_python_execution_with_script_path_and_sha256()
        {
            var reg = CreateRegistryWithPythonDescriptor();
            string script = "print(doc.Title)";
            string expectedSha = SutraSettings.ComputeSha256Hex(script);

            var req = new ToolRequest
            {
                RequestId = "py-audit-1",
                Tool = "scio_execute_python",
                Arguments = new JObject
                {
                    ["code"] = script,
                    ["dry_run"] = true,
                    ["args"] = new JObject { ["reglas"] = new JArray("SSHH-002") }
                }
            };
            var resp = ToolResponse.Success(
                "py-audit-1",
                new JObject
                {
                    ["doc_title"] = "XXXXXX-DGI-XXX-XXX-M3-EST-002",
                    ["script_path"] = "inline",
                    ["script_sha256"] = expectedSha,
                    ["dry_run"] = true,
                    ["elements_created_count"] = 0
                },
                "Python dry_run completed.",
                VerificationStatus.DryRunPreview,
                hostVerified: false);

            AuditLogTool.RecordFromDispatch(reg, req, resp, reg.FindDescriptor("scio_execute_python"), 42, _dbPath);

            var query = AuditLogTool.Handle(new JObject
            {
                ["operation"] = "query",
                ["tool"] = "scio_execute_python",
                ["limit"] = 10
            }, CancellationToken.None, _dbPath);

            var rows = Assert.IsType<JArray>(query["entries"]);
            Assert.Single(rows);
            var row = Assert.IsType<JObject>(rows[0]);
            Assert.Equal("scio_execute_python", row.Value<string>("tool_name"));
            Assert.Equal("XXXXXX-DGI-XXX-XXX-M3-EST-002", row.Value<string>("document_title"));
            Assert.Equal("dry_run", row.Value<string>("mode"));
            Assert.Contains(expectedSha.Substring(0, 12), row.Value<string>("summary") ?? string.Empty);

            var rawQuery = SqliteIngestor.QueryAuditLog("scio_execute_python", null, null, null, null, 10, _dbPath);
            var rawRow = Assert.IsType<JObject>(Assert.IsType<JArray>(rawQuery["rows"])[0]);
            Assert.Contains(expectedSha, rawRow.Value<string>("args_redacted_json") ?? string.Empty);
        }
    }
}
