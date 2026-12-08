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
    public sealed class CadRunLispTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _settingsPath;
        private readonly string _allowedRoot;
        private readonly string _outsideRoot;
        private readonly string _dbPath;

        public CadRunLispTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "sutra-lisp-" + Guid.NewGuid().ToString("N"));
            _allowedRoot = Path.Combine(_tempDir, "allowed_lisp");
            _outsideRoot = Path.Combine(_tempDir, "outside_lisp");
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

        private static ServerToolRegistry CreateRegistry()
        {
            var reg = new ServerToolRegistry { MockMode = true };
            reg.TraceRecorder.Enabled = false;
            _ = new McpStdioHost(reg, "codemode");
            return reg;
        }

        private void WriteSettings(bool lispAuthorized, string[]? allowedRoots = null, string[]? allowedFunctions = null)
        {
            var obj = new JObject
            {
                ["lisp_authorized"] = lispAuthorized
            };
            if (allowedRoots != null)
                obj["allowed_lisp_roots"] = new JArray(allowedRoots);
            if (allowedFunctions != null)
                obj["allowed_lisp_functions"] = new JArray(allowedFunctions);
            File.WriteAllText(_settingsPath, obj.ToString());
        }

        [Fact]
        public void Lisp_authorization_persists_and_audit_access_reports_it_live()
        {
            var reg = CreateRegistry();

            var before = AuditAccessTool.HandleAuditAccess(reg);
            Assert.False(before.Value<bool>("lisp_authorized"));

            SutraSettings.PersistLispAuthorization(true);
            var after = AuditAccessTool.HandleAuditAccess(reg);
            Assert.True(after.Value<bool>("lisp_authorized"));

            SutraSettings.PersistLispAuthorization(false);
            var revoked = AuditAccessTool.HandleAuditAccess(reg);
            Assert.False(revoked.Value<bool>("lisp_authorized"));
        }

        [Fact]
        public async Task Direct_dispatch_rejects_when_lisp_not_authorized()
        {
            string okLisp = Path.Combine(_allowedRoot, "SCIOCUADRO.lsp");
            File.WriteAllText(okLisp, "(defun scio-cuadro (x1 y1 x2 y2) nil)\n(vl-acad-defun 'scio-cuadro)");
            WriteSettings(lispAuthorized: false, allowedRoots: new[] { _allowedRoot });

            var reg = CreateRegistry();
            var resp = await reg.DispatchAsync(new ToolRequest
            {
                RequestId = "lisp-unauth",
                Tool = "scio_cad_run_lisp",
                Arguments = new JObject
                {
                    ["lisp_path"] = okLisp,
                    ["function"] = "scio-cuadro",
                    ["dry_run"] = true
                }
            }, CancellationToken.None);

            Assert.False(resp.Ok);
            Assert.Equal("lisp_not_authorized", resp.Error?.Code);
        }

        [Fact]
        public async Task Direct_dispatch_rejects_path_outside_allowed_lisp_roots_even_in_dry_run()
        {
            string outsideLisp = Path.Combine(_outsideRoot, "evil.lsp");
            File.WriteAllText(outsideLisp, "(defun f () nil)");
            WriteSettings(lispAuthorized: true, allowedRoots: new[] { _allowedRoot });

            var reg = CreateRegistry();
            var resp = await reg.DispatchAsync(new ToolRequest
            {
                RequestId = "lisp-outside",
                Tool = "scio_cad_run_lisp",
                Arguments = new JObject
                {
                    ["lisp_path"] = outsideLisp,
                    ["function"] = "f",
                    ["dry_run"] = true
                }
            }, CancellationToken.None);

            Assert.False(resp.Ok);
            Assert.Equal("lisp_path_not_allowed", resp.Error?.Code);
        }

        [Fact]
        public void Validation_rejects_interactive_c_commands_and_enforces_whitelist()
        {
            WriteSettings(lispAuthorized: true, allowedRoots: new[] { _allowedRoot }, allowedFunctions: new[] { "scio-cuadro" });

            Assert.False(SutraSettings.ValidateLispFunctionName("c:SCIOCUADRO", out _, out string? cErr));
            Assert.Contains("c:", cErr ?? string.Empty);

            Assert.False(SutraSettings.ValidateLispFunctionName("other-fn", out _, out string? wlErr));
            Assert.Contains("allowed_lisp_functions", wlErr ?? string.Empty);

            Assert.False(SutraSettings.ValidateLispFunctionName("(load \"x\")", out _, out _));

            Assert.True(SutraSettings.ValidateLispFunctionName("scio-cuadro", out string norm, out string? okErr));
            Assert.Equal("scio-cuadro", norm);
            Assert.Null(okErr);
        }

        [Fact]
        public void Validation_enforces_typed_args_and_blocks_free_lisp_expressions()
        {
            var validArgs = new JArray(100.5, 200.25, "label", new JArray(1, 2.5, 3));
            Assert.True(SutraSettings.ValidateLispArgs(validArgs, out string? err));
            Assert.Null(err);

            var exprArgs = new JArray("(command \"_ERASE\")");
            Assert.False(SutraSettings.ValidateLispArgs(exprArgs, out string? exprErr));
            Assert.Contains("(", exprErr ?? string.Empty);

            var spacedExprArgs = new JArray("   (load \"bad.lsp\")");
            Assert.False(SutraSettings.ValidateLispArgs(spacedExprArgs, out _));

            var badNested = new JArray { new JArray(1, "not-a-number") };
            Assert.False(SutraSettings.ValidateLispArgs(badNested, out _));

            var objArg = new JArray { new JObject { ["x"] = 1 } };
            Assert.False(SutraSettings.ValidateLispArgs(objArg, out _));
        }

        [Fact]
        public async Task CodeMode_blocks_lisp_when_read_only_true_and_allows_when_authorized_and_read_only_false()
        {
            string okLisp = Path.Combine(_allowedRoot, "SCIOCUADRO.lsp");
            File.WriteAllText(okLisp, "(defun scio-cuadro (x1 y1 x2 y2) nil)\n(vl-acad-defun 'scio-cuadro)");
            WriteSettings(lispAuthorized: true, allowedRoots: new[] { _allowedRoot }, allowedFunctions: new[] { "scio-cuadro" });

            var reg = CreateRegistry();
            string jsEscapedPath = okLisp.Replace("\\", "\\\\");

            // 1. read_only = true must block
            var roResp = await reg.DispatchAsync(new ToolRequest
            {
                RequestId = "cm-lisp-ro",
                Tool = CodeModeTool.ToolName,
                Arguments = new JObject
                {
                    ["read_only"] = true,
                    ["code"] = $"return scio.call('scio_cad_run_lisp', {{ lisp_path: '{jsEscapedPath}', function: 'scio-cuadro', args: [0, 0, 10, 10], dry_run: true }});"
                }
            }, CancellationToken.None);
            Assert.False(roResp.Ok);
            Assert.Contains("read_only=true", roResp.Error?.Message ?? string.Empty);

            // 2. read_only = false + lisp_authorized = true + valid path/fn/args must succeed
            var rwResp = await reg.DispatchAsync(new ToolRequest
            {
                RequestId = "cm-lisp-rw",
                Tool = CodeModeTool.ToolName,
                Arguments = new JObject
                {
                    ["read_only"] = false,
                    ["code"] = $"return scio.call('scio_cad_run_lisp', {{ lisp_path: '{jsEscapedPath}', function: 'scio-cuadro', args: [0, 0, 10, 10], dry_run: true }});"
                }
            }, CancellationToken.None);
            Assert.True(rwResp.Ok, rwResp.Error?.Message);
        }

        [Fact]
        public void AuditLog_records_lisp_execution_with_path_sha256_function_and_document()
        {
            string okLisp = Path.Combine(_allowedRoot, "SCIOCUADRO.lsp");
            File.WriteAllText(okLisp, "(defun scio-cuadro (x1 y1 x2 y2) \"out.csv\")\n(vl-acad-defun 'scio-cuadro)");
            string expectedSha = SutraSettings.ComputeFileSha256Hex(okLisp);

            var reg = CreateRegistry();
            var req = new ToolRequest
            {
                RequestId = "audit-lisp-1",
                Tool = "scio_cad_run_lisp",
                Arguments = new JObject
                {
                    ["lisp_path"] = okLisp,
                    ["function"] = "scio-cuadro",
                    ["args"] = new JArray(10.0, 20.0, 30.0, 40.0),
                    ["dry_run"] = false
                }
            };
            var resp = ToolResponse.Success(
                req.RequestId,
                new JObject
                {
                    ["ok"] = true,
                    ["document"] = "20. PAITA HOTEL v3.dwg",
                    ["lisp_path"] = okLisp,
                    ["function"] = "scio-cuadro",
                    ["return_value"] = "C:\\dwg\\20. PAITA HOTEL v3_cuadro_1.csv",
                    ["files_created"] = new JArray("C:\\dwg\\20. PAITA HOTEL v3_cuadro_1.csv"),
                    ["elapsed_ms"] = 412,
                    ["sha256_lisp"] = expectedSha
                },
                "AutoCAD 'cad_run_lisp' completed.",
                VerificationStatus.Verified,
                hostVerified: true);

            AuditLogTool.RecordFromDispatch(reg, req, resp, reg.FindDescriptor("scio_cad_run_lisp"), 412, _dbPath);

            var queried = AuditLogTool.Handle(new JObject
            {
                ["operation"] = "query",
                ["tool"] = "scio_cad_run_lisp"
            }, CancellationToken.None, _dbPath);

            Assert.Equal(1, queried.Value<int>("count"));
            var entry = (JObject)queried["entries"]![0]!;
            Assert.Equal("scio_cad_run_lisp", entry.Value<string>("tool_name"));
            Assert.Equal("20. PAITA HOTEL v3.dwg", entry.Value<string>("document_title"));
            Assert.Equal("cad", entry.Value<string>("host_app"));
            Assert.Contains("scio-cuadro", entry.Value<string>("summary") ?? string.Empty);
            Assert.Contains(expectedSha.Substring(0, 12), entry.Value<string>("summary") ?? string.Empty);
        }
    }
}
