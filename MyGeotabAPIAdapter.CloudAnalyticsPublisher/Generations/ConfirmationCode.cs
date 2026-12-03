using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// The code a stop and ask gives the operator, who puts it in <c>OverrideSettings:ConfirmNewGeneration</c> to start a
    /// new generation. It's the first 10 characters, in Crockford base32, of a SHA-256 over the findings, <c>gcap</c>'s
    /// instance id, and the marker's instance id, destination id, generation and version. So it approves only the situation
    /// it was issued for: any change to the findings or a marker write makes another code, and once the new generation
    /// has started it matches nothing.
    /// </summary>
    public static class ConfirmationCode
    {
        /// <summary>The code's length.</summary>
        public const int Length = 10;

        // Crockford's base32: no I, L, O or U, so the code reads back without ambiguity.
        const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

        /// <summary>
        /// The code for <paramref name="findings"/>.
        /// </summary>
        /// <param name="findings">Every finding; their order doesn't matter.</param>
        /// <param name="gcapInstanceId"><c>gcap</c>'s instance id.</param>
        /// <param name="marker">The marker's content, or null when there's none.</param>
        public static string Compute(IEnumerable<GenerationFinding> findings, Guid gcapInstanceId, MarkerContent? marker)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalText(findings, gcapInstanceId, marker)));
            var bits = BinaryPrimitives.ReadUInt64BigEndian(hash);
            var code = new char[Length];
            for (var index = 0; index < Length; index++)
            {
                code[index] = Alphabet[(int)((bits >> (59 - 5 * index)) & 31)];
            }
            return new string(code);
        }

        /// <summary>
        /// The text the code hashes: one line per finding, sorted, then the ids, each line ended by LF.
        /// </summary>
        internal static string CanonicalText(IEnumerable<GenerationFinding> findings, Guid gcapInstanceId, MarkerContent? marker)
        {
            ArgumentNullException.ThrowIfNull(findings);
            var text = new StringBuilder();
            foreach (var line in findings.Select(finding => finding.CodeLine).OrderBy(line => line, StringComparer.Ordinal))
            {
                text.Append(line).Append('\n');
            }
            text.Append(gcapInstanceId.ToString("D")).Append('\n');
            text.Append(marker?.InstanceId.ToString("D")).Append('\n');
            text.Append(marker?.DestinationId.ToString("D")).Append('\n');
            text.Append(marker?.Generation.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append(marker?.Version.ToString(CultureInfo.InvariantCulture)).Append('\n');
            return text.ToString();
        }

        /// <summary>
        /// Whether <paramref name="setting"/> holds <paramref name="code"/>, ignoring case and surrounding spaces.
        /// </summary>
        public static bool Matches(string? setting, string code)
        {
            return setting != null && string.Equals(setting.Trim(), code, StringComparison.OrdinalIgnoreCase);
        }
    }
}
