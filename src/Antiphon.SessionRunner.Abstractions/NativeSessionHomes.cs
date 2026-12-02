using Antiphon.Agents.Pty;

namespace Antiphon.SessionRunner;

/// <summary>
/// Where the agent CLIs keep their native sessions: <c>GROK_HOME</c> and Claude's projects root. Moved
/// verbatim out of <c>GrokTranscriptTailer</c> and <c>TranscriptTailer</c> (Herdr extraction slice 8),
/// which forward here, so the Herdr pane child and the native resume guard resolve the same homes,
/// including the CARD-0213 test pin, without referencing the runner.
/// </summary>
internal static class NativeSessionHomes
{
    private static readonly AsyncLocal<string?> GrokHomeOverride = new();

    /// <summary>
    /// CARD-0213 test seam: pin <see cref="ResolveGrokHome"/> for this async context without
    /// mutating process-wide <c>GROK_HOME</c> (other suites run in parallel).
    /// </summary>
    internal static IDisposable OverrideGrokHome(string home)
    {
        var previous = GrokHomeOverride.Value;
        GrokHomeOverride.Value = home;
        return new OverrideScope(() => GrokHomeOverride.Value = previous);
    }

    /// <summary>
    /// CARD-0213: <c>GROK_HOME</c> from the launch env, else this process, else <c>~/.grok</c>.
    /// </summary>
    internal static string ResolveGrokHome(IReadOnlyDictionary<string, string>? launchEnv = null)
    {
        if (!string.IsNullOrWhiteSpace(GrokHomeOverride.Value))
            return GrokHomeOverride.Value;

        string? grokHome = null;
        launchEnv?.TryGetValue("GROK_HOME", out grokHome);
        if (string.IsNullOrWhiteSpace(grokHome))
            grokHome = Environment.GetEnvironmentVariable("GROK_HOME");
        if (string.IsNullOrWhiteSpace(grokHome))
            grokHome = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");
        return grokHome;
    }

    private sealed class OverrideScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>
    /// CARD-0213 / CARD-0383: locate <c>{GROK_HOME}/sessions/*/{id:D}/</c> by GUID match.
    /// Forwards to <see cref="GrokNativeSessionStore.TryLocateSessionDirectory"/> so the server
    /// and the runner share one on-disk existence check.
    /// </summary>
    internal static string? TryLocateGrokSessionDirectory(string grokHome, Guid nativeId) =>
        GrokNativeSessionStore.TryLocateSessionDirectory(grokHome, nativeId);

    /// <summary>URL-encoded cwd folder that is the parent of a located session directory.</summary>
    internal static string? EncodedCwdOf(string sessionDirectory)
    {
        var parent = Directory.GetParent(sessionDirectory)?.Name;
        return string.IsNullOrEmpty(parent) ? null : parent;
    }

    /// <summary>
    /// Claude's transcript root is <c>{CLAUDE_CONFIG_DIR}/projects</c>, else <c>~/.claude/projects</c>.
    /// The launch environment is the one the child writes into. Process environment is only the fallback.
    /// </summary>
    internal static string ResolveClaudeProjectsRoot(IReadOnlyDictionary<string, string>? launchEnv)
    {
        string? configDir = null;
        launchEnv?.TryGetValue("CLAUDE_CONFIG_DIR", out configDir);
        if (string.IsNullOrWhiteSpace(configDir))
            configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(configDir))
            configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return Path.Combine(configDir, "projects");
    }
}
