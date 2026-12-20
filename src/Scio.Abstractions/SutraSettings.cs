using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Scio.Abstractions
{
    /// <summary>
    /// Shared, atomic reader/writer for %USERPROFILE%\.scio\v4\settings.json across
    /// Scio.Server, Scio.Revit.Host, and Scio.Revit.Python.
    /// Reads live on demand so owner approvals take effect immediately without restart.
    /// </summary>
    public static class SutraSettings
    {
        private static readonly object SyncLock = new object();

        /// <summary>Optional override for unit tests.</summary>
        public static string? SettingsPathOverride { get; set; }

        public static string SettingsPath =>
            !string.IsNullOrWhiteSpace(SettingsPathOverride)
                ? SettingsPathOverride!
                : Path.Combine(ScioRuntimePaths.DataRoot, "settings.json");

        public static JObject ReadSettingsObject()
        {
            try
            {
                string path = SettingsPath;
                if (!File.Exists(path)) return new JObject();
                string raw = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw)) return new JObject();
                return JObject.Parse(raw);
            }
            catch
            {
                return new JObject();
            }
        }

        public static bool IsPythonAuthorized()
        {
            var obj = ReadSettingsObject();
            if (obj["allow_execute_python"]?.Type == JTokenType.Boolean)
                return (bool)obj["allow_execute_python"]!;
            if (obj["python_authorized"]?.Type == JTokenType.Boolean)
                return (bool)obj["python_authorized"]!;
            string? profile = obj.Value<string>("permission_profile");
            return string.Equals(profile, PermissionProfile.UnsafeCode.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        public static PermissionProfile? ReadPersistedPermissionProfile()
        {
            var obj = ReadSettingsObject();
            string? raw = obj.Value<string>("permission_profile");
            if (!string.IsNullOrWhiteSpace(raw) &&
                Enum.TryParse<PermissionProfile>(raw!.Trim(), ignoreCase: true, out var parsed))
            {
                return parsed;
            }
            if (obj["allow_execute_python"]?.Type == JTokenType.Boolean && (bool)obj["allow_execute_python"]!)
                return PermissionProfile.UnsafeCode;
            if (obj["python_authorized"]?.Type == JTokenType.Boolean && (bool)obj["python_authorized"]!)
                return PermissionProfile.UnsafeCode;
            return null;
        }

        public static void PersistPermissionProfile(PermissionProfile profile)
        {
            lock (SyncLock)
            {
                string path = SettingsPath;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var obj = ReadSettingsObject();
                bool allowPython = profile == PermissionProfile.UnsafeCode;
                obj["permission_profile"] = profile.ToString();
                obj["allow_execute_python"] = allowPython;
                obj["python_authorized"] = allowPython;
                obj["permission_updated_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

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

                // Mark any pending access request as approved when enabling UnsafeCode
                if (allowPython && string.IsNullOrWhiteSpace(SettingsPathOverride))
                {
                    try
                    {
                        string reqPath = Path.Combine(ScioRuntimePaths.DataRoot, "python-access-request.json");
                        if (File.Exists(reqPath))
                        {
                            var reqObj = JObject.Parse(File.ReadAllText(reqPath, Encoding.UTF8));
                            reqObj["status"] = "approved";
                            reqObj["approved_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                            File.WriteAllText(reqPath, reqObj.ToString(Formatting.Indented), new UTF8Encoding(false));
                        }
                    }
                    catch { }
                }
            }
        }

        public static List<string> ReadAllowedScriptRoots()
        {
            var roots = new List<string>();
            var obj = ReadSettingsObject();
            if (obj["allowed_script_roots"] is JArray arr)
            {
                foreach (var item in arr)
                {
                    string s = (item?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(s))
                        roots.Add(s);
                }
            }
            return roots;
        }

        /// <summary>
        /// Validates that a local .py script path is safe and resides under one of the configured
        /// allowed_script_roots in settings.json.
        /// </summary>
        public static bool ValidateAllowedScriptPath(string? scriptPath, out string? fullPath, out string? error)
        {
            fullPath = null;
            error = null;

            if (string.IsNullOrWhiteSpace(scriptPath))
            {
                error = "Script path must not be empty.";
                return false;
            }

            string? basicProblem = ScioRuntimePaths.ValidateLocalOutputPath(scriptPath, "code_path");
            if (basicProblem != null)
            {
                error = basicProblem;
                return false;
            }

            if (!scriptPath!.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
            {
                error = "Script path must point to a local .py file.";
                return false;
            }

            try
            {
                fullPath = Path.GetFullPath(scriptPath);
            }
            catch (Exception ex)
            {
                error = $"Invalid script path '{scriptPath}': {ex.Message}";
                return false;
            }

            var roots = ReadAllowedScriptRoots();
            if (roots.Count == 0)
            {
                error = $"Script '{fullPath}' rejected: 'allowed_script_roots' is not configured in {SettingsPath}. " +
                        "Add the approved script directory to 'allowed_script_roots' in settings.json.";
                return false;
            }

            foreach (string rawRoot in roots)
            {
                try
                {
                    string normRoot = Path.GetFullPath(rawRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                      + Path.DirectorySeparatorChar;
                    if (fullPath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
            }

            error = $"Script '{fullPath}' is outside configured 'allowed_script_roots' in {SettingsPath}.";
            return false;
        }

        public static bool IsLispAuthorized()
        {
            var obj = ReadSettingsObject();
            if (obj["lisp_authorized"]?.Type == JTokenType.Boolean)
                return (bool)obj["lisp_authorized"]!;
            if (obj["allow_cad_lisp"]?.Type == JTokenType.Boolean)
                return (bool)obj["allow_cad_lisp"]!;
            return false;
        }

        public static void PersistLispAuthorization(bool authorized)
        {
            lock (SyncLock)
            {
                string path = SettingsPath;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var obj = ReadSettingsObject();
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

        public static List<string> ReadAllowedLispRoots()
        {
            var roots = new List<string>();
            var obj = ReadSettingsObject();
            if (obj["allowed_lisp_roots"] is JArray arr)
            {
                foreach (var item in arr)
                {
                    string s = (item?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(s))
                        roots.Add(s);
                }
            }
            return roots;
        }

        public static List<string> ReadAllowedLispFunctions()
        {
            var funcs = new List<string>();
            var obj = ReadSettingsObject();
            if (obj["allowed_lisp_functions"] is JArray arr)
            {
                foreach (var item in arr)
                {
                    string s = (item?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(s))
                        funcs.Add(s);
                }
            }
            return funcs;
        }

        /// <summary>
        /// Validates that a local .lsp/.fas/.vlx path is safe and resides under one of the
        /// configured allowed_lisp_roots in settings.json.
        /// </summary>
        public static bool ValidateAllowedLispPath(string? lispPath, out string? fullPath, out string? error)
        {
            fullPath = null;
            error = null;

            if (string.IsNullOrWhiteSpace(lispPath))
            {
                error = "lisp_path must not be empty.";
                return false;
            }

            string? basicProblem = ScioRuntimePaths.ValidateLocalOutputPath(lispPath, "lisp_path");
            if (basicProblem != null)
            {
                error = basicProblem;
                return false;
            }

            string ext = Path.GetExtension(lispPath!).ToLowerInvariant();
            if (ext != ".lsp" && ext != ".fas" && ext != ".vlx")
            {
                error = "lisp_path must point to a local .lsp, .fas, or .vlx file.";
                return false;
            }

            try
            {
                fullPath = Path.GetFullPath(lispPath!);
            }
            catch (Exception ex)
            {
                error = $"Invalid lisp_path '{lispPath}': {ex.Message}";
                return false;
            }

            var roots = ReadAllowedLispRoots();
            if (roots.Count == 0)
            {
                error = $"LISP file '{fullPath}' rejected: 'allowed_lisp_roots' is not configured in {SettingsPath}. " +
                        "Add the approved LISP directory to 'allowed_lisp_roots' in settings.json.";
                return false;
            }

            foreach (string rawRoot in roots)
            {
                try
                {
                    string normRoot = Path.GetFullPath(rawRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                      + Path.DirectorySeparatorChar;
                    if (fullPath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
            }

            error = $"LISP file '{fullPath}' is outside configured 'allowed_lisp_roots' in {SettingsPath}.";
            return false;
        }

        /// <summary>
        /// Validates an AutoLISP function symbol name: rejects interactive c: commands,
        /// unsafe characters, and enforces optional allowed_lisp_functions whitelist.
        /// </summary>
        public static bool ValidateLispFunctionName(string? functionName, out string normalized, out string? error)
        {
            normalized = (functionName ?? string.Empty).Trim();
            error = null;

            if (string.IsNullOrEmpty(normalized))
            {
                error = "function must be a non-empty AutoLISP function name.";
                return false;
            }

            if (normalized.StartsWith("c:", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Interactive AutoLISP command '{normalized}' (c: prefix) is not allowed. Expose a non-interactive function via (vl-acad-defun '...).";
                return false;
            }

            foreach (char ch in normalized)
            {
                bool ok = char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == ':' || ch == '/' || ch == '.' || ch == '!' || ch == '?';
                if (!ok)
                {
                    error = $"Invalid character '{ch}' in AutoLISP function name '{normalized}'. Only plain symbol names are permitted.";
                    return false;
                }
            }

            var allowed = ReadAllowedLispFunctions();
            string fn = normalized;
            if (allowed.Count > 0 && !allowed.Any(a => string.Equals(a, fn, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"AutoLISP function '{normalized}' is not in 'allowed_lisp_functions' configured in {SettingsPath}.";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Validates typed arguments for scio_cad_run_lisp: only finite numbers, strings not
        /// starting with '(' (no free LISP expressions), or lists of finite numbers.
        /// </summary>
        public static bool ValidateLispArgs(JArray? args, out string? error)
        {
            error = null;
            if (args == null) return true;

            for (int i = 0; i < args.Count; i++)
            {
                JToken item = args[i];
                if (item.Type == JTokenType.Integer || item.Type == JTokenType.Float)
                {
                    double d = item.Value<double>();
                    if (double.IsNaN(d) || double.IsInfinity(d))
                    {
                        error = $"args[{i}] must be a finite number.";
                        return false;
                    }
                }
                else if (item.Type == JTokenType.String)
                {
                    string s = item.Value<string>() ?? string.Empty;
                    if (s.StartsWith("(", StringComparison.Ordinal) || s.TrimStart().StartsWith("(", StringComparison.Ordinal))
                    {
                        error = $"args[{i}] rejected: string arguments must not start with '(' (free LISP expressions are forbidden).";
                        return false;
                    }
                }
                else if (item is JArray list)
                {
                    for (int j = 0; j < list.Count; j++)
                    {
                        JToken elem = list[j];
                        if (elem.Type != JTokenType.Integer && elem.Type != JTokenType.Float)
                        {
                            error = $"args[{i}][{j}] must be a number (nested lists only accept numbers).";
                            return false;
                        }
                        double d = elem.Value<double>();
                        if (double.IsNaN(d) || double.IsInfinity(d))
                        {
                            error = $"args[{i}][{j}] must be a finite number.";
                            return false;
                        }
                    }
                }
                else
                {
                    error = $"args[{i}] has unsupported type '{item.Type}'. Only numbers, strings, or lists of numbers are allowed.";
                    return false;
                }
            }

            return true;
        }

        private static string NormalizeTargetHostKey(string? host)
        {
            string h = (host ?? "revit").Trim().ToLowerInvariant();
            if (h == "navis" || h == "navisworks") return "navisworks";
            if (h == "autocad" || h == "civil3d" || h == "cad") return "cad";
            return "revit";
        }

        public static List<int> ReadAllowedYearsForHost(string host)
        {
            string key = NormalizeTargetHostKey(host);
            var years = new List<int>();
            var obj = ReadSettingsObject();

            void AddFromArray(JToken? tok)
            {
                if (tok is not JArray arr) return;
                foreach (var item in arr)
                {
                    if (item != null && int.TryParse(item.ToString().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) && y >= 2018 && y <= 2099)
                    {
                        if (!years.Contains(y)) years.Add(y);
                    }
                }
            }

            if (obj["targets"] is JObject targets && targets[key] is JObject hostCfg)
            {
                AddFromArray(hostCfg["allowed_years"]);
            }
            if (key == "revit")
            {
                AddFromArray(obj["allowed_revit_years"]);
            }
            return years;
        }

        public static HashSet<int> ReadDeniedPidsForHost(string host)
        {
            string key = NormalizeTargetHostKey(host);
            var pids = new HashSet<int>();
            var obj = ReadSettingsObject();

            void AddFromArray(JToken? tok)
            {
                if (tok is not JArray arr) return;
                foreach (var item in arr)
                {
                    if (item != null && int.TryParse(item.ToString().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) && pid > 0)
                    {
                        pids.Add(pid);
                    }
                }
            }

            if (obj["targets"] is JObject targets && targets[key] is JObject hostCfg)
            {
                AddFromArray(hostCfg["deny_pids"]);
            }
            AddFromArray(obj["deny_pids"]);
            return pids;
        }

        public static List<int> ReadAllowedRevitYears() => ReadAllowedYearsForHost("revit");

        public static HashSet<int> ReadDeniedPids() => ReadDeniedPidsForHost("revit");

        public static JObject ReadTargetsPolicySummary()
        {
            return new JObject
            {
                ["revit"] = new JObject
                {
                    ["allowed_years"] = new JArray(ReadAllowedYearsForHost("revit")),
                    ["deny_pids"] = new JArray(ReadDeniedPidsForHost("revit"))
                },
                ["navisworks"] = new JObject
                {
                    ["allowed_years"] = new JArray(ReadAllowedYearsForHost("navisworks")),
                    ["deny_pids"] = new JArray(ReadDeniedPidsForHost("navisworks"))
                },
                ["cad"] = new JObject
                {
                    ["allowed_years"] = new JArray(ReadAllowedYearsForHost("cad")),
                    ["deny_pids"] = new JArray(ReadDeniedPidsForHost("cad"))
                }
            };
        }

        public static void PersistTargetPolicy(string host, IEnumerable<int>? allowedYears, IEnumerable<int>? denyPids)
        {
            string key = NormalizeTargetHostKey(host);
            lock (SyncLock)
            {
                string path = SettingsPath;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var obj = ReadSettingsObject();
                if (obj["targets"] is not JObject targets)
                {
                    targets = new JObject();
                    obj["targets"] = targets;
                }
                if (targets[key] is not JObject hostCfg)
                {
                    hostCfg = new JObject();
                    targets[key] = hostCfg;
                }

                if (allowedYears != null)
                {
                    hostCfg["allowed_years"] = new JArray(allowedYears.Where(y => y >= 2018 && y <= 2099).Distinct().OrderBy(y => y));
                }
                if (denyPids != null)
                {
                    hostCfg["deny_pids"] = new JArray(denyPids.Where(p => p > 0).Distinct().OrderBy(p => p));
                }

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

        public static string? ValidateHostSessionPolicy(
            string hostKey,
            string hostDisplay,
            int year,
            int pid,
            IReadOnlyCollection<int>? overrideAllowedYears = null,
            IReadOnlyCollection<int>? overrideDeniedPids = null)
        {
            var deniedPids = overrideDeniedPids != null
                ? new HashSet<int>(overrideDeniedPids)
                : ReadDeniedPidsForHost(hostKey);
            if (pid > 0 && deniedPids.Contains(pid))
            {
                return $"{hostDisplay} {year} pid {pid} is blocked by 'deny_pids' policy.";
            }

            var allowedYears = overrideAllowedYears != null
                ? overrideAllowedYears.ToList()
                : ReadAllowedYearsForHost(hostKey);
            if (allowedYears.Count > 0 && year > 0 && !allowedYears.Contains(year))
            {
                string list = string.Join(", ", allowedYears);
                return $"{hostDisplay} {year} pid {pid} is not in allowed_years ([{list}]).";
            }

            return null;
        }



        public static string? ValidateRevitSessionPolicy(int revitYear, int pid) =>
            ValidateHostSessionPolicy("revit", "Revit", revitYear, pid);

        public static string? ValidateSessionPidPolicy(string hostDisplay, int pid)
        {
            if (pid <= 0) return null;
            string key = hostDisplay.IndexOf("Navis", StringComparison.OrdinalIgnoreCase) >= 0 ? "navisworks" : "cad";
            var deniedPids = ReadDeniedPidsForHost(key);
            if (deniedPids.Contains(pid))
            {
                return $"{hostDisplay} pid {pid} is blocked by 'deny_pids' in {SettingsPath}.";
            }
            return null;
        }

        public static string ComputeSha256Hex(string content)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(content ?? string.Empty));
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        public static string ComputeFileSha256Hex(string filePath)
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
