using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Revit.Sdk
{
    public static class IdCompat
    {
        public static long ToInt64(ElementId id)
        {
            if (id == null) return -1;
#if REVIT2024_OR_GREATER
            return id.Value;
#else
            return id.IntegerValue;
#endif
        }

        public static ElementId FromInt64(long value)
        {
#if REVIT2024_OR_GREATER
            return new ElementId(value);
#else
            return new ElementId((int)value);
#endif
        }
    }

    public static class UnitKit
    {
        private const double MmPerFoot = 304.8;
        private const double SqMetersPerSqFoot = 0.09290304;
        private const double CuMetersPerCuFoot = 0.028316846592;

        public static double MmToFeet(double mm) => mm / MmPerFoot;
        public static double FeetToMm(double feet) => feet * MmPerFoot;
        public static double SqFeetToSqM(double sqFeet) => sqFeet * SqMetersPerSqFoot;
        public static double SqMToSqFeet(double sqM) => sqM / SqMetersPerSqFoot;
        public static double CuFeetToCuM(double cuFeet) => cuFeet * CuMetersPerCuFoot;
        public static double CuMToCuFeet(double cuM) => cuM / CuMetersPerCuFoot;
        public static double DegToRad(double deg) => deg * (Math.PI / 180.0);
        public static double RadToDeg(double rad) => rad * (180.0 / Math.PI);
    }

    public sealed class RevitContext
    {
        public UIApplication UiApplication { get; }
        public UIDocument? ActiveUiDocument => UiApplication.ActiveUIDocument;
        public Document? ActiveDocument => ActiveUiDocument?.Document;
        public PermissionProfile PermissionProfile { get; }
        public int RevitYear { get; }
        public List<JObject> SuppressedDialogs { get; } = new List<JObject>();
        public System.Threading.CancellationToken CancellationToken { get; }
        public bool CustomDialogHandlerActive { get; set; }
        public Action<string?>? ReportModalDialog { get; set; }
        public Action<HostProgressInfo?>? ReportProgress { get; set; }

        public RevitContext(
            UIApplication uiApp,
            PermissionProfile profile,
            int revitYear,
            System.Threading.CancellationToken cancellationToken = default)
        {
            UiApplication = uiApp ?? throw new ArgumentNullException(nameof(uiApp));
            PermissionProfile = profile;
            RevitYear = revitYear;
            CancellationToken = cancellationToken;
        }

        public Document RequireActiveDocument(string? expectedTitleOrPath = null)
        {
            Document? activeDoc = ActiveDocument;

            if (string.IsNullOrWhiteSpace(expectedTitleOrPath))
            {
                if (activeDoc == null)
                    throw new InvalidOperationException("No active Revit document is currently open.");
                return activeDoc;
            }

            string query = expectedTitleOrPath!.Trim();
            if (activeDoc != null && MatchesDocument(activeDoc, query))
                return activeDoc;

            // Search all open documents (including background documents opened with activate:false).
            Document? linkedFallback = null;
            var openTitles = new List<string>();
            var docs = UiApplication.Application?.Documents;
            if (docs != null)
            {
                foreach (Document d in docs)
                {
                    if (d == null) continue;
                    if (!d.IsLinked)
                    {
                        openTitles.Add(d.Title);
                        if (MatchesDocument(d, query))
                            return d;
                    }
                    else if (linkedFallback == null && MatchesDocument(d, query))
                    {
                        linkedFallback = d;
                    }
                }
            }

            if (linkedFallback != null)
                return linkedFallback;

            string available = openTitles.Count > 0 ? string.Join(", ", openTitles) : "(none)";
            throw new InvalidOperationException(
                $"Document '{query}' is not open in this Revit session. Open documents: {available}.");
        }

        private static bool MatchesDocument(Document doc, string query)
        {
            if (string.Equals(doc.Title, query, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrWhiteSpace(doc.PathName))
            {
                if (string.Equals(doc.PathName, query, StringComparison.OrdinalIgnoreCase))
                    return true;

                string fileName = Path.GetFileName(doc.PathName);
                if (string.Equals(fileName, query, StringComparison.OrdinalIgnoreCase))
                    return true;

                string fileStem = Path.GetFileNameWithoutExtension(doc.PathName);
                if (string.Equals(fileStem, query, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }

    public interface IRevitCommand
    {
        ToolDescriptor Descriptor { get; }
        ToolResponse Execute(RevitContext context, ToolRequest request);
    }
}
