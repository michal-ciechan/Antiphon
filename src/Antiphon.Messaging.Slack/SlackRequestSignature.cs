using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Antiphon.Messaging.Slack;

/// <summary>
/// GitHub #183 (grill Q8): Slack's request signing (https://api.slack.com/authentication/verifying-requests-from-slack). Every
/// request Slack sends to an Events or Interactivity URL carries <c>X-Slack-Request-Timestamp</c> and <c>X-Slack-Signature</c>:
/// <c>v0=</c> + hex HMAC-SHA256, keyed by the app's signing secret, over <c>v0:&lt;timestamp&gt;:&lt;raw body&gt;</c>. A request is
/// accepted only when the signature matches (compared in constant time) and the timestamp is within the tolerance (5 minutes), so a
/// captured request cannot be replayed later.
/// </summary>
public static class SlackRequestSignature
{
    public const string TimestampHeader = "X-Slack-Request-Timestamp";

    public const string SignatureHeader = "X-Slack-Signature";

    public const string Version = "v0";

    /// <summary>The signature Slack would send for <paramref name="body"/> at <paramref name="timestamp"/> (Unix seconds).</summary>
    public static string Compute(string signingSecret, string timestamp, string body)
    {
        ArgumentNullException.ThrowIfNull(signingSecret);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signingSecret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{Version}:{timestamp}:{body}"));
        return $"{Version}={Convert.ToHexStringLower(hash)}";
    }

    /// <summary>
    /// Whether the request is Slack's: null when it is, else why not (for the log; it never contains the secret). Fails closed: no
    /// secret, no timestamp, a timestamp outside <paramref name="toleranceSeconds"/> of <paramref name="now"/>, or a signature that
    /// does not match.
    /// </summary>
    public static string? Verify(string? signingSecret, string? timestamp, string? signature, string body, DateTimeOffset now, int toleranceSeconds = 300)
    {
        if (string.IsNullOrEmpty(signingSecret))
            return "no signing secret is configured (Slack:SigningSecret)";
        if (string.IsNullOrWhiteSpace(timestamp) || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return $"the {TimestampHeader} header is missing or not a number";
        if (Math.Abs(now.ToUnixTimeSeconds() - seconds) > Math.Max(1, toleranceSeconds))
            return $"the request timestamp is more than {Math.Max(1, toleranceSeconds)} seconds from now (a replay, or the clock is off)";
        if (string.IsNullOrWhiteSpace(signature) || !signature.StartsWith(Version + "=", StringComparison.Ordinal))
            return $"the {SignatureHeader} header is missing or not {Version}";
        var expected = Encoding.ASCII.GetBytes(Compute(signingSecret, timestamp, body ?? ""));
        var given = Encoding.ASCII.GetBytes(signature.Trim());
        return CryptographicOperations.FixedTimeEquals(expected, given) ? null : "the signature does not match";
    }
}
