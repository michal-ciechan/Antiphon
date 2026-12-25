namespace Antiphon.SessionRunner;

/// <summary>
/// GitHub #250, #263: which herdr protocols this runner knows. herdr's <c>ping</c> reports <c>protocol</c>, the version of
/// its private CLI/server wire format: 19 (0.8.0), 20 (0.8.2), then 22 for every 0.9.x release (21 never shipped). It
/// moves while the JSON API Antiphon uses stays compatible (0.8.2 to 0.9.5 only added optional fields), so the runner
/// accepts a range: at least <see cref="HerdrSettings.MinProtocol"/>, verified from <see cref="OldestVerified"/> to
/// <see cref="NewestVerified"/> by the contract suite (<c>HerdrContractTests</c>, <c>HerdrWireContractTests</c>). A newer
/// protocol follows <see cref="HerdrSettings.AllowUnverifiedProtocol"/>.
/// </summary>
public static class HerdrProtocols
{
    /// <summary>herdr 0.8.2: <c>pane_closed</c> history is replayed to every new subscriber.</summary>
    public const int V082 = 20;

    /// <summary>
    /// herdr 0.9.0 to 0.9.5: live-only subscriptions, <c>events_lost</c>, <c>ping.capabilities</c>, all handled. On Windows
    /// <c>pane.process_info</c> lists one process per pane (the topmost process herdr recognises as an agent, else the pane
    /// shell), as 0.8.2's source already did; <see cref="HerdrClient.PaneProcessInfoAsync"/> adds the shell's other
    /// children from its own census (GitHub #263).
    /// </summary>
    public const int V09 = 22;

    /// <summary>The oldest protocol the contract suite has passed against real herdr.</summary>
    public const int OldestVerified = V082;

    /// <summary>The newest protocol the contract suite has passed against real herdr. Raise it after a green real run.</summary>
    public const int NewestVerified = V09;

    /// <summary>Whether <paramref name="protocol"/> is in the verified range.</summary>
    public static bool IsVerified(int protocol) => protocol is >= OldestVerified and <= NewestVerified;

    /// <summary>The verified range for messages, <c>20-22</c>.</summary>
    public static string VerifiedRange => $"{OldestVerified}-{NewestVerified}";

    /// <summary>
    /// The protocols explicit leftover-pane disposal (CARD-0461) is verified against: its best-effort guard was
    /// measured live on stock herdr 0.8.2 (<c>HerdrPaneDisposalGuardedLiveTests</c>). Any other protocol refuses
    /// with <c>GuardUnavailable</c>, so only that action is disabled.
    /// </summary>
    public static readonly IReadOnlyList<int> DisposalVerified = [V082];

    /// <summary>
    /// Whether a new <c>events.subscribe</c> first receives retained <c>pane_closed</c> history. herdr 0.9.0
    /// (upstream #1270) starts subscriptions with live events only; the event pump subscribes before its baseline
    /// sweep, so it is correct either way and never relies on this.
    /// </summary>
    public static bool ReplaysClosedPanes(int protocol) => protocol <= V082;
}
