using System;
using System.IO;
using System.Text;
using Autodesk.Revit.DB;
using IronPython.Hosting;
using Microsoft.Scripting.Hosting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Revit.Python
{
    public sealed class ExecutePythonInput
    {
        [ScioParam("Inline Python script to execute inside Revit.")]
        public string? Code { get; set; }

        [ScioParam("Optional absolute path to a .py file under allowed_script_roots to execute instead of inline code.")]
        public string? CodePath { get; set; }

        [ScioParam("Alias for code_path: absolute path to a .py file under allowed_script_roots.")]
        public string? ScriptPath { get; set; }

        [ScioParam("Optional arguments dictionary exposed to the script as __args__.")]
        public JObject? Args { get; set; }

        [ScioParam("When true, executes inside a Revit TransactionGroup and rolls back all changes, returning output and created element count without persisting modifications (default false).")]
        public bool DryRun { get; set; } = false;

        [ScioParam("Optional expected active document title or path.")]
        public string? TargetDocument { get; set; }
    }

    /// <summary>
    /// Clean-room IronPython execution command. Requires PermissionProfile.UnsafeCode
    /// (or live allow_execute_python=true in settings.json), enforces allowed_script_roots
    /// for file scripts, supports TransactionGroup dry_run rollback, and reports SHA-256 audit metadata.
    /// </summary>
    [ScioTool("scio_execute_python", "unsafe_code", "Execute an authorized IronPython script inside the active Autodesk Revit session. Supports dry_run rollback, allowed_script_roots containment, and audit SHA-256 metadata.", ReadOnly = false)]
    public sealed class ExecutePythonCommand : IRevitCommand
    {
        private ScriptEngine? _engine;

        public ToolDescriptor Descriptor { get; } =
            JsonSchemaBuilder.DescribeTool(typeof(ExecutePythonCommand), typeof(ExecutePythonInput));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            if (context.PermissionProfile != PermissionProfile.UnsafeCode && !SutraSettings.IsPythonAuthorized())
            {
                return ToolResponse.Refusal(
                    request.RequestId,
                    "python_not_authorized",
                    "IronPython execution is disabled. Enable UnsafeCode permission in Sutra ribbon or settings.json first.");
            }

            var input = request.Arguments.ToObject<ExecutePythonInput>() ?? new ExecutePythonInput();
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? input.DryRun;
            string? code = input.Code;
            string? resolvedPath = null;
            string? rawPath = !string.IsNullOrWhiteSpace(input.CodePath) ? input.CodePath : input.ScriptPath;

            if (!string.IsNullOrWhiteSpace(rawPath))
            {
                if (!SutraSettings.ValidateAllowedScriptPath(rawPath, out resolvedPath, out string? pathErr))
                    return ToolResponse.Refusal(request.RequestId, "script_path_not_allowed", pathErr ?? "Invalid script path.");
                if (!File.Exists(resolvedPath!))
                    return ToolResponse.Refusal(request.RequestId, "file_not_found", $"Script file not found: {resolvedPath}");
                code = File.ReadAllText(resolvedPath!, Encoding.UTF8);
            }

            if (string.IsNullOrWhiteSpace(code))
                return ToolResponse.Refusal(request.RequestId, "missing_code", "Provide either 'code' or 'code_path' / 'script_path'.");

            string scriptSha256 = SutraSettings.ComputeSha256Hex(code!);
            var doc = context.RequireActiveDocument(input.TargetDocument ?? request.TargetDocument);

            try
            {
                _engine ??= CreateEngine();
                var scope = _engine.CreateScope();
                scope.SetVariable("__revit__", context.UiApplication);
                scope.SetVariable("uiapp", context.UiApplication);
                scope.SetVariable("uidoc", context.ActiveUiDocument);
                scope.SetVariable("doc", doc);
                scope.SetVariable("__args__", input.Args?.ToString(Formatting.None) ?? "{}");
                scope.SetVariable("__dry_run__", dryRun);
                scope.SetVariable("__script_path__", resolvedPath ?? string.Empty);
                scope.SetVariable("__output__", (object?)null);

                using (var stdout = new MemoryStream())
                using (var stderr = new MemoryStream())
                {
                    try
                    {
                        _engine.Runtime.IO.SetOutput(stdout, Encoding.UTF8);
                        _engine.Runtime.IO.SetErrorOutput(stderr, Encoding.UTF8);

                        var source = _engine.CreateScriptSourceFromString(code!);
                        int elementsBefore = 0;
                        int elementsAfter = 0;
                        int elementsCreated = 0;
                        bool rolledBack = false;

                        if (dryRun)
                        {
                            elementsBefore = CountDocumentElements(doc);
                            using (var tg = new TransactionGroup(doc, "Sutra Python Dry-Run"))
                            {
                                tg.Start();
                                try
                                {
                                    source.Execute(scope);
                                    elementsAfter = CountDocumentElements(doc);
                                    elementsCreated = Math.Max(0, elementsAfter - elementsBefore);
                                }
                                finally
                                {
                                    if (tg.HasStarted())
                                    {
                                        tg.RollBack();
                                        rolledBack = true;
                                    }
                                }
                            }
                        }
                        else
                        {
                            source.Execute(scope);
                        }

                        string outText = Encoding.UTF8.GetString(stdout.ToArray());
                        string errText = Encoding.UTF8.GetString(stderr.ToArray());

                        object? rawOutput = scope.ContainsVariable("__output__") ? scope.GetVariable("__output__") : null;
                        JToken? structuredOutput = rawOutput != null ? JToken.FromObject(rawOutput) : null;

                        var data = new JObject
                        {
                            ["doc_title"] = doc.Title ?? string.Empty,
                            ["script_path"] = resolvedPath ?? "inline",
                            ["script_sha256"] = scriptSha256,
                            ["dry_run"] = dryRun,
                            ["stdout"] = outText,
                            ["stderr"] = errText,
                            ["output"] = structuredOutput
                        };

                        if (dryRun)
                        {
                            data["rolled_back"] = rolledBack;
                            data["elements_before"] = elementsBefore;
                            data["elements_after_before_rollback"] = elementsAfter;
                            data["elements_created_count"] = elementsCreated;
                        }

                        return ToolResponse.Success(
                            request.RequestId,
                            data,
                            dryRun
                                ? $"Python dry_run completed and rolled back ({elementsCreated} element(s) created prior to rollback)."
                                : "Python script completed (self-reported).",
                            dryRun ? VerificationStatus.DryRunPreview : VerificationStatus.SelfReportedVerified,
                            hostVerified: false);
                    }
                    finally
                    {
                        try
                        {
                            _engine.Runtime.IO.SetOutput(Stream.Null, Encoding.UTF8);
                            _engine.Runtime.IO.SetErrorOutput(Stream.Null, Encoding.UTF8);
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                return ToolResponse.Failure(
                    request.RequestId,
                    "python_execution_error",
                    ex.Message,
                    details: new JObject
                    {
                        ["exception_type"] = ex.GetType().FullName,
                        ["stack_trace"] = ex.StackTrace ?? string.Empty,
                        ["inner_error"] = ex.InnerException?.Message
                    });
            }
        }

        private static int CountDocumentElements(Document doc)
        {
            try
            {
                return new FilteredElementCollector(doc)
                    .WhereElementIsNotElementType()
                    .GetElementCount();
            }
            catch
            {
                return 0;
            }
        }

        private static ScriptEngine CreateEngine()
        {
#if NET8_0_OR_GREATER
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#endif
            var engine = IronPython.Hosting.Python.CreateEngine();
            engine.Runtime.LoadAssembly(typeof(Autodesk.Revit.DB.Document).Assembly);
            engine.Runtime.LoadAssembly(typeof(Autodesk.Revit.UI.UIApplication).Assembly);
            return engine;
        }
    }
}
