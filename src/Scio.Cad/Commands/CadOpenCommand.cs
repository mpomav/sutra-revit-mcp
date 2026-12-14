using System;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Newtonsoft.Json.Linq;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// Manages open DWG documents in the active AutoCAD / Civil 3D session:
    /// list open tabs, open a DWG file (default read_only=true), activate an open tab,
    /// or close a drawing (default discard unsaved changes unless save=true).
    /// </summary>
    internal static class CadOpenCommand
    {
        public static JObject Execute(JObject args)
        {
            DocumentCollection dm = Application.DocumentManager;
            if (dm == null)
                throw new InvalidOperationException("AutoCAD DocumentManager is not available.");

            string action = ((string)args["action"] ?? string.Empty).Trim().ToLowerInvariant();
            string dwgPath = ((string)(args["path"] ?? args["dwg_path"]) ?? string.Empty).Trim();
            string docName = ((string)(args["title"] ?? args["document_name"] ?? args["document"]) ?? string.Empty).Trim();
            bool readOnly = (bool?)args["read_only"] ?? true;
            bool activate = (bool?)args["activate"] ?? true;
            bool saveOnClose = (bool?)args["save"] ?? false;

            if (string.IsNullOrEmpty(action))
                action = string.IsNullOrEmpty(dwgPath) ? "list" : "open";

            switch (action)
            {
                case "list":
                    return BuildResponse("list", dm, null, "Listed open AutoCAD documents.");

                case "open":
                {
                    if (string.IsNullOrWhiteSpace(dwgPath))
                        throw new ArgumentException("Provide 'path' (or 'dwg_path') to open a DWG file.");

                    string fullPath = Path.GetFullPath(dwgPath);
                    if (!File.Exists(fullPath))
                        throw new FileNotFoundException("DWG file not found: " + fullPath, fullPath);

                    Document existing = FindOpenDocument(dm, fullPath, Path.GetFileName(fullPath));
                    if (existing != null)
                    {
                        if (activate) dm.MdiActiveDocument = existing;
                        return BuildResponse("open", dm, existing, "Drawing was already open" + (activate ? "; activated '" : ": '") + Path.GetFileName(existing.Name) + "'.", alreadyOpen: true);
                    }

                    Document prevActive = dm.MdiActiveDocument;
                    Document opened = DocumentCollectionExtension.Open(dm, fullPath, readOnly);
                    if (opened != null)
                    {
                        if (activate) dm.MdiActiveDocument = opened;
                        else if (prevActive != null) dm.MdiActiveDocument = prevActive;
                    }

                    return BuildResponse("open", dm, opened, "Opened '" + Path.GetFileName(fullPath) + "'" + (readOnly ? " (read-only)." : "."));
                }

                case "activate":
                {
                    string query = !string.IsNullOrWhiteSpace(dwgPath) ? dwgPath : docName;
                    if (string.IsNullOrWhiteSpace(query))
                        throw new ArgumentException("Provide 'dwg_path' or 'document_name' to activate an open drawing.");

                    Document target = FindOpenDocument(dm, query, query);
                    if (target == null)
                        throw new InvalidOperationException("No open drawing matched '" + query + "'.");

                    dm.MdiActiveDocument = target;
                    return BuildResponse("activate", dm, target, "Activated '" + Path.GetFileName(target.Name) + "'.");
                }

                case "close":
                {
                    string query = !string.IsNullOrWhiteSpace(dwgPath) ? dwgPath : docName;
                    Document target = string.IsNullOrWhiteSpace(query)
                        ? dm.MdiActiveDocument
                        : FindOpenDocument(dm, query, query);

                    if (target == null)
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(query)
                            ? "No active drawing to close."
                            : "No open drawing matched '" + query + "'.");

                    string closedName = Path.GetFileName(target.Name ?? string.Empty);
                    string closedPath = target.Name ?? string.Empty;

                    if (saveOnClose)
                        DocumentExtension.CloseAndSave(target, closedPath);
                    else
                        DocumentExtension.CloseAndDiscard(target);

                    var resp = BuildResponse("close", dm, null, "Closed '" + closedName + "'" + (saveOnClose ? " (saved)." : " (discarded unsaved changes)."));
                    resp["closed_document"] = closedName;
                    resp["closed_path"] = closedPath;
                    resp["saved"] = saveOnClose;
                    return resp;
                }

                default:
                    throw new ArgumentException("Unsupported action '" + action + "'. Expected: list, open, activate, close.");
            }
        }

        private static Document FindOpenDocument(DocumentCollection dm, string pathQuery, string nameQuery)
        {
            string fullTarget = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(pathQuery) && (pathQuery.Contains("\\") || pathQuery.Contains("/")))
                    fullTarget = Path.GetFullPath(pathQuery);
            }
            catch { }

            Document partialMatch = null;
            foreach (Document d in dm)
            {
                if (d == null) continue;
                string dPath = d.Name ?? string.Empty;
                string dFile = Path.GetFileName(dPath);

                if (fullTarget != null && string.Equals(dPath, fullTarget, StringComparison.OrdinalIgnoreCase))
                    return d;
                if (!string.IsNullOrWhiteSpace(nameQuery) && string.Equals(dFile, nameQuery, StringComparison.OrdinalIgnoreCase))
                    return d;
                if (partialMatch == null && !string.IsNullOrWhiteSpace(nameQuery) &&
                    dFile.IndexOf(nameQuery, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    partialMatch = d;
                }
            }
            return partialMatch;
        }

        private static JObject BuildResponse(string action, DocumentCollection dm, Document targetDoc, string message, bool alreadyOpen = false)
        {
            Document active = dm.MdiActiveDocument;
            var openDocs = new JArray();
            foreach (Document d in dm)
            {
                if (d == null) continue;
                openDocs.Add(new JObject
                {
                    ["name"] = Path.GetFileName(d.Name ?? string.Empty),
                    ["path"] = d.Name ?? string.Empty,
                    ["is_active"] = ReferenceEquals(d, active),
                    ["is_read_only"] = d.IsReadOnly
                });
            }

            var resp = new JObject
            {
                ["action"] = action,
                ["message"] = message,
                ["open_count"] = openDocs.Count,
                ["active_document"] = active != null ? Path.GetFileName(active.Name ?? string.Empty) : string.Empty,
                ["active_path"] = active != null ? (active.Name ?? string.Empty) : string.Empty,
                ["documents"] = openDocs
            };
            if (alreadyOpen)
                resp["already_open"] = true;
            if (targetDoc != null)
            {
                resp["document"] = Path.GetFileName(targetDoc.Name ?? string.Empty);
                resp["path"] = targetDoc.Name ?? string.Empty;
                resp["is_read_only"] = targetDoc.IsReadOnly;
            }
            return resp;
        }
    }
}
