using System.Security.Cryptography;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// A generation's token: 12 lowercase hexadecimal characters, random, in every file name and footer of the generation.
    /// A new database writing to an emptied destination gets a new token, so it can't repeat a name a consumer still
    /// remembers.
    /// </summary>
    public static class GenerationTokens
    {
        /// <summary>
        /// A token's length in characters.
        /// </summary>
        public const int Length = 12;

        /// <summary>
        /// Returns a new random token.
        /// </summary>
        public static string Create()
        {
            return Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(Length / 2));
        }

        /// <summary>
        /// Whether <paramref name="token"/> has a token's form: 12 characters, each a digit or a lowercase letter from a
        /// to f.
        /// </summary>
        public static bool IsValid(string? token)
        {
            return token is { Length: Length } && token.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
        }
    }
}
