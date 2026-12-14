namespace Antiphon.SessionRunner;

/// <summary>
/// GitHub #250: which herdr protocols this runner knows. herdr's <c>ping</c> reports <c>protocol</c>, the version of its
/// private CLI/server wire format: 19 (0.8.0), 20 (0.8.2), then 22 for every 0.9.x release (21 never shipped). It moves
/// while the JSON API Antiphon uses stays compatible (0.8.2 to 0.9.5 only added optional fields), so the runner accepts a
/// range: at least <see cref="HerdrSettings.MinProtocol"/>, with <see cref="Tested"/> the protocols the contract suite
/// (<c>HerdrContractTests</c>, <c>HerdrWireContractTests</c>) has passed against real herdr.
/// </summary>
public static class HerdrProtocols
{
    /// <summary>herdr 0.8.2: <c>pane_closed</c> history is replayed to every new subscriber.</summary>
    public const int V082 = 20;

    /// <summary>
    /// herdr 0.9.0 to 0.9.5: live-only subscriptions, <c>events_lost</c>, <c>ping.capabilities</c>, all handled. Not yet
    /// in <see cref="Tested"/>: the real contract run against 0.9.5 (2026-12-14, 14 of 16 rows green) found that on
    /// Windows <c>pane.process_info</c> lists only the pane shell or the topmost process herdr recognises as an agent,
    /// never another child (a nested shell, an editor, a build). Named-tab placement and launch read that list to tell
    /// a busy pane from an idle one, so they need their own process census first.
    /// </summary>
    public const int V09 = 22;

    /// <summary>The protocols the contract suite has passed against real herdr.</summary>
    public static readonly IReadOnlyList<int> Tested = [V082];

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
