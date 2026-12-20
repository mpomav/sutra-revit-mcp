#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace Scio.Server
{
    /// <summary>
    /// F9: Server-side file operations tool (scio_file_ops: copy, hash, list) running directly
    /// in Scio.Server with zero Revit dependency. Uses buffered streaming (1-4 MB buffers) so
    /// multi-GB BIM files (NWD/NWC/IFC/RVT) copy and hash with constant low memory usage.
    /// </summary>
    public static class FileOpsTool
    {
        private const int CopyBufferBytes = 4 * 1024 * 1024;
        private const int HashBufferBytes = 1 * 1024 * 1024;

        public static JObject Handle(JObject args, CancellationToken ct)
        {
            string op = (args?.Value<string>("operation") ?? args?.Value<string>("action") ?? "list").Trim().ToLowerInvariant();
            switch (op)
            {
                case "list":
                    return ListFiles(args, ct);
                case "hash":
                    return HashFiles(args, ct);
                case "copy":
                    return CopyFiles(args, ct);
                default:
                    throw new ToolRefusalException($"Unsupported scio_file_ops operation '{op}' (expected: list, hash, copy).");
            }
        }

        private static JObject ListFiles(JObject args, CancellationToken ct)
        {
            string rawPath = (args?.Value<string>("path") ?? args?.Value<string>("directory") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(rawPath))
                throw new ToolRefusalException("'path' is required for scio_file_ops operation='list'.");

            string fullPath = Path.GetFullPath(rawPath);
            if (File.Exists(fullPath))
            {
                var fi = new FileInfo(fullPath);
                return new JObject
                {
                    ["operation"] = "list",
                    ["path"] = fullPath,
                    ["count"] = 1,
                    ["total_size_bytes"] = fi.Length,
                    ["entries"] = new JArray
                    {
                        new JObject
                        {
                            ["name"] = fi.Name,
                            ["full_path"] = fi.FullName,
                            ["is_dir"] = false,
                            ["size_bytes"] = fi.Length,
                            ["modified_utc"] = fi.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture)
                        }
                    }
                };
            }

            if (!Directory.Exists(fullPath))
                throw new ToolRefusalException($"Directory not found: {fullPath}");

            string pattern = (args?.Value<string>("pattern") ?? "*").Trim();
            if (string.IsNullOrEmpty(pattern)) pattern = "*";
            bool recursive = args?.Value<bool?>("recursive") == true;
            bool includeDirs = args?.Value<bool?>("include_dirs") ?? true;
            int limit = Math.Max(1, Math.Min(10000, args?.Value<int?>("limit") ?? 500));

            SearchOption opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var entries = new JArray();
            long totalBytes = 0;
            int totalMatched = 0;

            if (includeDirs)
            {
                foreach (string dir in Directory.EnumerateDirectories(fullPath, pattern, opt))
                {
                    ct.ThrowIfCancellationRequested();
                    totalMatched++;
                    if (entries.Count >= limit) continue;
                    var di = new DirectoryInfo(dir);
                    entries.Add(new JObject
                    {
                        ["name"] = di.Name,
                        ["full_path"] = di.FullName,
                        ["is_dir"] = true,
                        ["size_bytes"] = 0,
                        ["modified_utc"] = di.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture)
                    });
                }
            }

            foreach (string file in Directory.EnumerateFiles(fullPath, pattern, opt))
            {
                ct.ThrowIfCancellationRequested();
                totalMatched++;
                var fi = new FileInfo(file);
                totalBytes += fi.Length;
                if (entries.Count >= limit) continue;
                entries.Add(new JObject
                {
                    ["name"] = fi.Name,
                    ["full_path"] = fi.FullName,
                    ["is_dir"] = false,
                    ["size_bytes"] = fi.Length,
                    ["modified_utc"] = fi.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture)
                });
            }

            return new JObject
            {
                ["operation"] = "list",
                ["path"] = fullPath,
                ["pattern"] = pattern,
                ["recursive"] = recursive,
                ["count"] = entries.Count,
                ["total_matched"] = totalMatched,
                ["truncated"] = totalMatched > entries.Count,
                ["total_size_bytes"] = totalBytes,
                ["entries"] = entries
            };
        }

        private static JObject HashFiles(JObject args, CancellationToken ct)
        {
            string algorithm = (args?.Value<string>("algorithm") ?? "sha256").Trim().ToLowerInvariant();
            string expectedHash = (args?.Value<string>("expected_hash") ?? string.Empty).Trim().ToLowerInvariant();

            var targets = new List<string>();
            string singlePath = (args?.Value<string>("path") ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(singlePath)) targets.Add(singlePath);
            if (args?["paths"] is JArray arr)
            {
                foreach (JToken t in arr)
                {
                    string s = (t?.Value<string>() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(s)) targets.Add(s);
                }
            }

            if (targets.Count == 0)
                throw new ToolRefusalException("'path' or 'paths' is required for scio_file_ops operation='hash'.");

            var results = new JArray();
            foreach (string raw in targets)
            {
                ct.ThrowIfCancellationRequested();
                string full = Path.GetFullPath(raw);
                if (!File.Exists(full))
                    throw new ToolRefusalException($"File not found: {full}");

                var sw = Stopwatch.StartNew();
                long size = new FileInfo(full).Length;
                string hex = ComputeFileHash(full, algorithm, ct);
                sw.Stop();

                var item = new JObject
                {
                    ["path"] = full,
                    ["algorithm"] = algorithm,
                    ["hash"] = hex,
                    ["size_bytes"] = size,
                    ["elapsed_ms"] = sw.ElapsedMilliseconds
                };
                if (!string.IsNullOrEmpty(expectedHash))
                    item["matches"] = string.Equals(hex, expectedHash, StringComparison.OrdinalIgnoreCase);

                results.Add(item);
            }

            if (results.Count == 1 && string.IsNullOrEmpty(args?["paths"]?.ToString()))
            {
                var single = (JObject)results[0];
                single["operation"] = "hash";
                return single;
            }

            return new JObject
            {
                ["operation"] = "hash",
                ["algorithm"] = algorithm,
                ["count"] = results.Count,
                ["files"] = results
            };
        }

        private static JObject CopyFiles(JObject args, CancellationToken ct)
        {
            bool overwrite = args?.Value<bool?>("overwrite") == true;
            bool createDirs = args?.Value<bool?>("create_dirs") ?? true;
            bool verifyHash = args?.Value<bool?>("verify_hash") == true;
            bool dryRun = args?.Value<bool?>("dry_run") == true;

            var pairs = new List<(string Source, string Destination)>();
            string srcSingle = (args?.Value<string>("source") ?? args?.Value<string>("src") ?? string.Empty).Trim();
            string dstSingle = (args?.Value<string>("destination") ?? args?.Value<string>("dst") ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(srcSingle) || !string.IsNullOrEmpty(dstSingle))
            {
                if (string.IsNullOrEmpty(srcSingle) || string.IsNullOrEmpty(dstSingle))
                    throw new ToolRefusalException("Both 'source' and 'destination' are required for scio_file_ops operation='copy'.");
                pairs.Add((srcSingle, dstSingle));
            }

            if (args?["items"] is JArray itemsArr)
            {
                foreach (JToken tok in itemsArr)
                {
                    if (!(tok is JObject io)) continue;
                    string s = (io.Value<string>("source") ?? io.Value<string>("src") ?? string.Empty).Trim();
                    string d = (io.Value<string>("destination") ?? io.Value<string>("dst") ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(s) || string.IsNullOrEmpty(d))
                        throw new ToolRefusalException("Each entry in 'items' requires both 'source' and 'destination'.");
                    pairs.Add((s, d));
                }
            }

            if (pairs.Count == 0)
                throw new ToolRefusalException("Provide 'source' + 'destination' or 'items: [{source, destination}]' for operation='copy'.");

            var results = new JArray();
            long totalBytes = 0;
            var totalSw = Stopwatch.StartNew();

            foreach (var pair in pairs)
            {
                ct.ThrowIfCancellationRequested();
                string srcFull = Path.GetFullPath(pair.Source);
                if (!File.Exists(srcFull))
                    throw new ToolRefusalException($"Source file not found: {srcFull}");

                string dstFull = Path.GetFullPath(pair.Destination);
                if (Directory.Exists(dstFull))
                    dstFull = Path.Combine(dstFull, Path.GetFileName(srcFull));

                if (string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
                    throw new ToolRefusalException($"Source and destination are identical: {srcFull}");

                if (File.Exists(dstFull) && !overwrite)
                    throw new ToolRefusalException($"destination_exists: Destination already exists (pass overwrite=true to replace): {dstFull}");

                long size = new FileInfo(srcFull).Length;
                if (dryRun)
                {
                    results.Add(new JObject
                    {
                        ["source"] = srcFull,
                        ["destination"] = dstFull,
                        ["size_bytes"] = size,
                        ["would_overwrite"] = File.Exists(dstFull),
                        ["copied"] = false
                    });
                    totalBytes += size;
                    continue;
                }

                string dstDir = Path.GetDirectoryName(dstFull);
                if (!string.IsNullOrEmpty(dstDir) && !Directory.Exists(dstDir))
                {
                    if (!createDirs)
                        throw new ToolRefusalException($"Destination directory does not exist: {dstDir}");
                    Directory.CreateDirectory(dstDir);
                }

                var sw = Stopwatch.StartNew();
                string srcSha = StreamCopyFile(srcFull, dstFull, overwrite, computeSha256: verifyHash, ct);
                sw.Stop();

                var entry = new JObject
                {
                    ["source"] = srcFull,
                    ["destination"] = dstFull,
                    ["copied"] = true,
                    ["bytes_copied"] = size,
                    ["elapsed_ms"] = sw.ElapsedMilliseconds,
                    ["throughput_mb_s"] = sw.Elapsed.TotalSeconds > 0.001
                        ? Math.Round((size / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds, 2)
                        : 0.0
                };

                if (verifyHash)
                {
                    string dstSha = ComputeFileHash(dstFull, "sha256", ct);
                    bool matched = string.Equals(srcSha, dstSha, StringComparison.OrdinalIgnoreCase);
                    entry["source_sha256"] = srcSha;
                    entry["destination_sha256"] = dstSha;
                    entry["verified"] = matched;
                    if (!matched)
                        throw new IOException($"Hash verification failed after copy for '{dstFull}' (src={srcSha}, dst={dstSha}).");
                }

                totalBytes += size;
                results.Add(entry);
            }

            totalSw.Stop();
            return new JObject
            {
                ["operation"] = "copy",
                ["dry_run"] = dryRun,
                ["count"] = results.Count,
                ["total_bytes"] = totalBytes,
                ["elapsed_ms"] = totalSw.ElapsedMilliseconds,
                ["files"] = results
            };
        }

        private static string StreamCopyFile(string source, string destination, bool overwrite, bool computeSha256, CancellationToken ct)
        {
            byte[] buffer = new byte[CopyBufferBytes];
            FileMode mode = overwrite ? FileMode.Create : FileMode.CreateNew;

            using (var srcStream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferBytes, FileOptions.SequentialScan))
            using (var dstStream = new FileStream(destination, mode, FileAccess.Write, FileShare.None, CopyBufferBytes, FileOptions.SequentialScan))
            using (var sha = computeSha256 ? SHA256.Create() : null)
            {
                int read;
                while ((read = srcStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (sha != null) sha.TransformBlock(buffer, 0, read, null, 0);
                    dstStream.Write(buffer, 0, read);
                }
                dstStream.Flush();
                if (sha != null)
                {
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                }
                return null;
            }
        }

        private static string ComputeFileHash(string path, string algorithm, CancellationToken ct)
        {
            using (HashAlgorithm hasher = CreateHasher(algorithm))
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, HashBufferBytes, FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[HashBufferBytes];
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    hasher.TransformBlock(buffer, 0, read, null, 0);
                }
                hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return BitConverter.ToString(hasher.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static HashAlgorithm CreateHasher(string algorithm)
        {
            switch ((algorithm ?? "sha256").Trim().ToLowerInvariant())
            {
                case "sha256": return SHA256.Create();
                case "sha1": return SHA1.Create();
                case "md5": return MD5.Create();
                default:
                    throw new ToolRefusalException($"Unsupported hash algorithm '{algorithm}' (expected: sha256, sha1, md5).");
            }
        }
    }
}
