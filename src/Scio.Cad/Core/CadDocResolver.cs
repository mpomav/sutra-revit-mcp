using System;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Newtonsoft.Json.Linq;

namespace Scio.Cad.Core
{
    /// <summary>
    /// Resolves an AutoCAD / Civil 3D Document by optional 'document' / 'title' / 'dwg_path' argument,
    /// allowing read commands to inspect non-active open drawings without switching tabs.
    /// </summary>
    internal static class CadDocResolver
    {
        public static Document ResolveDocument(JObject args)
        {
            DocumentCollection dm = Application.DocumentManager;
            if (dm == null)
                throw new InvalidOperationException("AutoCAD DocumentManager is not available.");

            string query = ((string)(args != null ? (args["document"] ?? args["target_document"]) : null) ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(query))
            {
                Document active = dm.MdiActiveDocument;
                if (active == null)
                    throw new InvalidOperationException("No active AutoCAD / Civil 3D drawing is open.");
                return active;
            }

            Document found = FindOpenDocument(dm, query);
            if (found == null)
                throw new InvalidOperationException("No open AutoCAD drawing matched '" + query + "'.");
            return found;
        }

        public static Document FindOpenDocument(DocumentCollection dm, string query)
        {
            if (dm == null || string.IsNullOrWhiteSpace(query)) return null;

            string fullTarget = null;
            try
            {
                if (query.Contains("\\") || query.Contains("/"))
                    fullTarget = Path.GetFullPath(query);
            }
            catch { }

            Document partialMatch = null;
            foreach (Document d in dm)
            {
                if (d == null) continue;
                string dPath = d.Name ?? string.Empty;
                string dFile = Path.GetFileName(dPath);
                string dStem = Path.GetFileNameWithoutExtension(dPath);

                if (fullTarget != null && string.Equals(dPath, fullTarget, StringComparison.OrdinalIgnoreCase))
                    return d;
                if (string.Equals(dFile, query, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(dStem, query, StringComparison.OrdinalIgnoreCase))
                    return d;
                if (partialMatch == null && dFile.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    partialMatch = d;
            }
            return partialMatch;
        }

        public static JArray ListOpenDocuments()
        {
            var arr = new JArray();
            DocumentCollection dm = Application.DocumentManager;
            if (dm == null) return arr;
            Document active = dm.MdiActiveDocument;
            foreach (Document d in dm)
            {
                if (d == null) continue;
                arr.Add(new JObject
                {
                    ["title"] = Path.GetFileName(d.Name ?? string.Empty),
                    ["path"] = d.Name ?? string.Empty,
                    ["is_active"] = ReferenceEquals(d, active),
                    ["is_read_only"] = d.IsReadOnly
                });
            }
            return arr;
        }
    }
}
