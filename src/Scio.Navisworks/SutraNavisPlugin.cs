using System;
using System.Reflection;
using System.Windows.Threading;
using Autodesk.Navisworks.Api.Plugins;

namespace Scio.Navisworks
{
    /// <summary>
    /// Auto-loaded Navisworks Manage EventWatcherPlugin that hosts Sutra's
    /// local-first Named Pipe MCP bridge without requiring manual ribbon clicks.
    /// </summary>
    [Plugin("Sutra.Navisworks.Mcp", "SCIO", DisplayName = "Sutra Navisworks MCP")]
    public sealed class SutraNavisPlugin : EventWatcherPlugin
    {
        private NavisPipeServer _server;

        public override void OnLoaded()
        {
            try
            {
                string year = ResolveNavisYear();
                string version = ResolveVersion();
                var handlers = NavisCommands.BuildHandlers(year, version);
                _server = new NavisPipeServer(handlers, Dispatcher.CurrentDispatcher, year, version);
                _server.Start();
            }
            catch
            {
                // Never crash Navisworks startup if IPC fails to bind
            }
        }

        public override void OnUnloading()
        {
            try { _server?.Stop(); } catch { }
            _server = null;
        }

        private static string ResolveNavisYear()
        {
            foreach (var attr in typeof(SutraNavisPlugin).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (string.Equals(attr.Key, "ScioNavisYear", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(attr.Value))
                {
                    return attr.Value;
                }
            }
            return "2025";
        }

        private static string ResolveVersion()
        {
            var v = typeof(SutraNavisPlugin).Assembly.GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.5.1";
        }
    }
}
