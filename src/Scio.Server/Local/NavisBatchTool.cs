using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server.Local
{
    /// <summary>
    /// T67: Headless Navisworks NWD/NWF federation via FiletoolsTaskRunner.exe (Batch Utility).
    /// Builds a federated NWD or NWF from a list of model paths or folder scan without opening Navisworks GUI.
    /// </summary>
    internal static class NavisBatchTool
    {
        public static async Task<JObject> HandleAsync(JObject args, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            string outputPath = (args.Value<string>("output_path") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(outputPath))
                throw new ToolRefusalException("Provide 'output_path' ending in .nwd or .nwf.");

            outputPath = Path.GetFullPath(outputPath);
            string ext = Path.GetExtension(outputPath).ToLowerInvariant();
            if (ext != ".nwd" && ext != ".nwf")
                throw new ToolRefusalException("'output_path' must end in .nwd or .nwf.");

            var inputFiles = CollectInputFiles(args);
            if (inputFiles.Count == 0)
                throw new ToolRefusalException("No input model files found. Provide 'files' array or 'folder' + optional 'pattern'.");

            bool dryRun = args.Value<bool?>("dry_run") ?? false;
            int timeoutSec = Math.Max(30, Math.Min(3600, args.Value<int?>("timeout_sec") ?? 600));
            string? runnerPath = ResolveTaskRunner(args.Value<string>("runner_path"), args.Value<int?>("navis_year"));

            if (string.IsNullOrEmpty(runnerPath) || !File.Exists(runnerPath))
                throw new ToolRefusalException("Autodesk Navisworks FiletoolsTaskRunner.exe was not found. Install Navisworks Manage/Simulate or pass 'runner_path'.");

            if (dryRun)
            {
                return new JObject
                {
                    ["dry_run"] = true,
                    ["runner_path"] = runnerPath,
                    ["output_path"] = outputPath,
                    ["model_count"] = inputFiles.Count,
                    ["models"] = new JArray(inputFiles)
                };
            }

            string? outDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

            string workDir = Path.Combine(ScioPaths.SalidasDir(), "navis_batch");
            Directory.CreateDirectory(workDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string listPath = Path.Combine(workDir, $"batch_list_{stamp}.txt");
            string logPath = Path.Combine(workDir, $"batch_log_{stamp}.log");

            File.WriteAllLines(listPath, inputFiles, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            string cliArgs = $"/i \"{listPath}\" /of \"{outputPath}\" /log \"{logPath}\" /over";
            var psi = new ProcessStartInfo
            {
                FileName = runnerPath!,
                Arguments = cliArgs,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            string stdout = string.Empty, stderr = string.Empty;
            int exitCode = -1;
            using (var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch FiletoolsTaskRunner.exe."))
            {
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                try
                {
                    await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    throw new ToolRefusalException($"FiletoolsTaskRunner.exe timed out after {timeoutSec} s.");
                }

                exitCode = proc.ExitCode;
                stdout = await outTask.ConfigureAwait(false);
                stderr = await errTask.ConfigureAwait(false);
            }

            sw.Stop();
            bool exists = File.Exists(outputPath);
            long bytes = exists ? new FileInfo(outputPath).Length : 0L;
            string logTail = string.Empty;
            if (File.Exists(logPath))
            {
                var logLines = File.ReadAllLines(logPath);
                logTail = string.Join("\n", logLines.Skip(Math.Max(0, logLines.Length - 20)));
            }

            return new JObject
            {
                ["dry_run"] = false,
                ["ok"] = exitCode == 0 && exists,
                ["exit_code"] = exitCode,
                ["runner_path"] = runnerPath,
                ["output_path"] = outputPath,
                ["exists"] = exists,
                ["size_mb"] = Math.Round(bytes / (1024.0 * 1024.0), 2),
                ["model_count"] = inputFiles.Count,
                ["models"] = new JArray(inputFiles.Select(Path.GetFileName)),
                ["list_path"] = listPath,
                ["log_path"] = logPath,
                ["log_tail"] = logTail,
                ["elapsed_ms"] = sw.ElapsedMilliseconds
            };
        }

        private static List<string> CollectInputFiles(JObject args)
        {
            var result = new List<string>();
            if (args["files"] is JArray arr)
            {
                foreach (var t in arr)
                {
                    string p = (t?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(p) && File.Exists(p))
                        result.Add(Path.GetFullPath(p));
                }
            }

            string folder = (args.Value<string>("folder") ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
            {
                string pattern = (args.Value<string>("pattern") ?? "*.nwc").Trim();
                bool recursive = args.Value<bool?>("recursive") ?? false;
                var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (string f in Directory.EnumerateFiles(folder, pattern, opt).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    string full = Path.GetFullPath(f);
                    if (!result.Contains(full, StringComparer.OrdinalIgnoreCase))
                        result.Add(full);
                }
            }

            return result;
        }

        private static string? ResolveTaskRunner(string? explicitPath, int? preferredYear)
        {
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
                return Path.GetFullPath(explicitPath);

            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var years = preferredYear.HasValue
                ? new[] { preferredYear.Value, 2027, 2026, 2025, 2024, 2023 }
                : new[] { 2027, 2026, 2025, 2024, 2023 };

            foreach (int yr in years.Distinct())
            {
                foreach (string edition in new[] { "Navisworks Manage", "Navisworks Simulate" })
                {
                    string candidate = Path.Combine(progFiles, "Autodesk", $"{edition} {yr}", "FiletoolsTaskRunner.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
            return null;
        }
    }
}
