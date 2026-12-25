namespace Antiphon.Server.Application.Settings;

/// <summary>
/// Idle auto-compaction for Claude sessions (CARD-0082). Global defaults; three per-agent
/// columns on <c>Agent</c> override Enabled / IdleMinutes / ContextPercent when non-null.
/// The context-window ceiling (<c>DefaultContextTokens</c> / <c>ModelOverrides</c>) is NOT
/// duplicated here — it lives on <see cref="ContextWindowSettings"/> (S1), which
/// <see cref="Services.SessionContextUsage"/> already reads for fullness computation. S3's
/// sweep should read the ceiling from there too, not reinvent it on this class.
/// </summary>
public sealed class ContextCompactionSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Minutes since the newest transcript row before an idle session is eligible. 480 = 8 h.</summary>
    public int IdleMinutes { get; set; } = 480;

    /// <summary>Compact when computed context fullness is at least this percent (1–100).</summary>
    public int ContextPercent { get; set; } = 50;

    /// <summary>Do not fire again when a /compact or CompactBoundary exists inside this window.</summary>
    public int CooldownHours { get; set; } = 24;

    /// <summary>How long after a confirmed /compact the (manual) CompactBoundary may take to appear.</summary>
    public int BoundaryTimeoutMinutes { get; set; } = 10;

    /// <summary>
    /// Over-ceiling backstop. At or above this computed fullness percent a session is compacted
    /// even while it is working and without the idle wait: the <c>/compact</c> is queued
    /// <c>WhenIdle</c>, so it is typed only when the current turn ends. 0 disables. Default 100
    /// (the configured context ceiling). Below this percent nothing changes.
    /// </summary>
    public int HardContextPercent { get; set; } = 100;

    /// <summary>
    /// Cooldown that replaces <see cref="CooldownHours"/> for a session at or above
    /// <see cref="HardContextPercent"/>. Kept as a floor so a session that is still over the
    /// ceiling straight after a compact (a wrong ceiling, or something else wrong) cannot loop.
    /// </summary>
    public int HardCooldownMinutes { get; set; } = 120;

    /// <summary>
    /// Per-agent nulls fall through to these globals; a non-null value wins. The three
    /// overridable knobs only — cooldown / timeout / ceiling stay installation-wide.
    /// </summary>
    public ResolvedContextCompaction Resolve(bool? enabled, int? idleMinutes, int? contextPercent) =>
        new(
            enabled ?? Enabled,
            idleMinutes ?? IdleMinutes,
            contextPercent ?? ContextPercent);
}

/// <summary>The three knobs an agent may override, after falling through to the global defaults.</summary>
public sealed record ResolvedContextCompaction(
    bool Enabled,
    int IdleMinutes,
    int ContextPercent);
