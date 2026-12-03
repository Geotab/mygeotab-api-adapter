namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// Paths under a destination's root. A file's path is relative to the root, with <c>/</c> separators: segments of
    /// letters, digits, <c>_</c>, <c>-</c> and <c>.</c>, none of them <c>.</c> or <c>..</c>, and never under
    /// <c>_publisher/</c>, which holds the destination's own files. The root's prefix (an S3 prefix, an ADLS Gen2
    /// directory) is trimmed of <c>/</c> at both ends.
    /// </summary>
    public static class DestinationPaths
    {
        /// <summary>
        /// The folder under the root that holds the destination's own files: a name starting with <c>_</c>, which Auto
        /// Loader skips by default and no pipe's path covers.
        /// </summary>
        public const string ControlFolder = "_publisher";

        /// <summary>
        /// The marker's path, relative to the root.
        /// </summary>
        public const string MarkerPath = ControlFolder + "/marker.json";

        /// <summary>
        /// Checks a file's path relative to the root.
        /// </summary>
        /// <exception cref="ArgumentException">It isn't one.</exception>
        public static void ValidateFilePath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new ArgumentException("A file's path under the destination's root can't be empty.", nameof(path));
            }
            var segments = path.Split('/');
            foreach (var segment in segments)
            {
                if (IsSegment(segment) == false)
                {
                    throw new ArgumentException($"'{path}' is not a file's path under the destination's root: '/'-separated segments of letters, digits, '_', '-' and '.', none of them '.' or '..'.", nameof(path));
                }
            }
            if (segments.Length < 2)
            {
                throw new ArgumentException($"'{path}' is not a file's path under the destination's root: a file goes in a table's folder.", nameof(path));
            }
            if (string.Equals(segments[0], ControlFolder, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"'{path}' is under {ControlFolder}/, which holds the destination's own files.", nameof(path));
            }
        }

        /// <summary>
        /// Returns the root's prefix, trimmed of <c>/</c> at both ends; empty for none.
        /// </summary>
        /// <exception cref="ArgumentException">It has an empty segment, a <c>.</c> or <c>..</c> segment, or a backslash.</exception>
        public static string NormalizePrefix(string? prefix)
        {
            var trimmed = (prefix ?? string.Empty).Trim().Trim('/');
            if (trimmed.Length == 0)
            {
                return string.Empty;
            }
            if (trimmed.Contains('\\') || trimmed.Split('/').Any(segment => segment.Length == 0 || segment == "." || segment == ".."))
            {
                throw new ArgumentException($"'{prefix}' is not a prefix under which to publish: '/'-separated names, with no empty, '.' or '..' segment and no backslash.", nameof(prefix));
            }
            return trimmed;
        }

        /// <summary>
        /// Joins a normalized prefix and a path relative to the root.
        /// </summary>
        public static string Join(string prefix, string path) => prefix.Length == 0 ? path : $"{prefix}/{path}";

        static bool IsSegment(string segment)
        {
            return segment.Length > 0 && segment != "." && segment != ".." && segment.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');
        }
    }
}
