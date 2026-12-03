using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Core;

/// <summary>
/// GitHub #113: the BYOA key text. A key is <c>byoa_</c> followed by 43 base64url characters (32 random bytes). The
/// first <see cref="PrefixLength"/> random characters are its prefix: stored in clear and shown in the key list, so a
/// person can tell their keys apart and the server can find the candidate row. Only the SHA-256 of the whole key is
/// stored; the key itself is shown once and never logged. Hashes are compared in constant time.
/// </summary>
public static partial class ByoaKeyFormat
{
    public const string KeyPrefix = "byoa_";
    public const int RandomBytes = 32;
    public const int PrefixLength = 8;
    public const int HashLength = 64;

    /// <summary>The environment variable the copied prompt tells an agent to read the key from.</summary>
    public const string EnvironmentVariable = "ANTIPHON_API_KEY";

    [GeneratedRegex("^byoa_[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    /// <summary>A new key, its prefix and its hash. The key leaves the server once, in the create response.</summary>
    public static (string Key, string Prefix, string Hash) Generate()
    {
        var random = RandomNumberGenerator.GetBytes(RandomBytes);
        var body = Convert.ToBase64String(random).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var key = KeyPrefix + body;
        return (key, body[..PrefixLength], Hash(key));
    }

    /// <summary>The prefix of a well-formed key, or null for anything else (never echo the input back).</summary>
    public static string? PrefixOf(string? presented)
    {
        if (string.IsNullOrEmpty(presented))
            return null;
        var trimmed = presented.Trim();
        return Shape().IsMatch(trimmed) ? trimmed.Substring(KeyPrefix.Length, PrefixLength) : null;
    }

    /// <summary>Lower-case SHA-256 hex of the whole key.</summary>
    public static string Hash(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.Trim()))).ToLowerInvariant();

    /// <summary>Whether <paramref name="presented"/> hashes to <paramref name="storedHash"/>, compared in constant time.</summary>
    public static bool Matches(string presented, string storedHash)
    {
        var actual = Encoding.ASCII.GetBytes(Hash(presented));
        var expected = Encoding.ASCII.GetBytes(storedHash ?? string.Empty);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
