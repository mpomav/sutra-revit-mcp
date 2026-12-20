using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using Autodesk.Navisworks.Api.Plugins;

namespace Scio.Navisworks
{
    /// <summary>
    /// Minimal dependency-free file logger for the Navisworks plugin.
    /// Writes to %USERPROFILE%\.scio\logs\navisworks-plugin.log (or $SCIO_DATA_ROOT\logs).
    /// Must never throw and must never reference Newtonsoft.Json or Navisworks API types.
    /// </summary>
    internal static class NavisPluginLogger
    {
        private static readonly object Sync = new object();

        public static string GetLogPath()
        {
            string dataRoot = Environment.GetEnvironmentVariable("SCIO_DATA_ROOT");
            if (string.IsNullOrWhiteSpace(dataRoot))
                dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scio");
            return Path.Combine(dataRoot, "logs", "navisworks-plugin.log");
        }

        public static void Info(string message) => Write("INFO", message);
        public static void Warn(string message) => Write("WARN", message);
        public static void Error(string message, Exception ex = null)
        {
            string full = ex != null ? message + Environment.NewLine + ex : message;
            Write("ERROR", full);
        }

        private static void Write(string level, string message)
        {
            try
            {
                string logPath = GetLogPath();
                string dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                int pid = Process.GetCurrentProcess().Id;
                string line = string.Format(
                    CultureInfo.InvariantCulture,
                    "[{0}] [pid={1}] [{2}] {3}{4}",
                    DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    pid,
                    level,
                    message ?? string.Empty,
                    Environment.NewLine);

                lock (Sync)
                {
                    File.AppendAllText(logPath, line, new UTF8Encoding(false));
                }
            }
            catch
            {
                // Logging must never crash Navisworks
            }
        }
    }

    /// <summary>
    /// Auto-loaded Navisworks Manage EventWatcherPlugin that hosts Sutra's
    /// local-first Named Pipe MCP bridge without requiring manual ribbon clicks.
    ///
    /// IMPORTANT: This class intentionally has ZERO direct references to Newtonsoft.Json,
    /// NavisCommands, or NavisPipeServer in its fields, constructor, OnLoaded, or OnUnloading.
    /// That guarantees the CLR JITter can enter OnLoaded, write the startup log, and install
    /// AppDomain.CurrentDomain.AssemblyResolve before any external dependency is resolved.
    /// </summary>
    [Plugin("Sutra.Navisworks.Mcp", "SCIO", DisplayName = "Sutra Navisworks MCP")]
    public sealed class SutraNavisPlugin : EventWatcherPlugin
    {
        private static int _resolverInstalled;
        [ThreadStatic]
        private static bool _resolving;

        private IDisposable _server;
        private IDisposable _selectionObserver;

        public override void OnLoaded()
        {
            // First instruction: record startup so any subsequent failure is diagnosable without a dump.
            NavisPluginLogger.Info("OnLoaded entered. PluginPath=" + SafeGetPluginLocation() + ", CLR=" + Environment.Version);

            try
            {
                EnsureAssemblyResolver();

                string year = ResolveNavisYear();
                string version = ResolveVersion();
                NavisPluginLogger.Info("Resolved NavisworksYear=" + year + ", PluginVersion=" + version);

                _server = StartBridge(year, version, Dispatcher.CurrentDispatcher);
                _selectionObserver = StartSelectionDebounceObserver();
                NavisPluginLogger.Info("Sutra Navisworks MCP bridge started cleanly.");
            }
            catch (Exception ex)
            {
                // Never let an unhandled exception escape an EventWatcherPlugin — Navisworks terminates on it.
                NavisPluginLogger.Error("OnLoaded failed; suppressing exception to keep Navisworks alive.", ex);
            }
        }

        public override void OnUnloading()
        {
            NavisPluginLogger.Info("OnUnloading entered.");
            try
            {
                var obs = Interlocked.Exchange(ref _selectionObserver, null);
                obs?.Dispose();
                var srv = Interlocked.Exchange(ref _server, null);
                srv?.Dispose();
                NavisPluginLogger.Info("Sutra Navisworks MCP bridge stopped cleanly.");
            }
            catch (Exception ex)
            {
                NavisPluginLogger.Error("OnUnloading failed; suppressing exception.", ex);
            }
        }

