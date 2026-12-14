namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #264: which configuration keys a database override may set, which the catalog must never show, and which
/// the server applies without a restart.
/// </summary>
public static class SettingKeys
{
    /// <summary>The switch for database overrides (default on). Read before the database layer loads, so it cannot be overridden there.</summary>
    public const string OverridesEnabledKey = "Settings:DatabaseOverrides:Enabled";

    /// <summary>Seconds between reloads of the override rows (default 5).</summary>
    public const string OverridesPollSecondsKey = "Settings:DatabaseOverrides:PollSeconds";

    public const int DefaultPollSeconds = 5;

    /// <summary>
    /// Segment endings that mark a secret (<c>GitHub:Token</c>, <c>Llm:ApiKey</c>, <c>WebPush:PrivateKey</c>, <c>GITHUB_TOKEN</c>), matched
    /// on the end of a segment so <c>MaxTokens</c> or <c>TokenBudget</c> are not secrets. A secret is never stored as an override and
    /// never shown: the catalog reports only that it is set and where from.
    /// </summary>
    private static readonly string[] SecretEndings =
        ["password", "passphrase", "secret", "token", "apikey", "privatekey", "signingkey", "sharedkey", "credential", "connectionstring"];

    /// <summary>
    /// Sections read before the database layer loads: the database connection itself and the override switch. An
    /// override of them could never apply, so it is refused.
    /// </summary>
    private static readonly string[] BootstrapSections = ["ConnectionStrings", "Postgres", "Settings:DatabaseOverrides"];

    /// <summary>
    /// Sections whose every reader takes the value per use from an options monitor, so an override applies at once.
    /// Each entry was checked reader by reader; every other key needs a restart until it is converted (#264 slice 4).
    /// </summary>
    public static readonly IReadOnlyList<string> LiveSections = ["Resilience", "Review:Credentials"];

    public static bool IsSecret(string key)
    {
        var segments = key.Split(':');
        if (segments[0].Equals("ConnectionStrings", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var segment in segments)
        {
            var bare = segment.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
            if (SecretEndings.Any(ending => bare.EndsWith(ending, StringComparison.OrdinalIgnoreCase))
                || bare.Equals("pat", StringComparison.OrdinalIgnoreCase) || bare.EndsWith("Pat", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static bool IsBootstrap(string key) => BootstrapSections.Any(section => InSection(key, section));

    public static bool IsLive(string key) => LiveSections.Any(section => InSection(key, section));

    /// <summary>Why an override of <paramref name="key"/> cannot apply, or null when it can.</summary>
    public static string? Refusal(string key) =>
        string.IsNullOrWhiteSpace(key) || key.Trim() != key || key.StartsWith(':') || key.EndsWith(':') || key.Contains("::", StringComparison.Ordinal)
            ? "not a configuration key"
            : IsSecret(key)
                ? "a secret: secrets are never stored in the database"
                : IsBootstrap(key)
                    ? "read before the database layer loads"
                    : null;

    private static bool InSection(string key, string section) =>
        key.Equals(section, StringComparison.OrdinalIgnoreCase)
        || key.StartsWith(section + ":", StringComparison.OrdinalIgnoreCase);
}
