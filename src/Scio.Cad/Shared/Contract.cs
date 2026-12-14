// -----------------------------------------------------------------------------
// Sutra — AutoCAD & Civil 3D MCP (Scio.Cad)
//
// Wire-protocol constants and deterministic contract hash for the Scio.Cad
// named-pipe bridge. Replaces the legacy v3 monolithic Revit contract file.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Scio.Contracts
{
    public static class Contract
    {
        public const int ProtocolVersion = 3;

        public const int MaxRequestBytes = 4 * 1024 * 1024;

        public const int MaxReplyBytes = 32 * 1024 * 1024;

        public static string Hash { get; } = ComputeHash(null);

        public static string ComputeHash(IEnumerable<string> commands)
        {
            var sb = new StringBuilder();
            sb.Append("host=cad").Append((char)30);
            sb.Append("protocol=").Append(ProtocolVersion).Append((char)30);
            sb.Append("limits=").Append(MaxRequestBytes).Append(',').Append(MaxReplyBytes).Append((char)30);

            if (commands != null)
            {
                foreach (string name in commands.Where(c => !string.IsNullOrWhiteSpace(c))
                                                .Distinct(System.StringComparer.OrdinalIgnoreCase)
                                                .OrderBy(c => c, System.StringComparer.Ordinal))
                {
                    sb.Append(name).Append((char)30);
                }
            }

            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                var hex = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                {
                    hex.Append(bytes[i].ToString("x2"));
                }
                return hex.ToString();
            }
        }
    }
}
