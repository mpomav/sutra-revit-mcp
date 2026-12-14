using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Revit.Core;

namespace Scio.Cad.Core
{
    /// <summary>
    /// Local block library store under %USERPROFILE%\.scio\block_library\ (plus optional caller-supplied
    /// library_paths). Supports both external .dwg block files and compact parametric *.block.json recipes.
    /// </summary>
    internal static class CadBlockLibraryStore
    {
        public const string RecipeSchema = "sutra.block_recipe.v1";

        public static string LibraryRoot()
        {
            string dir = Path.Combine(ScioPaths.DataRoot(), "block_library");
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static string DwgDir()
        {
            string dir = Path.Combine(LibraryRoot(), "dwg");
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static string RecipesDir()
        {
            string dir = Path.Combine(LibraryRoot(), "recipes");
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static JArray ListLibraryEntries(
            IEnumerable<string> extraPaths,
            string query,
            string category,
            int limit)
        {
            var results = new JArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string q = (query ?? "").Trim();
            string catFilter = (category ?? "").Trim();
            int max = Math.Max(1, Math.Min(500, limit));

            // 1. Scan JSON recipes in default recipes folder and any extra paths
            foreach (string root in CollectSearchRoots(extraPaths, includeRecipes: true, includeDwg: false))
            {
                foreach (string file in EnumerateFilesSafe(root, "*.block.json", maxDepth: 3))
                {
                    if (results.Count >= max) return results;
                    try
                    {
                        JObject obj = JObject.Parse(File.ReadAllText(file, Encoding.UTF8));
                        string name = ((string)obj["name"] ?? Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(file))).Trim();
                        string cat = ((string)obj["category"] ?? GetRelativeCategory(root, file)).Trim();
                        string desc = ((string)obj["description"] ?? "").Trim();
                        var tags = obj["tags"] as JArray ?? new JArray();

                        if (!MatchesFilters(name, cat, desc, tags, q, catFilter)) continue;
                        string key = "recipe:" + name;
                        if (!seen.Add(key)) continue;

                        results.Add(new JObject
                        {
                            ["name"] = name,
                            ["kind"] = "recipe",
                            ["category"] = cat,
                            ["description"] = desc,
                            ["tags"] = tags,
                            ["path"] = file
                        });
                    }
                    catch
                    {
                        // Skip malformed recipe files
                    }
                }
            }

            // 2. Scan DWG files in default dwg folder and extra paths
            foreach (string root in CollectSearchRoots(extraPaths, includeRecipes: false, includeDwg: true))
            {
                foreach (string file in EnumerateFilesSafe(root, "*.dwg", maxDepth: 3))
                {
                    if (results.Count >= max) return results;
                    string name = Path.GetFileNameWithoutExtension(file);
                    string cat = GetRelativeCategory(root, file);
                    if (!MatchesFilters(name, cat, "", null, q, catFilter)) continue;

                    string key = "dwg:" + file;
                    if (!seen.Add(key)) continue;

                    results.Add(new JObject
                    {
                        ["name"] = name,
                        ["kind"] = "dwg",
                        ["category"] = cat,
                        ["path"] = file
                    });
                }
            }

            return results;
        }

        public static JObject FindBlockRecipe(string blockName, IEnumerable<string> extraPaths)
        {
            if (string.IsNullOrWhiteSpace(blockName)) return null;
            string clean = blockName.Trim();
            string sanitized = SanitizeFileName(clean);

            foreach (string root in CollectSearchRoots(extraPaths, includeRecipes: true, includeDwg: false))
            {
                string direct = Path.Combine(root, sanitized + ".block.json");
                if (File.Exists(direct))
                {
                    try { return JObject.Parse(File.ReadAllText(direct, Encoding.UTF8)); } catch { }
                }

                foreach (string file in EnumerateFilesSafe(root, "*.block.json", maxDepth: 3))
                {
                    try
                    {
                        JObject obj = JObject.Parse(File.ReadAllText(file, Encoding.UTF8));
                        string name = ((string)obj["name"] ?? Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(file))).Trim();
                        if (string.Equals(name, clean, StringComparison.OrdinalIgnoreCase))
                            return obj;
                    }
                    catch { }
                }
            }
            return null;
        }

        public static string FindBlockDwg(string blockName, IEnumerable<string> extraPaths)
        {
            if (string.IsNullOrWhiteSpace(blockName)) return null;
            string clean = blockName.Trim();
            if (File.Exists(clean) && clean.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
                return clean;

            foreach (string root in CollectSearchRoots(extraPaths, includeRecipes: false, includeDwg: true))
            {
                string direct = Path.Combine(root, clean + ".dwg");
                if (File.Exists(direct)) return direct;

                foreach (string file in EnumerateFilesSafe(root, "*.dwg", maxDepth: 3))
                {
                    string stem = Path.GetFileNameWithoutExtension(file);
                    if (string.Equals(stem, clean, StringComparison.OrdinalIgnoreCase))
                        return file;
                }
            }
            return null;
        }

        public static string SaveRecipe(string blockName, JObject recipeObj)
        {
            if (string.IsNullOrWhiteSpace(blockName))
                throw new ArgumentException("block_name is required to save a block recipe.");

            var copy = (JObject)recipeObj.DeepClone();
            copy["schema"] = RecipeSchema;
            copy["name"] = blockName.Trim();

            string dest = Path.Combine(RecipesDir(), SanitizeFileName(blockName.Trim()) + ".block.json");
            File.WriteAllText(dest, copy.ToString(Formatting.Indented), new UTF8Encoding(false));
            return dest;
        }

        private static List<string> CollectSearchRoots(IEnumerable<string> extraPaths, bool includeRecipes, bool includeDwg)
        {
            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddIfExists(string p)
            {
                if (string.IsNullOrWhiteSpace(p)) return;
                string full;
                try { full = Path.GetFullPath(p.Trim()); } catch { return; }
                if (Directory.Exists(full) && seen.Add(full)) roots.Add(full);
            }

            if (includeRecipes) AddIfExists(RecipesDir());
            if (includeDwg) AddIfExists(DwgDir());

            if (extraPaths != null)
            {
                foreach (string ep in extraPaths) AddIfExists(ep);
            }
            return roots;
        }

        private static IEnumerable<string> EnumerateFilesSafe(string root, string pattern, int maxDepth)
        {
            var stack = new Stack<KeyValuePair<string, int>>();
            stack.Push(new KeyValuePair<string, int>(root, 0));

            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                string dir = cur.Key;
                int depth = cur.Value;

                string[] files = null;
                try { files = Directory.GetFiles(dir, pattern); } catch { }
                if (files != null)
                {
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    foreach (string f in files) yield return f;
                }

                if (depth < maxDepth)
                {
                    string[] subdirs = null;
                    try { subdirs = Directory.GetDirectories(dir); } catch { }
                    if (subdirs != null)
                    {
                        for (int i = subdirs.Length - 1; i >= 0; i--)
                            stack.Push(new KeyValuePair<string, int>(subdirs[i], depth + 1));
                    }
                }
            }
        }

        private static string GetRelativeCategory(string root, string file)
        {
            try
            {
                string dir = Path.GetDirectoryName(file) ?? "";
                if (string.Equals(dir.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    return "general";
                if (dir.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    return dir.Substring(root.Length).Trim('\\', '/').Replace('\\', '/');
            }
            catch { }
            return "general";
        }

        private static bool MatchesFilters(string name, string cat, string desc, JArray tags, string query, string catFilter)
        {
            if (!string.IsNullOrEmpty(catFilter) &&
                cat.IndexOf(catFilter, StringComparison.OrdinalIgnoreCase) < 0 &&
                !CadDraftingKit.WildcardMatch(cat, catFilter))
                return false;

            if (string.IsNullOrEmpty(query)) return true;

            if (name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                CadDraftingKit.WildcardMatch(name, query) ||
                cat.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                desc.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            if (tags != null)
            {
                foreach (JToken t in tags)
                {
                    string ts = t?.ToString() ?? "";
                    if (ts.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            return false;
        }

        private static string SanitizeFileName(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            string s = sb.ToString().Trim('_');
            return string.IsNullOrEmpty(s) ? "block" : s;
        }
    }
}
