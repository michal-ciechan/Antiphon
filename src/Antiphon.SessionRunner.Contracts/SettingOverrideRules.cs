namespace Antiphon.SessionRunner.Contracts;

/// <summary>
/// GitHub #264: the key rules database setting overrides share between the server and its runners: which keys are secrets (never
/// stored, never sent, never shown), which spellings are configuration keys, and, for a runner, which keys an override may not set
/// and which it applies without a restart.
/// </summary>
public static class SettingOverrideRules
{
    /// <summary>The longest override value.</summary>
    public const int MaxValueLength = 4000;

    /// <summary>
    /// Segment endings that mark a secret (<c>GitHub:Token</c>, <c>Llm:ApiKey</c>, <c>WebPush:PrivateKey</c>, <c>GITHUB_TOKEN</c>), matched
    /// on the end of a segment so <c>MaxTokens</c> or <c>TokenBudget</c> are not secrets.
    /// </summary>
    private static readonly string[] SecretEndings =
        ["password", "passphrase", "secret", "token", "apikey", "privatekey", "signingkey", "sharedkey", "credential", "connectionstring"];

    /// <summary>
    /// Sections a runner reads before anything could change them, or that would cut it off from the server: its phone-home link and
    /// state paths, its listener, the build-slot-only mode, and the override switch itself.
    /// </summary>
    public static readonly IReadOnlyList<string> RunnerBootstrapSections =
        ["PhoneHome", "Kestrel", "Urls", "ConnectionStrings", "Settings:DatabaseOverrides", "SessionRunner:BuildSlotsOnly"];

    /// <summary>
    /// Runner keys whose every reader takes the value per use from an options monitor, so an override applies at once. Each was checked
    /// reader by reader; every other runner key applies at its next restart.
    /// </summary>
    public static readonly IReadOnlyList<string> RunnerLiveKeys =
        ["SessionRunner:Herdr:AllowUnverifiedProtocol", "SessionRunner:Herdr:MinProtocol"];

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

    /// <summary>Blank, padded, or with an empty segment: not a configuration key.</summary>
    public static bool IsMalformed(string? key) =>
        string.IsNullOrWhiteSpace(key) || key.Trim() != key || key.StartsWith(':') || key.EndsWith(':')
        || key.Contains("::", StringComparison.Ordinal);

    /// <summary>The key is the section, or one of its keys (whole segments only).</summary>
    public static bool InSection(string key, string section) =>
        key.Equals(section, StringComparison.OrdinalIgnoreCase)
        || key.StartsWith(section + ":", StringComparison.OrdinalIgnoreCase);

    public static bool IsRunnerLive(string key) => RunnerLiveKeys.Any(live => live.Equals(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why a runner override of <paramref name="key"/> cannot apply, or null when it can.</summary>
    public static string? RunnerRefusal(string key) =>
        IsMalformed(key)
            ? "not a configuration key"
            : IsSecret(key)
                ? "a secret: secrets are never stored in the database"
                : RunnerBootstrapSections.Any(section => InSection(key, section))
                    ? "read before a runner could apply it, or it would cut the runner off from the server"
                    : null;
}
