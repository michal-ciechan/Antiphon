namespace Antiphon.Server.Application.Settings;

/// <summary>
/// CARD-0822. Fleet-wide live orchestrator instructions file. Restart to change;
/// <c>DelegationSettings</c> stays <c>IOptions</c>.
/// </summary>
public sealed class OrchestratorInstructionsSettings
{
    public const int DefaultMaxBytes = 16_384;
    public const int MinMaxBytes = 4_096;
    public const int MaxMaxBytes = 65_536;
    public const int DefaultSweepSeconds = 60;
    public const int MinSweepSeconds = 10;
    public const int MaxSweepSeconds = 3_600;
    public const int MaxStandingLines = 10;
    public const int MaxStandingLineChars = 300;
    public const int DefaultNotifyActiveWithinMinutes = 60;

    /// <summary>
    /// A settings-changed note goes only to a session active within this many minutes (its newest transcript
    /// row, its start or its resume). An idle seat's prompt cache has expired, so a note would make it re-read its
    /// whole conversation uncached for nothing; the sweep sends it the note after its next activity instead.
    /// 0 or less notifies every recipient however long it has been idle.
    /// </summary>
    public int NotifyActiveWithinMinutes { get; set; } = DefaultNotifyActiveWithinMinutes;

    /// <summary>False disables generation, notices, and the launch env vars together.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Absolute override. Empty uses the platform data root.</summary>
    public string Path { get; set; } = "";

    public int MaxBytes { get; set; } = DefaultMaxBytes;

    public int SweepSeconds { get; set; } = DefaultSweepSeconds;

    public OrchestratorInstructionsNotify Notify { get; set; } = OrchestratorInstructionsNotify.All;

    /// <summary>At most 10 lines of 300 characters. No <c>{{key:</c> placeholders.</summary>
    public List<string> StandingInstructions { get; set; } = [];
}

/// <summary>Who receives a settings-changed note. <see cref="All"/> is the default.</summary>
public enum OrchestratorInstructionsNotify
{
    /// <summary>Standing orchestrators and orchestrator task sessions.</summary>
    All = 0,

    /// <summary>Standing orchestrators only.</summary>
    Standing = 1,

    /// <summary>Write the file; queue no note.</summary>
    Off = 2,
}