        /// <summary>
        /// Isolated in a NoInlining method so the CLR does not attempt to resolve
        /// Newtonsoft.Json (referenced by NavisCommands / NavisPipeServer) while JIT-compiling OnLoaded.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IDisposable StartBridge(string year, string version, Dispatcher uiDispatcher)
        {
            var handlers = NavisCommands.BuildHandlers(year, version);
            var server = new NavisPipeServer(handlers, uiDispatcher, year, version);
            server.Start();
            NavisPluginLogger.Info("Named Pipe listening on '" + server.PipeName + "' with " + handlers.Count + " command(s).");
            return server;
        }

        /// <summary>
        /// F6: Lightweight, search-free selection observer with debounce timestamp tracking.
        /// Isolated in a NoInlining method to keep OnLoaded free of external type references.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IDisposable StartSelectionDebounceObserver()
        {
            return new NavisSelectionDebounceObserver();
        }

        private static void EnsureAssemblyResolver()
        {
            if (Interlocked.CompareExchange(ref _resolverInstalled, 1, 0) == 0)
            {
                AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
                NavisPluginLogger.Info("Registered AppDomain.CurrentDomain.AssemblyResolve for plugin directory: " + SafeGetPluginDirectory());
            }
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            if (_resolving || string.IsNullOrWhiteSpace(args?.Name))
                return null;

            try
            {
                _resolving = true;
                string shortName = new AssemblyName(args.Name).Name;
                if (string.IsNullOrWhiteSpace(shortName))
                    return null;

                string pluginDir = SafeGetPluginDirectory();
                if (string.IsNullOrEmpty(pluginDir))
                    return null;

                string candidate = Path.Combine(pluginDir, shortName + ".dll");
                if (File.Exists(candidate))
                {
                    NavisPluginLogger.Info("AssemblyResolve loaded '" + shortName + "' from " + candidate);
                    return Assembly.LoadFrom(candidate);
                }
            }
            catch (Exception ex)
            {
                NavisPluginLogger.Error("AssemblyResolve failed for '" + args?.Name + "'.", ex);
            }
            finally
            {
                _resolving = false;
            }

            return null;
        }

        internal static string ResolveNavisYear()
        {
            // 1. Primary: deduce year from loaded Autodesk.Navisworks.Api major version (year = major + 2003).
            //    21 -> 2024, 22 -> 2025, 23 -> 2026, 24 -> 2027.
            try
            {
                Version apiVer = typeof(EventWatcherPlugin).Assembly.GetName().Version;
                string fromApi = MapNavisApiMajorToYear(apiVer);
                if (!string.IsNullOrEmpty(fromApi))
                    return fromApi;
            }
            catch (Exception ex)
            {
                NavisPluginLogger.Warn("Could not read Autodesk.Navisworks.Api version: " + ex.Message);
            }

            // 2. Fallback: compile-time AssemblyMetadataAttribute ("ScioNavisYear").
            try
            {
                foreach (var attr in typeof(SutraNavisPlugin).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
                {
                    if (string.Equals(attr.Key, "ScioNavisYear", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(attr.Value))
                    {
                        return attr.Value.Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                NavisPluginLogger.Warn("Could not read ScioNavisYear metadata: " + ex.Message);
            }

            return "unknown";
        }

        internal static string MapNavisApiMajorToYear(Version apiVersion)
        {
            if (apiVersion != null && apiVersion.Major >= 15 && apiVersion.Major <= 60)
                return (apiVersion.Major + 2003).ToString(CultureInfo.InvariantCulture);
            return null;
        }

        private static string ResolveVersion()
        {
            try
            {
                var v = typeof(SutraNavisPlugin).Assembly.GetName().Version;
                if (v != null)
                    return string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}", v.Major, v.Minor, v.Build);
            }
            catch { }
            return "1.5.2";
        }

        private static string SafeGetPluginLocation()
        {
            try { return typeof(SutraNavisPlugin).Assembly.Location ?? string.Empty; }
            catch { return string.Empty; }
        }

        private static string SafeGetPluginDirectory()
        {
            try
            {
                string loc = typeof(SutraNavisPlugin).Assembly.Location;
                return string.IsNullOrEmpty(loc) ? string.Empty : Path.GetDirectoryName(loc);
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
