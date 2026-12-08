using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// Synchronously executes an authorized non-interactive AutoLISP function (registered via
    /// vl-acad-defun) inside the active AutoCAD / Civil 3D drawing using Application.Invoke(ResultBuffer)
    /// under DocumentLock. Enforces owner authorization, allowed_lisp_roots, optional
    /// allowed_lisp_functions, typed arguments, CMDACTIVE check, and before/after file detection.
    /// </summary>
    internal static class CadRunLispCommand
    {
        private const int RtNorm = 5100;

        // Tracks (docKey|fullPath) -> sha256_lisp so each file is loaded once per document unless modified.
        private static readonly ConcurrentDictionary<string, string> LoadedByDoc =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly object SettingsWriteLock = new object();

        // Standard AutoCAD x64 accore.dll entry points used strictly to load an approved
        // .lsp/.fas/.vlx file synchronously via (load "<path>") without SendStringToExecute.
        [DllImport("accore.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "?acedEvaluateLisp@@YAHPEB_WAEAPEAUresbuf@@@Z")]
        private static extern int AcedEvaluateLisp(string lispLine, out IntPtr result);

        [DllImport("acdb25.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "acdbRelRb")]
        private static extern int AcdbRelRb25(IntPtr rb);

        [DllImport("acdb24.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "acdbRelRb")]
        private static extern int AcdbRelRb24(IntPtr rb);

        [DllImport("accore.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "acutRelRb")]
        private static extern int AcutRelRb(IntPtr rb);

        public static string V4SettingsPath()
        {
            string env = Environment.GetEnvironmentVariable("SCIO_DATA_ROOT");
            if (!string.IsNullOrWhiteSpace(env))
                return Path.Combine(env.Trim(), "settings.json");

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                home = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
            return Path.Combine(home.Trim(), ".scio", "v4", "settings.json");
        }

        public static JObject ReadV4Settings()
        {
            try
            {
                string path = V4SettingsPath();
                if (!File.Exists(path)) return new JObject();
                string raw = File.ReadAllText(path, Encoding.UTF8);
                return string.IsNullOrWhiteSpace(raw) ? new JObject() : JObject.Parse(raw);
            }
            catch
            {
                return new JObject();
            }
        }

        public static bool IsLispAuthorized()
        {
            var obj = ReadV4Settings();
            if (obj["lisp_authorized"]?.Type == JTokenType.Boolean)
                return (bool)obj["lisp_authorized"];
            if (obj["allow_cad_lisp"]?.Type == JTokenType.Boolean)
                return (bool)obj["allow_cad_lisp"];
            return false;
        }

        public static void PersistLispAuthorization(bool authorized)
        {
            lock (SettingsWriteLock)
            {
                string path = V4SettingsPath();
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var obj = ReadV4Settings();
                obj["lisp_authorized"] = authorized;
                obj["lisp_updated_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

                string tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
                File.WriteAllText(tmp, obj.ToString(Formatting.Indented), new UTF8Encoding(false));
                try
                {
                    if (File.Exists(path))
                        File.Copy(tmp, path, overwrite: true);
                    else
                        File.Move(tmp, path);
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
        }

        public static async Task<JObject> ExecuteAsync(JObject args)
        {
            // 1. Security gate (defense-in-depth inside AutoCAD host)
            if (!IsLispAuthorized())
            {
                throw new InvalidOperationException(
                    "AutoLISP execution is disabled (lisp_authorized=false). Authorize LISP in Sutra CAD status window or " + V4SettingsPath() + ".");
            }

            string rawPath = ((string)args["lisp_path"] ?? "").Trim();
            string fullPath = ValidateAllowedLispPath(rawPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("LISP file not found: " + fullPath, fullPath);

            string funcName = ValidateFunctionName((string)args["function"]);
            JArray lispArgs = args["args"] as JArray ?? new JArray();
            ValidateArgs(lispArgs);

            Document doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null)
                throw new InvalidOperationException("No active AutoCAD / Civil 3D drawing is open.");

            string activeTitle = Path.GetFileName(doc.Name);
            string targetDoc = ((string)args["target_document"] ?? "").Trim();
            if (!string.IsNullOrEmpty(targetDoc) &&
                !string.Equals(targetDoc, activeTitle, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(targetDoc, doc.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Active drawing is '" + activeTitle + "', not requested target_document '" + targetDoc + "'.");
            }

            string sha256 = ComputeFileSha256(fullPath);
            int cmdActive = ReadCmdActive();
            bool dryRun = (bool?)args["dry_run"] ?? true;

            if (dryRun)
            {
                return new JObject
                {
                    ["ok"] = true,
                    ["dry_run"] = true,
                    ["document"] = activeTitle,
                    ["document_path"] = doc.Name,
                    ["lisp_path"] = fullPath,
                    ["function"] = funcName,
                    ["args_count"] = lispArgs.Count,
                    ["cmd_active"] = cmdActive,
                    ["sha256_lisp"] = sha256,
                    ["would_execute"] = cmdActive == 0
                };
            }

            if (cmdActive != 0)
            {
                throw new InvalidOperationException(
                    "Cannot execute AutoLISP while an AutoCAD command is active (CMDACTIVE=" + cmdActive + "). Cancel or finish the active command first.");
            }

            // Snapshot DWG directory before execution to detect created files.
            string dwgDir = !string.IsNullOrWhiteSpace(doc.Name) ? Path.GetDirectoryName(doc.Name) : null;
            HashSet<string> beforeFiles = SnapshotDirectory(dwgDir);

            JToken returnValue = JValue.CreateNull();
            var sw = Stopwatch.StartNew();

            await Application.DocumentManager.ExecuteInCommandContextAsync(async _ =>
            {
                Document currentDoc = Application.DocumentManager.MdiActiveDocument;
                if (currentDoc == null)
                    throw new InvalidOperationException("No active AutoCAD / Civil 3D drawing is open.");

                int liveCmdActive = ReadCmdActive();
                if (liveCmdActive != 0)
                {
                    throw new InvalidOperationException(
                        "Cannot execute AutoLISP while an AutoCAD command is active (CMDACTIVE=" + liveCmdActive + ").");
                }

                using (currentDoc.LockDocument())
                {
                    string docKey = BuildDocLoadKey(currentDoc, fullPath);
                    bool alreadyLoaded = LoadedByDoc.TryGetValue(docKey, out string prevHash)
                                         && string.Equals(prevHash, sha256, StringComparison.OrdinalIgnoreCase)
                                         && IsSymbolDefined(currentDoc, funcName);

                    if (!alreadyLoaded)
                    {
                        LoadLispSynchronously(fullPath);
                        LoadedByDoc[docKey] = sha256;
                    }

                    using (ResultBuffer invokeArgs = BuildInvokeBuffer(funcName, lispArgs))
                    using (ResultBuffer invokeResult = Application.Invoke(invokeArgs))
                    {
                        returnValue = ConvertResultBufferToJson(invokeResult);
                    }
                }

                await Task.CompletedTask;
            }, null);

            sw.Stop();

            List<string> createdFiles = DiffCreatedFiles(dwgDir, beforeFiles);

            return new JObject
            {
                ["ok"] = true,
                ["dry_run"] = false,
                ["document"] = activeTitle,
                ["lisp_path"] = fullPath,
                ["function"] = funcName,
                ["return_value"] = returnValue ?? JValue.CreateNull(),
                ["files_created"] = new JArray(createdFiles),
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["sha256_lisp"] = sha256
            };
        }

        private static string ValidateAllowedLispPath(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                throw new ArgumentException("lisp_path must not be empty.");
            if (!Path.IsPathRooted(rawPath))
                throw new ArgumentException("lisp_path must be an absolute path: '" + rawPath + "'.");
            if (rawPath.StartsWith(@"\\", StringComparison.Ordinal))
                throw new ArgumentException("UNC network paths are not allowed for lisp_path.");

            string ext = Path.GetExtension(rawPath).ToLowerInvariant();
            if (ext != ".lsp" && ext != ".fas" && ext != ".vlx")
                throw new ArgumentException("lisp_path must point to a .lsp, .fas, or .vlx file.");

            string fullPath = Path.GetFullPath(rawPath);
            var settings = ReadV4Settings();
            var roots = new List<string>();
            if (settings["allowed_lisp_roots"] is JArray arr)
            {
                foreach (JToken t in arr)
                {
                    string s = (t?.ToString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(s)) roots.Add(s);
                }
            }

            if (roots.Count == 0)
            {
                throw new InvalidOperationException(
                    "LISP file rejected: 'allowed_lisp_roots' is not configured in " + V4SettingsPath() + ".");
            }

            foreach (string rawRoot in roots)
            {
                try
                {
                    string normRoot = Path.GetFullPath(rawRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                      + Path.DirectorySeparatorChar;
                    if (fullPath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase))
                        return fullPath;
                }
                catch { }
            }

            throw new InvalidOperationException(
                "LISP file '" + fullPath + "' is outside configured 'allowed_lisp_roots' in " + V4SettingsPath() + ".");
        }

        private static string ValidateFunctionName(string rawName)
        {
            string name = (rawName ?? "").Trim();
            if (string.IsNullOrEmpty(name))
                throw new ArgumentException("function must be a non-empty AutoLISP function name.");
            if (name.StartsWith("c:", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Interactive AutoLISP command '" + name + "' (c: prefix) is not allowed.");

            foreach (char ch in name)
            {
                bool ok = char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == ':' || ch == '/' || ch == '.' || ch == '!' || ch == '?';
                if (!ok)
                    throw new ArgumentException("Invalid character '" + ch + "' in AutoLISP function name '" + name + "'.");
            }

            var settings = ReadV4Settings();
            if (settings["allowed_lisp_functions"] is JArray arr && arr.Count > 0)
            {
                bool matched = false;
                foreach (JToken t in arr)
                {
                    string allowed = (t?.ToString() ?? "").Trim();
                    if (string.Equals(allowed, name, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                {
                    throw new InvalidOperationException(
                        "AutoLISP function '" + name + "' is not in 'allowed_lisp_functions' configured in " + V4SettingsPath() + ".");
                }
            }

            return name;
        }

        private static void ValidateArgs(JArray args)
        {
            for (int i = 0; i < args.Count; i++)
            {
                JToken item = args[i];
                if (item.Type == JTokenType.Integer || item.Type == JTokenType.Float)
                {
                    double d = item.Value<double>();
                    if (double.IsNaN(d) || double.IsInfinity(d))
                        throw new ArgumentException("args[" + i + "] must be a finite number.");
                }
                else if (item.Type == JTokenType.String)
                {
                    string s = item.Value<string>() ?? "";
                    if (s.StartsWith("(", StringComparison.Ordinal) || s.TrimStart().StartsWith("(", StringComparison.Ordinal))
                        throw new ArgumentException("args[" + i + "] rejected: string arguments must not start with '(' (free LISP expressions are forbidden).");
                }
                else if (item is JArray list)
                {
                    for (int j = 0; j < list.Count; j++)
                    {
                        JToken elem = list[j];
                        if (elem.Type != JTokenType.Integer && elem.Type != JTokenType.Float)
                            throw new ArgumentException("args[" + i + "][" + j + "] must be a number.");
                        double d = elem.Value<double>();
                        if (double.IsNaN(d) || double.IsInfinity(d))
                            throw new ArgumentException("args[" + i + "][" + j + "] must be a finite number.");
                    }
                }
                else
                {
                    throw new ArgumentException("args[" + i + "] has unsupported type '" + item.Type + "'.");
                }
            }
        }

        private static int ReadCmdActive()
        {
            try
            {
                object val = Application.GetSystemVariable("CMDACTIVE");
                return val != null ? Convert.ToInt32(val, CultureInfo.InvariantCulture) : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static string BuildDocLoadKey(Document doc, string fullPath)
        {
            string docId = doc.Database != null
                ? doc.Database.GetHashCode().ToString(CultureInfo.InvariantCulture) + "|" + doc.Name
                : (doc.Name ?? "");
            return docId + "||" + fullPath;
        }

        private static bool IsSymbolDefined(Document doc, string funcName)
        {
            try
            {
                object sym = doc.GetLispSymbol(funcName);
                return sym != null;
            }
            catch
            {
                return false;
            }
        }

        private static void LoadLispSynchronously(string fullPath)
        {
            if (fullPath.IndexOf('"') >= 0)
                throw new ArgumentException("lisp_path must not contain quote characters.");

            string escaped = fullPath.Replace("\\", "/");
            string loadExpr = "(load \"" + escaped + "\")";

            IntPtr resultPtr = IntPtr.Zero;
            int rc;
            try
            {
                rc = AcedEvaluateLisp(loadExpr, out resultPtr);
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new InvalidOperationException("Failed to invoke AutoCAD LISP loader (acedEvaluateLisp): " + ex.Message, ex);
            }
            finally
            {
                if (resultPtr != IntPtr.Zero)
                    SafeReleaseResbuf(resultPtr);
            }

            if (rc != RtNorm)
            {
                throw new InvalidOperationException(
                    "AutoCAD failed to load LISP file '" + fullPath + "' (acedEvaluateLisp returned " + rc + ").");
            }
        }

        private static void SafeReleaseResbuf(IntPtr ptr)
        {
            try { AcutRelRb(ptr); return; } catch { }
            try { AcdbRelRb25(ptr); return; } catch { }
            try { AcdbRelRb24(ptr); } catch { }
        }

        private static ResultBuffer BuildInvokeBuffer(string funcName, JArray args)
        {
            var rb = new ResultBuffer();
            rb.Add(new TypedValue((int)LispDataType.Text, funcName));

            foreach (JToken item in args)
            {
                if (item.Type == JTokenType.Integer || item.Type == JTokenType.Float)
                {
                    rb.Add(new TypedValue((int)LispDataType.Double, item.Value<double>()));
                }
                else if (item.Type == JTokenType.String)
                {
                    rb.Add(new TypedValue((int)LispDataType.Text, item.Value<string>() ?? ""));
                }
                else if (item is JArray list)
                {
                    rb.Add(new TypedValue((int)LispDataType.ListBegin, 0));
                    foreach (JToken elem in list)
                    {
                        rb.Add(new TypedValue((int)LispDataType.Double, elem.Value<double>()));
                    }
                    rb.Add(new TypedValue((int)LispDataType.ListEnd, 0));
                }
            }

            return rb;
        }

        internal static JToken ConvertResultBufferToJson(ResultBuffer rb)
        {
            if (rb == null) return JValue.CreateNull();
            TypedValue[] values = rb.AsArray();
            if (values == null || values.Length == 0) return JValue.CreateNull();

            int idx = 0;
            JToken first = ReadNextValue(values, ref idx);
            if (idx >= values.Length)
                return first;

            var multi = new JArray { first };
            while (idx < values.Length)
                multi.Add(ReadNextValue(values, ref idx));
            return multi;
        }

        private static JToken ReadNextValue(TypedValue[] values, ref int idx)
        {
            if (idx >= values.Length) return JValue.CreateNull();
            TypedValue tv = values[idx++];
            int tc = tv.TypeCode;

            if (tc == (int)LispDataType.ListBegin)
            {
                var arr = new JArray();
                while (idx < values.Length)
                {
                    int nextTc = values[idx].TypeCode;
                    if (nextTc == (int)LispDataType.ListEnd)
                    {
                        idx++;
                        break;
                    }
                    if (nextTc == (int)LispDataType.DottedPair)
                    {
                        idx++;
                        if (idx < values.Length)
                            arr.Add(ReadNextValue(values, ref idx));
                        break;
                    }
                    arr.Add(ReadNextValue(values, ref idx));
                }
                return arr;
            }

            if (tc == (int)LispDataType.Nil || tc == (int)LispDataType.Void || tc == (int)LispDataType.None)
                return JValue.CreateNull();
            if (tc == (int)LispDataType.T_atom)
                return new JValue(true);
            if (tc == (int)LispDataType.Text)
                return new JValue(tv.Value?.ToString() ?? "");
            if (tc == (int)LispDataType.Double || tc == (int)LispDataType.Angle || tc == (int)LispDataType.Orientation)
                return new JValue(Convert.ToDouble(tv.Value, CultureInfo.InvariantCulture));
            if (tc == (int)LispDataType.Int16)
                return new JValue(Convert.ToInt32(tv.Value, CultureInfo.InvariantCulture));
            if (tc == (int)LispDataType.Int32)
                return new JValue(Convert.ToInt64(tv.Value, CultureInfo.InvariantCulture));
            if (tc == (int)LispDataType.Point2d && tv.Value is Point2d p2)
                return new JArray(p2.X, p2.Y);
            if (tc == (int)LispDataType.Point3d && tv.Value is Point3d p3)
                return new JArray(p3.X, p3.Y, p3.Z);
            if (tc == (int)LispDataType.ObjectId && tv.Value is ObjectId oid)
                return new JValue(oid.Handle.ToString());

            return tv.Value != null ? JToken.FromObject(tv.Value) : JValue.CreateNull();
        }

        private static HashSet<string> SnapshotDirectory(string dir)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return set;
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                    set.Add(Path.GetFullPath(f));
            }
            catch { }
            return set;
        }

        private static List<string> DiffCreatedFiles(string dir, HashSet<string> before)
        {
            var created = new List<string>();
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return created;
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    string full = Path.GetFullPath(f);
                    if (!before.Contains(full))
                        created.Add(full);
                }
                created.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch { }
            return created;
        }

        private static string ComputeFileSha256(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(filePath))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }
    }
}
