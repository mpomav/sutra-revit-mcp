using System;
using System.Threading;
using Autodesk.Navisworks.Api;

namespace Scio.Navisworks
{
    /// <summary>
    /// F6: Debounced (>=500 ms), strictly search-free selection-change observer for Navisworks.
    /// Never launches a Search, FindItemsFast, or property traversal on selection changes,
    /// and skips any work while an active search is running so Navisworks never enters
    /// a "Working... Searching..." loop when the user clicks elements.
    /// </summary>
    internal sealed class NavisSelectionDebounceObserver : IDisposable
    {
        private Document _watchedDoc;
        private Timer _debounceTimer;
        private volatile bool _disposed;

        public NavisSelectionDebounceObserver()
        {
            try
            {
                Application.ActiveDocumentChanged += OnActiveDocumentChanged;
                AttachToDocument(Application.ActiveDocument);
            }
            catch (Exception ex)
            {
                NavisPluginLogger.Warn("Selection observer init skipped: " + ex.Message);
            }
        }

        private void OnActiveDocumentChanged(object sender, EventArgs e)
        {
            if (_disposed) return;
            try { AttachToDocument(Application.ActiveDocument); }
            catch { }
        }

        private void AttachToDocument(Document doc)
        {
            DetachFromDocument();
            _watchedDoc = doc;
            if (_watchedDoc?.CurrentSelection != null)
            {
                try { _watchedDoc.CurrentSelection.Changed += OnCurrentSelectionChanged; }
                catch { }
            }
        }

        private void DetachFromDocument()
        {
            Document prev = Interlocked.Exchange(ref _watchedDoc, null);
            if (prev?.CurrentSelection != null)
            {
                try { prev.CurrentSelection.Changed -= OnCurrentSelectionChanged; }
                catch { }
            }
        }

        private void OnCurrentSelectionChanged(object sender, EventArgs e)
        {
            if (_disposed) return;

            // F6: Never launch searches on selection change, and do nothing while a search is active.
            NavisCommands.RecordSelectionChanged();
            if (NavisCommands.IsSearchActive)
                return;

            // Coalesce rapid selection events with >=500 ms debounce.
            if (_debounceTimer == null)
            {
                _debounceTimer = new Timer(_ => OnDebouncedSelectionSettled(), null, NavisCommands.SelectionDebounceMs, Timeout.Infinite);
            }
            else
            {
                try { _debounceTimer.Change(NavisCommands.SelectionDebounceMs, Timeout.Infinite); }
                catch { }
            }
        }

        private void OnDebouncedSelectionSettled()
        {
            if (_disposed || NavisCommands.IsSearchActive)
                return;
            // Intentionally lightweight: no Search or property scan is ever invoked here.
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { Application.ActiveDocumentChanged -= OnActiveDocumentChanged; } catch { }
            DetachFromDocument();
            var t = Interlocked.Exchange(ref _debounceTimer, null);
            try { t?.Dispose(); } catch { }
        }
    }
}
