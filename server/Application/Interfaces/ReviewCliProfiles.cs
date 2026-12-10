namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #120: how a CLI profile prints its answer.</summary>
public enum CliOutputMode
{
    /// <summary>One JSON result object on stdout (<c>claude -p --output-format json</c>).</summary>
    Json,

    /// <summary>One JSON event per line on stdout (<c>codex exec --json</c>).</summary>
    StreamJson,

    /// <summary>The answer as plain text on stdout.</summary>
    Text,
}

/// <summary>GitHub #120: how a CLI profile keeps the reviewer read-only.</summary>
public enum CliReadOnlyEnforcement
{
    /// <summary>The CLI takes an exact list of built-in tools (Read, Grep, Glob; none for a decision).</summary>
    ToolAllowlist,

    /// <summary>
    /// The CLI cannot name tools, but its sandbox refuses every write (Codex <c>sandbox_mode="read-only"</c>):
    /// the model reads with shell commands the sandbox allows.
    /// </summary>
    ReadOnlySandbox,

    /// <summary>
    /// The CLI denies actions that need approval and does not prompt (<c>--permission-mode dontAsk</c>).
    /// Read tools and the CLI's built-in read-only shell commands still run. This is not a sandbox and not a tool allowlist.
    /// </summary>
    PermissionMode,

    /// <summary>No documented way to keep the CLI read-only: the profile is refused for every one-shot call.</summary>
    None,
}

/// <summary>
/// GitHub #120: one built-in CLI profile for the one-shot transports (reviewers, and the <c>claude-cli</c> decision
/// and completion dialects). The descriptor lives here; the argument template and the output parser for each profile
/// are <c>Infrastructure/Review/CliProfileAdapters</c>. <see cref="Label"/> is how messages name the call
/// (<c>claude -p</c>), <see cref="Provider"/> the reviewer usage's provider, <see cref="DefaultCommand"/> the
/// executable when no <c>Command</c> is configured, and <see cref="ReadOnlyGap"/> why a profile with no read-only
/// enforcement is refused.
/// </summary>
public sealed record ReviewCliProfile(
    string Name,
    string Label,
    string Provider,
    string DefaultCommand,
    CliOutputMode OutputMode,
    CliReadOnlyEnforcement ReadOnly,
    string? ReadOnlyGap = null)
{
    public bool CanRun => ReadOnly != CliReadOnlyEnforcement.None;

    /// <summary>
    /// GitHub #152: the CLI prints its own cost figure (Claude Code's <c>total_cost_usd</c>). A profile that does not (Codex,
    /// Grok) is priced only from <c>Review:Providers:&lt;provider&gt;:Prices</c>, else recorded as <c>unpriced</c>.
    /// </summary>
    public bool ReportsCost { get; init; }
}

/// <summary>
/// The built-in CLI profiles (GitHub #120). <see cref="ClaudeCode"/> is the default, so an instance with no profile
/// configured runs exactly the <c>claude -p</c> it always ran. A name is matched case-insensitively.
/// </summary>
public static class ReviewCliProfiles
{
    public const string ClaudeCodeName = "claude-code";
    public const string CodexName = "codex";
    public const string GrokName = "grok";

    public static readonly ReviewCliProfile ClaudeCode = new(ClaudeCodeName, "claude -p", "claude-cli", "claude",
        CliOutputMode.Json, CliReadOnlyEnforcement.ToolAllowlist) { ReportsCost = true };

    public static readonly ReviewCliProfile Codex = new(CodexName, "codex exec", "codex-cli", "codex",
        CliOutputMode.StreamJson, CliReadOnlyEnforcement.ReadOnlySandbox);

    public static readonly ReviewCliProfile Grok = new(GrokName, "grok -p", "grok-cli", "grok",
        CliOutputMode.StreamJson, CliReadOnlyEnforcement.PermissionMode);

    public static readonly ReviewCliProfile Default = ClaudeCode;

    public static IReadOnlyList<ReviewCliProfile> All { get; } = [ClaudeCode, Codex, Grok];

    public static string KnownNames => string.Join(", ", All.Select(p => $"'{p.Name}'"));

    /// <summary>The profile named <paramref name="name"/>, or null for an unknown name.</summary>
    public static ReviewCliProfile? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : All.FirstOrDefault(p => p.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The profile named <paramref name="name"/>, <see cref="Default"/> for no name; throws <see cref="CliProfileRefusedException"/> for an unknown one.</summary>
    public static ReviewCliProfile Get(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return Default;
        return Find(name) ?? throw new CliProfileRefusedException(name.Trim(),
            $"CLI profile '{name.Trim()}' is not a built-in profile; use one of {KnownNames}.");
    }

    /// <summary>
    /// The profile named <paramref name="name"/> when it can run a read-only one-shot call; otherwise throws
    /// <see cref="CliProfileRefusedException"/> with the reason.
    /// </summary>
    public static ReviewCliProfile RequireReadOnly(string? name)
    {
        var profile = Get(name);
        if (!profile.CanRun)
            throw new CliProfileRefusedException(profile.Name,
                $"CLI profile '{profile.Name}' cannot enforce the read-only reviewer contract: {profile.ReadOnlyGap}. Choose {ClaudeCodeName} or {CodexName}.");
        return profile;
    }

    /// <summary>Null when <paramref name="name"/> is absent or a profile that can run; else the refusal, prefixed with <paramref name="where"/>.</summary>
    public static string? Problem(string where, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        try
        {
            RequireReadOnly(name);
            return null;
        }
        catch (CliProfileRefusedException ex)
        {
            return $"{where}: {ex.Message}";
        }
    }
}

/// <summary>
/// GitHub #120: a CLI profile that is unknown or cannot keep the one-shot call read-only. Raised at startup
/// validation, at run creation and again at run start, before any process is launched.
/// </summary>
public sealed class CliProfileRefusedException(string profile, string message) : Exception(message)
{
    public string Profile { get; } = profile;
}
