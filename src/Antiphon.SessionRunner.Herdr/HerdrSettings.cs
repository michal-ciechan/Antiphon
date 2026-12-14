namespace Antiphon.SessionRunner;

/// <summary>
/// Configuration for the optional, operator-run Herdr backend.  The switch stays off until a
/// later launch-path slice deliberately opts a session into Herdr.
/// </summary>
public sealed class HerdrSettings
{
    /// <summary>Enables callers to contact an operator-run Herdr instance. Defaults off.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Explicit named session. This has the same precedence as Herdr's <c>--session</c> option,
    /// before <c>HERDR_SOCKET_PATH</c> and <c>HERDR_SESSION</c>.
    /// </summary>
    public string? Session { get; set; }

    /// <summary>Explicit native endpoint for this runner instance. Overrides session and environment discovery.</summary>
    public string? SocketPath { get; set; }

    /// <summary>Bound on opening a local connection to Herdr.</summary>
    public int ConnectTimeoutMs { get; set; } = 5_000;

    /// <summary>
    /// CARD-1365: bound on one pane.read served by GET /sessions/{id}/snapshot and the phone-home
    /// Snapshot operation. A read that exceeds it answers 503 herdr_unreachable; the mirror is never
    /// substituted. Floor 250 ms. Keep it inside the server's AgentSession:RunnerLiveReadTimeoutMs.
    /// </summary>
    public int PaneReadTimeoutMs { get; set; } = 3_000;

    /// <summary>
    /// GitHub #250: the oldest herdr protocol this runner accepts; 20 is herdr 0.8.2. herdr's <c>protocol</c> versions its
    /// private CLI/server wire format, which moves while the JSON API stays compatible, so it is a floor, not an exact
    /// match (<see cref="HerdrProtocols"/>). An older herdr is refused with <see cref="HerdrProtocolMismatchException"/>.
    /// </summary>
    public int MinProtocol { get; set; } = HerdrProtocols.V082;

    /// <summary>
    /// GitHub #250: what the runner does with a herdr at or above <see cref="MinProtocol"/> whose protocol the contract suite
    /// has not passed against (<see cref="HerdrProtocols.Tested"/>). <see cref="HerdrUntestedProtocolMode.Refuse"/> (the
    /// default) refuses it like an older herdr: a protocol bump can change behaviour the JSON schema does not show, as 0.9's
    /// <c>pane.process_info</c> did. <see cref="HerdrUntestedProtocolMode.Warn"/> tries it anyway and logs warnings;
    /// <see cref="HerdrUntestedProtocolMode.Allow"/> overrides the check and uses it as if it were tested.
    /// </summary>
    public HerdrUntestedProtocolMode UntestedProtocol { get; set; } = HerdrUntestedProtocolMode.Refuse;

    /// <summary>
    /// CARD-0162: lower bound (seconds) for the event-pump reconnect backoff after a dropped
    /// stream. Doubles up to <see cref="EventsReconnectMaxSeconds"/>.
    /// </summary>
    public int EventsReconnectMinSeconds { get; set; } = 1;

    /// <summary>CARD-0162: upper bound (seconds) for the event-pump reconnect backoff.</summary>
    public int EventsReconnectMaxSeconds { get; set; } = 30;
    public int LabelFollowCooldownMinutes { get; set; } = 60;
    public int LabelFollowObservationTimeoutSeconds { get; set; } = 10;

    public void ValidateLabelFollow()
    {
        var failures = new List<string>();
        if (LabelFollowCooldownMinutes <= 0) failures.Add("LabelFollowCooldownMinutes must be positive.");
        if (LabelFollowObservationTimeoutSeconds <= 0) failures.Add("LabelFollowObservationTimeoutSeconds must be positive.");
        if (failures.Count != 0)
            throw new Microsoft.Extensions.Options.OptionsValidationException(nameof(HerdrSettings), typeof(HerdrSettings), failures);
    }

    /// <summary>
    /// CARD-0187: bound on polling <c>pane.get.agent</c> after typing the launch script, until
    /// herdr's passive detection reports the expected kind. Default 60 s (K1 4.4 s, K5 under 10 s;
    /// CARD-0195's Codex MCP boot is the outlier and is measured by S3/K9).
    /// </summary>
    public int LaunchDetectTimeoutMs { get; set; } = 60_000;

    /// <summary>
    /// CARD-0224: last-pane records older than this many days are pruned during herdr adoption.
    /// Default 7. A last-pane whose pane is unknown at the next launch is deleted then, regardless.
    /// </summary>
    public int LastPaneRetentionDays { get; set; } = 7;

    /// <summary>CARD-0163: display-only transcript-state labels pushed to live herdr panes.</summary>
    public HerdrStatusPushSettings StatusPush { get; set; } = new();
}

public sealed class HerdrStatusPushSettings
{
    public bool Enabled { get; set; } = true;
    public int DebounceMs { get; set; } = 500;
    public int HeartbeatSeconds { get; set; } = 300;
    public int TtlSeconds { get; set; } = 900;
    public int ExitClearTimeoutMs { get; set; } = 2_000;
}

/// <summary>GitHub #250: <see cref="HerdrSettings.UntestedProtocol"/>, for a herdr protocol not in <see cref="HerdrProtocols.Tested"/>.</summary>
public enum HerdrUntestedProtocolMode
{
    /// <summary>Refuse it with <see cref="HerdrProtocolMismatchException"/>, like a herdr older than <see cref="HerdrSettings.MinProtocol"/>.</summary>
    Refuse,

    /// <summary>
    /// Try it anyway, with warnings: one on every connect (each launch, attach, inspect, placement check, restart check and
    /// event subscription names the untested protocol), and one per pane the first time <c>pane.process_info</c> lists at most
    /// one process there, the shape that hid busy panes on herdr 0.9.
    /// </summary>
    Warn,

    /// <summary>Override the check: use it as if it were tested, with one information line per herdr version.</summary>
    Allow,
}
