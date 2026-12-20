using System;
using System.Collections;
using System.Collections.Generic;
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

        [ScioParam("When true, allows running the script even when no Revit document is open (doc and uidoc are None; Revit transactions are disabled). Useful for file, hash, or utility scripts.")]
        public bool NoDocument { get; set; } = false;
    }

    /// <summary>
    /// Clean-room IronPython execution command with crash-proof transaction safety (T21) and
    /// structured 'result' / '__output__' JSON serialization (T22).
    /// Always wraps execution in a Revit TransactionGroup on the API thread, provides a `with scio_tx('name'):`
    /// helper, forcibly rolls back & disposes any leaked Transaction/SubTransaction on exception,
    /// and verifies doc.IsModifiable == false before returning.
    /// </summary>
    [ScioTool("scio_execute_python", "unsafe_code", "Execute an authorized IronPython script inside the active Autodesk Revit session. Wraps execution in a crash-safe TransactionGroup (auto-rollback on exception or dry_run), exposes `with scio_tx('name'):`, returns stdout + `result`/`__output__`, and formats full Python line/traceback on error.", ReadOnly = false)]
    public sealed class ExecutePythonCommand : IRevitCommand
    {
        private ScriptEngine? _engine;

        private const string HelperPrelude = @"
class _ScioTx(object):
    def __init__(self, name='Sutra Python Tx'):
        self._name = name
        self._t = None
    def __enter__(self):
        self._t = __scio_tx_factory__(self._name)
        self._t.Start()
        return self._t
    def __exit__(self, exc_type, exc_val, exc_tb):
        try:
            if self._t is not None and self._t.HasStarted() and not self._t.HasEnded():
                if exc_type is None:
                    self._t.Commit()
                else:
                    self._t.RollBack()
        finally:
            if self._t is not None:
                self._t.Dispose()
                self._t = None
        return False

def scio_tx(name='Sutra Python Tx'):
    return _ScioTx(name)
";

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
            bool noDocument = request.Arguments.Value<bool?>("no_document") ?? input.NoDocument;
            Document? doc = noDocument
                ? context.ActiveDocument
                : context.RequireActiveDocument(input.TargetDocument ?? request.TargetDocument);

            var trackedTransactions = new List<Transaction>();
            var revitWarnings = new List<string>();
            var revitErrors = new List<string>();
            var txCaptures = new List<(List<string> Warnings, List<string> Errors)>();
            ScriptScope? scope = null;

            try
            {
                _engine ??= CreateEngine();
                scope = _engine.CreateScope();
                scope.SetVariable("__revit__", context.UiApplication);
                scope.SetVariable("uiapp", context.UiApplication);
                scope.SetVariable("uidoc", noDocument ? null : context.ActiveUiDocument);
                scope.SetVariable("doc", noDocument ? null : doc);
                scope.SetVariable("__no_document__", noDocument);
                scope.SetVariable("__args__", input.Args?.ToString(Formatting.None) ?? "{}");
                scope.SetVariable("__dry_run__", dryRun);
                scope.SetVariable("__script_path__", resolvedPath ?? string.Empty);
                scope.SetVariable("__output__", (object?)null);
                scope.SetVariable("result", (object?)null);
                scope.SetVariable("__scio_tx_factory__", new Func<string, Transaction>(txName =>
                {
                    if (noDocument || doc == null)
                        throw new InvalidOperationException("Revit transactions are disabled when no_document=true or no active document is open.");
                    var t = new Transaction(doc, string.IsNullOrWhiteSpace(txName) ? "Sutra Python Tx" : txName);
                    txCaptures.Add(TransactionPipeline.AttachFailureCapture(t));
                    trackedTransactions.Add(t);
                    return t;
                }));

                // Install `with scio_tx('name'):` helper in scope
                _engine.CreateScriptSourceFromString(HelperPrelude).Execute(scope);

                using (var stdout = new MemoryStream())
                using (var stderr = new MemoryStream())
                {
                    int elementsBefore = 0;
                    int elementsAfter = 0;
                    int elementsCreated = 0;
                    bool rolledBack = false;
                    int leakedTxClosed = 0;

                    try
                    {
                        _engine.Runtime.IO.SetOutput(stdout, Encoding.UTF8);
                        _engine.Runtime.IO.SetErrorOutput(stderr, Encoding.UTF8);

                        var source = _engine.CreateScriptSourceFromString(
                            code!,
                            string.IsNullOrWhiteSpace(resolvedPath) ? "inline.py" : resolvedPath,
                            Microsoft.Scripting.SourceCodeKind.File);

                        // T21: Always wrap script execution in a TransactionGroup so any failure or dry_run rolls back cleanly.
                        if (noDocument || doc == null || doc.IsReadOnly)
                        {
                            try
                            {
                                source.Execute(scope);
                            }
                            finally
                            {
                                leakedTxClosed = CleanupLeakedTransactions(trackedTransactions, scope);
                            }
                        }
                        else
                        {
                            using (var tg = new TransactionGroup(doc, dryRun ? "Sutra Python Dry-Run" : "Sutra Python"))
                            {
                                tg.Start();
                                bool succeeded = false;
                                try
                                {
                                    if (dryRun) elementsBefore = CountDocumentElements(doc);
                                    source.Execute(scope);
                                    if (dryRun)
                                    {
                                        elementsAfter = CountDocumentElements(doc);
                                        elementsCreated = Math.Max(0, elementsAfter - elementsBefore);
                                    }
                                    succeeded = true;
                                }
                                finally
                                {
                                    // T21: Close any leaked Transaction / SubTransaction on the API thread BEFORE touching TransactionGroup
                                    leakedTxClosed = CleanupLeakedTransactions(trackedTransactions, scope);

                                    if (tg.HasStarted())
                                    {
                                        if (!succeeded || dryRun || doc.IsModifiable)
                                        {
                                            try { tg.RollBack(); rolledBack = true; } catch { }
                                        }
                                        else
                                        {
                                            try { tg.Assimilate(); } catch { try { tg.RollBack(); rolledBack = true; } catch { } }
                                        }
                                    }
                                }
                            }
                        }

                        if (doc != null && doc.IsModifiable)
                        {
                            return ToolResponse.Failure(
                                request.RequestId,
                                "open_transaction_leak",
                                "Script exited while a Revit Transaction was still open (doc.IsModifiable=true). Use `with scio_tx('name'):` to guarantee safe rollback.");
                        }

                        string outText = Encoding.UTF8.GetString(stdout.ToArray());
                        string errText = Encoding.UTF8.GetString(stderr.ToArray());

                        // T22: Return `__output__` or `result` serialized cleanly to JSON
                        object? rawOutput = scope.ContainsVariable("__output__") ? scope.GetVariable("__output__") : null;
                        if (rawOutput == null && scope.ContainsVariable("result"))
                            rawOutput = scope.GetVariable("result");
                        JToken? structuredOutput = ToJsonToken(rawOutput);

                        var data = new JObject
                        {
                            ["doc_title"] = doc?.Title ?? string.Empty,
                            ["no_document"] = noDocument,
                            ["script_path"] = resolvedPath ?? "inline",
                            ["script_sha256"] = scriptSha256,
                            ["dry_run"] = dryRun,
                            ["doc_is_modifiable"] = doc != null && doc.IsModifiable,
                            ["stdout"] = outText,
                            ["stderr"] = errText,
                            ["output"] = structuredOutput
                        };

                        foreach (var cap in txCaptures)
                        {
                            revitWarnings.AddRange(cap.Warnings);
                            revitErrors.AddRange(cap.Errors);
                        }

                        if (leakedTxClosed > 0)
                            data["leaked_transactions_rolled_back"] = leakedTxClosed;
                        if (revitWarnings.Count > 0)
                            data["revit_warnings"] = new JArray(revitWarnings);
                        if (revitErrors.Count > 0)
                            data["revit_errors"] = new JArray(revitErrors);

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
                // Safety net: ensure no leaked transactions survive even on unexpected outer exceptions
                int cleaned = CleanupLeakedTransactions(trackedTransactions, scope);
                string formatted = ex.Message;
                try
                {
                    if (_engine != null)
                        formatted = _engine.GetService<ExceptionOperations>().FormatException(ex);
                }
                catch { }

                foreach (var cap in txCaptures)
                {
                    revitWarnings.AddRange(cap.Warnings);
                    revitErrors.AddRange(cap.Errors);
                }

                var errDetails = new JObject
                {
                    ["exception_type"] = ex.GetType().FullName,
                    ["python_traceback"] = formatted,
                    ["doc_is_modifiable"] = doc != null && doc.IsModifiable,
                    ["leaked_transactions_rolled_back"] = cleaned,
                    ["inner_error"] = ex.InnerException?.Message
                };
                if (revitWarnings.Count > 0) errDetails["revit_warnings"] = new JArray(revitWarnings);
                if (revitErrors.Count > 0) errDetails["revit_errors"] = new JArray(revitErrors);

                return ToolResponse.Failure(
                    request.RequestId,
                    "python_execution_error",
                    $"{ex.GetType().Name}: {ex.Message}",
                    details: errDetails);
            }
        }

        private static int CleanupLeakedTransactions(List<Transaction> tracked, ScriptScope? scope)
        {
            int cleaned = 0;
            var seen = new HashSet<object>();

            void TryCloseObj(object? obj)
            {
                if (obj == null || !seen.Add(obj)) return;
                if (obj is SubTransaction st)
                {
                    try
                    {
                        if (st.HasStarted() && !st.HasEnded()) { st.RollBack(); cleaned++; }
                        st.Dispose();
                    }
                    catch { }
                }
                else if (obj is Transaction t)
                {
                    try
                    {
                        if (t.HasStarted() && !t.HasEnded()) { t.RollBack(); cleaned++; }
                        t.Dispose();
                    }
                    catch { }
                }
            }

            // Close SubTransactions before outer Transactions
            if (scope != null)
            {
                foreach (string name in scope.GetVariableNames())
                {
                    try
                    {
                        object? val = scope.GetVariable(name);
                        if (val is SubTransaction) TryCloseObj(val);
                    }
                    catch { }
                }
                foreach (string name in scope.GetVariableNames())
                {
                    try
                    {
                        object? val = scope.GetVariable(name);
                        if (val is Transaction) TryCloseObj(val);
                    }
                    catch { }
                }
            }

            for (int i = tracked.Count - 1; i >= 0; i--)
                TryCloseObj(tracked[i]);

            return cleaned;
        }

        private static JToken? ToJsonToken(object? val, int depth = 0)
        {
            if (val == null) return null;
            if (depth > 8) return val.ToString();
            if (val is JToken jt) return jt;
            if (val is string s) return new JValue(s);
            if (val is bool b) return new JValue(b);
            if (val is int or long or short or byte or sbyte or uint or ulong) return new JValue(Convert.ToInt64(val));
            if (val is double or float or decimal) return new JValue(Convert.ToDouble(val));

            if (val is IDictionary dict)
            {
                var jo = new JObject();
                foreach (DictionaryEntry de in dict)
                {
                    string key = de.Key?.ToString() ?? string.Empty;
                    jo[key] = ToJsonToken(de.Value, depth + 1) ?? JValue.CreateNull();
                }
                return jo;
            }

            if (val is IEnumerable seq)
            {
                var ja = new JArray();
                foreach (var item in seq)
                    ja.Add(ToJsonToken(item, depth + 1) ?? JValue.CreateNull());
                return ja;
            }

            try { return JToken.FromObject(val); }
            catch { return new JValue(val.ToString()); }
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
