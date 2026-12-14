using System;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;

namespace Scio.Cad.Core
{
    /// <summary>
    /// Unified read-only scope for AutoCAD / Civil 3D read commands.
    /// - When 'path' is provided in args: opens the DWG in an isolated side Database
    ///   (new Database(false, true) + ReadDwgFile(OpenForReadAndAllShare) + CloseInput(true)
    ///   + StartOpenCloseTransaction), never touching MdiActiveDocument or locking UI.
    /// - When 'path' is omitted: resolves an open Document (active or via 'document' title)
    ///   with LockDocument + StartTransaction.
    /// </summary>
    internal sealed class CadSideDbScope : IDisposable
    {
        public bool IsSideDatabase { get; private set; }
        public Document ActiveDocument { get; private set; }
        public Database Database { get; private set; }
        public Transaction Transaction { get; private set; }
        public string DrawingPath { get; private set; }
        public string DrawingName { get; private set; }
        public bool IsReadOnly { get; private set; }

        private DocumentLock _docLock;
        private bool _ownsDatabase;

        private CadSideDbScope() { }

        public static CadSideDbScope Open(JObject args)
        {
            string pathArg = ((string)(args != null ? args["path"] : null) ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(pathArg))
                return OpenSideFile(pathArg);

            Document doc = CadDocResolver.ResolveDocument(args);
            var scope = new CadSideDbScope
            {
                IsSideDatabase = false,
                ActiveDocument = doc,
                Database = doc.Database,
                DrawingPath = doc.Name ?? string.Empty,
                DrawingName = Path.GetFileName(doc.Name ?? string.Empty),
                IsReadOnly = doc.IsReadOnly,
                _ownsDatabase = false
            };
            scope._docLock = doc.LockDocument();
            scope.Transaction = doc.Database.TransactionManager.StartTransaction();
            return scope;
        }

        public static CadSideDbScope OpenSideFile(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                throw new ArgumentException("DWG 'path' cannot be empty.");

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath.Trim());
            }
            catch (Exception ex)
            {
                throw new ArgumentException("Invalid DWG path '" + rawPath + "': " + ex.Message, ex);
            }

            if (!File.Exists(fullPath))
                throw new FileNotFoundException("DWG file not found: '" + fullPath + "'.", fullPath);

            Database db = null;
            try
            {
                db = new Database(false, true);
                db.ReadDwgFile(fullPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                db.CloseInput(true);

                Transaction tr = db.TransactionManager.StartOpenCloseTransaction();
                return new CadSideDbScope
                {
                    IsSideDatabase = true,
                    ActiveDocument = null,
                    Database = db,
                    Transaction = tr,
                    DrawingPath = fullPath,
                    DrawingName = Path.GetFileName(fullPath),
                    IsReadOnly = true,
                    _ownsDatabase = true
                };
            }
            catch (Autodesk.AutoCAD.Runtime.Exception aex)
            {
                try { if (db != null) db.Dispose(); } catch { }
                string reason = ExplainAcadError(aex.ErrorStatus, aex.Message);
                throw new InvalidOperationException("Failed to read DWG '" + fullPath + "': " + reason, aex);
            }
            catch (Exception ex)
            {
                try { if (db != null) db.Dispose(); } catch { }
                throw new InvalidOperationException("Failed to read DWG '" + fullPath + "': " + ex.Message, ex);
            }
        }

        public void Complete()
        {
            if (Transaction != null)
            {
                try { Transaction.Commit(); } catch { }
            }
        }

        public void Dispose()
        {
            if (Transaction != null)
            {
                try { Transaction.Dispose(); } catch { }
                Transaction = null;
            }
            if (_docLock != null)
            {
                try { _docLock.Dispose(); } catch { }
                _docLock = null;
            }
            if (_ownsDatabase && Database != null)
            {
                try { Database.Dispose(); } catch { }
                Database = null;
            }
        }

        private static string ExplainAcadError(Autodesk.AutoCAD.Runtime.ErrorStatus status, string rawMsg)
        {
            switch (status)
            {
                case Autodesk.AutoCAD.Runtime.ErrorStatus.DwgNeedsRecovery:
                case Autodesk.AutoCAD.Runtime.ErrorStatus.InvalidDwgVersion:
                case Autodesk.AutoCAD.Runtime.ErrorStatus.InvalidInput:
                case Autodesk.AutoCAD.Runtime.ErrorStatus.EndOfFile:
                    return "corrupted/truncated DWG or invalid header (" + status + "). " + rawMsg;
                case Autodesk.AutoCAD.Runtime.ErrorStatus.FileAccessErr:
                case Autodesk.AutoCAD.Runtime.ErrorStatus.FileSharingViolation:
                    return "file access or sharing error (" + status + "). " + rawMsg;
                default:
                    return status + " — " + rawMsg;
            }
        }
    }
}
