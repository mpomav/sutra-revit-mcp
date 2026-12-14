using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Scio.Abstractions
{
    /// <summary>
    /// Clean-room data directory helpers for SCIO Revit MCP v4.
    /// </summary>
    public static class ScioPaths
    {
        public static string DataRoot() => ScioRuntimePaths.DataRoot;
        public static string ReportsDir() => ScioRuntimePaths.ReportsDirectory;
        public static string RunsDir() => Path.Combine(DataRoot(), "runs");
        public static string PlansDir() => Path.Combine(DataRoot(), "plans");
        public static string SalidasDir() => EnsureDir(Path.Combine(DataRoot(), "salidas"));

        public static string EnsureDir(string path)
        {
            Directory.CreateDirectory(path);
            return path;
        }

        /// <summary>
        /// Resolves an optional output file path: defaults into <see cref="SalidasDir"/> when empty
        /// or relative, while preserving explicit absolute paths.
        /// </summary>
        public static string ResolveSalidasFile(string? requestedPath, string defaultFileName)
        {
            string trimmed = (requestedPath ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
                return Path.Combine(SalidasDir(), defaultFileName);

            if (!Path.IsPathRooted(trimmed))
                return Path.Combine(SalidasDir(), trimmed);

            string? dir = Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            return trimmed;
        }
    }

    /// <summary>
    /// Bilingual (EN/ES) parser for Revit Yes/No (boolean integer) parameter values.
    /// </summary>
    public static class YesNoValueParser
    {
        public static bool TryParse(string? raw, out int value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string folded = TextFold.Fold(raw!.Trim());
            switch (folded)
            {
                case "1":
                case "true":
                case "yes":
                case "y":
                case "si":
                case "s":
                case "on":
                case "verdadero":
                    value = 1;
                    return true;
                case "0":
                case "false":
                case "no":
                case "n":
                case "off":
                case "falso":
                    value = 0;
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Clean-room diacritic-insensitive, lowercase text folder for bilingual (ES/EN) BIM search.
    /// </summary>
    public static class TextFold
    {
        public static string Fold(string? input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            string formD = input!.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(formD.Length);
            foreach (char c in formD)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                    sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }
    }
}
