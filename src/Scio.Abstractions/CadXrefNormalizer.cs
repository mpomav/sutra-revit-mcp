using System;
using System.Text.RegularExpressions;

namespace Scio.Abstractions
{
    /// <summary>
    /// T39: Normalizes AutoCAD bound/attached XREF prefixes from layer and block names
    /// (e.g. "XREF-IEG 0611$0$E-POWR-EQPM" -> "E-POWR-EQPM", "XREF-ARQ|A-WALL" -> "A-WALL")
    /// so cross-version CAD diffs do not report renamed XREFs as mass delete+add churn.
    /// </summary>
    public static class CadXrefNormalizer
    {
        private static readonly Regex XrefPrefixRegex = new Regex(
            @"^(?:[^$|]+\$\d+\$|[^|]+\|)+",
            RegexOptions.Compiled);

        public static string StripXrefPrefix(string? name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            string stripped = XrefPrefixRegex.Replace(name!, string.Empty);
            return string.IsNullOrEmpty(stripped) ? name! : stripped;
        }
    }
}
