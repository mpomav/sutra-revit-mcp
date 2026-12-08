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
    }
}
