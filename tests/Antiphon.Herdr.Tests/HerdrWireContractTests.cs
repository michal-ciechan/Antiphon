using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// Herdr/Codex extraction slice 17b: the <see cref="FakeHerdrServer"/> quirks that were modelled from one-off
/// measurements (CARD-0162 E2/E5, CARD-0164) and never checked against real herdr since, as contract rows over
/// <see cref="IHerdrContractTarget"/>: the <c>pane_closed</c> replay buffer, the visible-text behaviour production's
/// contentSequence is built on, the missing-pane codes production reads, the subscribe rejection of an unknown pane,
/// and the <c>pane.process_info</c> shape. The fake models each of these from its own state (no per-row scripting),
/// and each row asserts only what production depends on, on both targets, so the first real run either confirms the
/// model or fails naming the drift.
/// Run the real rows the way <see cref="HerdrContractTests"/> says (on a herdr upgrade).
/// <para>
/// Not here, because real herdr cannot be made to produce them on demand: <c>FailMethod(..., "unavailable")</c>
/// (a scripted transport-level refusal), <c>GateMethod</c> (request parking) and <c>TransformResult</c> (malformed
/// results). They stay fake-only injections in the classes that use them.
/// </para>
/// </summary>
[NotInParallel("Headed")]
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public class HerdrWireContractTests
{
    private static readonly TimeSpan SubscriptionWindow = TimeSpan.FromSeconds(3);

    /// <summary>
    /// E5 (CARD-0162): on herdr 0.8.2 every new <c>events.subscribe</c> that asks for <c>pane.closed</c> first receives
    /// the historical <c>pane_closed</c> of a pane closed before it subscribed, and so does the next subscriber. Both
    /// targets record the close themselves: the fake's <c>pane.close</c> appends it to its replay buffer.
    /// GitHub #250: herdr 0.9 (upstream #1270) starts subscriptions live, so there no subscriber is replayed the close,
    /// and a pane closed once the subscription is acknowledged (in the snapshot hook) arrives as a live event. The
    /// event pump relies on neither: it subscribes, then sweeps.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("fake-0.9")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Pane_closed_history_is_replayed_only_by_herdr_08_and_a_close_after_subscribing_streams_live(string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        HerdrContractTargets.AssertTarget(herdr);
        var client = herdr.Client;
        var created = await client.WorkspaceCreateAsync(herdr.Root, "c17b-replay-" + Guid.NewGuid().ToString("N")[..8], cancellationToken);
        var doomed = await client.TabCreateAsync(created.WorkspaceId, herdr.Root, env: null, "doomed", cancellationToken);
        await client.PaneCloseAsync(doomed.InitialPaneId, cancellationToken);
        (await client.PaneListAsync(created.WorkspaceId, cancellationToken))
            .ShouldNotContain(p => p.PaneId == doomed.InitialPaneId, $"[{target}] pane.close removed the pane");

        var replays = target switch
        {
            HerdrContractTargets.Fake => FakeHerdrProfile.V082.ReplaysClosedPanes,
            HerdrContractTargets.Fake09 => FakeHerdrProfile.V095.ReplaysClosedPanes,
            _ when HerdrReleaseSession.Release is { } release => release.Version == "0.8.2",
            _ => herdr.Protocol <= 20,
        };
        foreach (var subscriber in new[] { "first", "second" })
        {
            var events = await CollectAsync(client, [new HerdrSubscription(HerdrEventTypes.PaneClosedSubscribe)],
                e => e.Name == HerdrEventTypes.PaneClosedWire && PaneId(e) == doomed.InitialPaneId, cancellationToken);
            var seen = string.Join(", ", events.Select(e => e.Name + " " + e.Data.GetRawText()));
            if (!replays)
            {
                events.ShouldNotContain(e => e.Name == HerdrEventTypes.PaneClosedWire && PaneId(e) == doomed.InitialPaneId,
                    $"[{target}] protocol {herdr.Protocol} starts subscriptions live: the {subscriber} subscriber is not replayed the earlier close; saw {seen}");
                continue;
            }

            events.ShouldContain(e => e.Name == HerdrEventTypes.PaneClosedWire && PaneId(e) == doomed.InitialPaneId,
                $"[{target}] the {subscriber} subscriber is replayed the historical pane_closed; saw {seen}");
            var replayed = events.First(e => e.Name == HerdrEventTypes.PaneClosedWire && PaneId(e) == doomed.InitialPaneId);
            replayed.Data.GetProperty("workspace_id").GetString().ShouldBe(created.WorkspaceId,
                $"[{target}] the replayed pane_closed names the pane's workspace");
        }

        // The live half is the 0.9 contract (no replay to carry the close); on 0.8.2 the replay half covers it.
        if (replays)
            return;
        var live = await client.TabCreateAsync(created.WorkspaceId, herdr.Root, env: null, "closed-live", cancellationToken);
        var streamed = await CollectAsync(client, [new HerdrSubscription(HerdrEventTypes.PaneClosedSubscribe)],
            e => e.Name == HerdrEventTypes.PaneClosedWire && PaneId(e) == live.InitialPaneId, cancellationToken,
            afterSubscribed: ct => client.PaneCloseAsync(live.InitialPaneId, ct));
        streamed.ShouldContain(e => e.Name == HerdrEventTypes.PaneClosedWire && PaneId(e) == live.InitialPaneId
                                    && e.Data.GetProperty("workspace_id").GetString() == created.WorkspaceId,
            $"[{target}] a pane closed after the subscription was acknowledged streams live; saw "
            + string.Join(", ", streamed.Select(e => e.Name + " " + e.Data.GetRawText())));
    }

    /// <summary>
    /// CARD-0164: herdr's <c>revision</c> is sticky, so production never relies on it moving. It advances its own
    /// contentSequence (HerdrPaneChild.ObserveVisibleText) when the visible text changes. What that needs from herdr:
    /// consecutive visible reads of an idle pane are byte-identical (no spurious advance), and text typed into the
    /// pane reaches the visible screen (the advance happens). Revision itself is not asserted.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Pane_visible_text_is_stable_when_idle_and_changes_when_typed(string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        HerdrContractTargets.AssertTarget(herdr);
        var client = herdr.Client;
        var created = await client.WorkspaceCreateAsync(herdr.Root, "c17b-content-" + Guid.NewGuid().ToString("N")[..8], cancellationToken);
        var paneId = created.RootPane.PaneId;
        var first = await ReadSettledAsync(client, paneId, requireText: herdr.IsReal, cancellationToken);
        var second = await client.PaneReadAsync(paneId, "visible", stripAnsi: true, lines: null, cancellationToken);
        second.Text.ShouldBe(first.Text, $"[{target}] identical consecutive reads of an idle pane are byte-identical");

        var marker = "c17b" + Guid.NewGuid().ToString("N")[..10];
        await client.PaneSendTextAsync(paneId, marker, cancellationToken);
        HerdrPaneReadResult typed = second;
        for (var i = 0; i < 100 && !typed.Text.Contains(marker, StringComparison.Ordinal); i++)
        {
            await Task.Delay(50, cancellationToken);
            typed = await client.PaneReadAsync(paneId, "visible", stripAnsi: true, lines: null, cancellationToken);
        }

        typed.Text.ShouldContain(marker, Case.Sensitive, $"[{target}] typed text reaches the visible screen");
        typed.Text.ShouldNotBe(first.Text, $"[{target}] typed text changes the visible text production sequences");
    }

    /// <summary>
    /// The failures the fake models from its own state (not FailMethod injections). Every row reports its mismatch at
    /// once. Only the codes production reads are asserted: <c>pane.get</c>, <c>pane.process_info</c> and
    /// <c>pane.close</c> on a missing pane must answer <c>pane_not_found</c> or <c>not_found</c>, the set
    /// HerdrPaneChild.IsPaneNotFound and HerdrPaneDisposalService.IsMissing treat as a missing pane. Production reads no
    /// code from the other calls, so those rows assert only that the call fails with a Herdr API error.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Missing_targets_fail_with_the_modelled_error_codes(string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        HerdrContractTargets.AssertTarget(herdr);
        var client = herdr.Client;
        var created = await client.WorkspaceCreateAsync(herdr.Root, "c17b-errors-" + Guid.NewGuid().ToString("N")[..8], cancellationToken);
        var pane = HerdrContractTargets.Unknown(created.RootPane.PaneId);
        var tab = HerdrContractTargets.Unknown(created.Tab.TabId);
        var workspace = HerdrContractTargets.Unknown(created.WorkspaceId);
        string[] missingPane = ["pane_not_found", "not_found"];
        // ProductionReadsCode: production branches on this call's code (IsPaneNotFound / IsMissing).
        var cases = new (string Name, bool ProductionReadsCode, Func<Task> Call)[]
        {
            ("pane.get unknown pane", true, () => client.PaneGetAsync(pane, cancellationToken)),
            ("pane.process_info unknown pane", true, () => client.PaneProcessInfoAsync(pane, cancellationToken)),
            ("pane.close unknown pane", true, () => client.PaneCloseAsync(pane, cancellationToken)),
            ("pane.read unknown pane", false,
                () => client.PaneReadAsync(pane, "visible", stripAnsi: true, lines: null, cancellationToken)),
            ("pane.send_text unknown pane", false, () => client.PaneSendTextAsync(pane, "x", cancellationToken)),
            ("tab.get unknown tab", false, () => client.TabGetAsync(tab, cancellationToken)),
            ("tab.rename unknown tab", false, () => client.TabRenameAsync(tab, "x", cancellationToken)),
            ("tab.close unknown tab", false, () => client.TabCloseAsync(tab, cancellationToken)),
            ("tab.list unknown workspace", false, () => client.TabListAsync(workspace, cancellationToken)),
            ("workspace.get unknown workspace", false, () => client.WorkspaceGetAsync(workspace, cancellationToken)),
            ("agent.rename pane without a live agent", false,
                () => client.AgentRenameAsync(created.RootPane.PaneId, "c17b-name", cancellationToken)),
        };

        var drift = new List<string>();
        foreach (var (name, productionReadsCode, call) in cases)
        {
            try
            {
                await call();
                drift.Add($"{name}: succeeded, expected a Herdr API error");
            }
            catch (HerdrApiException ex)
            {
                if (productionReadsCode && !missingPane.Contains(ex.Code))
                    drift.Add($"{name}: '{ex.Code}' is not a code production reads as a missing pane ({string.Join("/", missingPane)})");
            }
        }

        drift.ShouldBeEmpty($"[{target}] error-code drift between real herdr and FakeHerdrServer:\n" + string.Join("\n", drift));
    }

    /// <summary>
    /// E2 (CARD-0162): an <c>events.subscribe</c> whose status entry names an unknown pane fails the whole call with
    /// <c>pane_not_found</c>, on herdr 0.8.2 under a suffixed request id (<c>&lt;id&gt;:sub:N:probe</c>) and since herdr 0.9.2
    /// under the request's own id (GitHub #250, upstream #4344); HerdrClient accepts both and surfaces it as
    /// <see cref="HerdrApiException"/>, and which HerdrEventPumpService answers with a baseline sweep. The fake rejects
    /// any pane it does not hold, as real herdr does; nothing is scripted (RejectSubscribePaneId is not used here).
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("fake-0.9")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Subscribe_naming_an_unknown_pane_fails_the_whole_call(string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        HerdrContractTargets.AssertTarget(herdr);
        var client = herdr.Client;
        var created = await client.WorkspaceCreateAsync(herdr.Root, "c17b-subscribe-" + Guid.NewGuid().ToString("N")[..8], cancellationToken);
        var unknown = HerdrContractTargets.Unknown(created.RootPane.PaneId);

        var ex = await Should.ThrowAsync<HerdrApiException>(() => CollectAsync(client,
            [
                new HerdrSubscription(HerdrEventTypes.PaneClosedSubscribe),
                new HerdrSubscription(HerdrEventTypes.PaneAgentStatusChangedSubscribe, unknown),
            ],
            _ => false, cancellationToken));
        ex.Code.ShouldBe("pane_not_found", $"[{target}] the subscribe rejection code");
    }

    /// <summary>
    /// The <c>pane.process_info</c> shape production reads: a <c>pane_process_info</c> result with pane_id, a positive
    /// shell_pid and a foreground_processes list; an idle shell has no non-shell foreground process, and a running
    /// child appears as one with a pid, a name and an argv.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Pane_process_info_has_the_shape_production_reads(string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        HerdrContractTargets.AssertTarget(herdr);
        var client = herdr.Client;
        var created = await client.WorkspaceCreateAsync(herdr.Root, "c17b-process-" + Guid.NewGuid().ToString("N")[..8], cancellationToken);
        var paneId = created.RootPane.PaneId;

        var raw = await client.SendRequestAsync("pane.process_info", new { pane_id = paneId }, cancellationToken);
        Console.WriteLine($"[{target}] idle pane.process_info {raw.GetRawText()}");
        raw.GetProperty("type").GetString().ShouldBe("pane_process_info", $"[{target}] result type");
        var info = raw.GetProperty("process_info");
        info.GetProperty("pane_id").GetString().ShouldBe(paneId, $"[{target}] process_info.pane_id");
        info.GetProperty("shell_pid").ValueKind.ShouldBe(JsonValueKind.Number, $"[{target}] process_info.shell_pid");
        info.GetProperty("foreground_processes").ValueKind.ShouldBe(JsonValueKind.Array, $"[{target}] process_info.foreground_processes");

        var idle = await client.PaneProcessInfoAsync(paneId, cancellationToken);
        idle.ShellPid.ShouldNotBeNull().ShouldBeGreaterThan(0, $"[{target}] an idle pane reports its shell pid");
        (idle.ForegroundProcesses ?? []).Where(p => p.Pid != idle.ShellPid)
            .ShouldBeEmpty($"[{target}] an idle shell has no non-shell foreground process");

        // The busy half: the real row is the meaningful one. On the fake, ArrangeForegroundChildAsync scripts the very
        // process_info read back here, so the fake row asserts only the response shape production parses; the values
        // (a stable shell pid, a non-shell child with a pid, a name and an argv) are asserted on the real row only.
        await herdr.ArrangeForegroundChildAsync(paneId, cancellationToken);
        var busyRaw = await client.SendRequestAsync("pane.process_info", new { pane_id = paneId }, cancellationToken);
        Console.WriteLine($"[{target}] busy pane.process_info {busyRaw.GetRawText()}");
        busyRaw.GetProperty("type").GetString().ShouldBe("pane_process_info", $"[{target}] busy result type");
        var busyInfo = busyRaw.GetProperty("process_info");
        busyInfo.GetProperty("pane_id").ValueKind.ShouldBe(JsonValueKind.String, $"[{target}] busy process_info.pane_id");
        busyInfo.GetProperty("shell_pid").ValueKind.ShouldBe(JsonValueKind.Number, $"[{target}] busy process_info.shell_pid");
        var foreground = busyInfo.GetProperty("foreground_processes");
        foreground.ValueKind.ShouldBe(JsonValueKind.Array, $"[{target}] busy process_info.foreground_processes");
        foreach (var entry in foreground.EnumerateArray())
        {
            entry.GetProperty("pid").ValueKind.ShouldBe(JsonValueKind.Number, $"[{target}] foreground_processes[].pid");
            entry.GetProperty("name").ValueKind.ShouldBe(JsonValueKind.String, $"[{target}] foreground_processes[].name");
            entry.GetProperty("argv").ValueKind.ShouldBe(JsonValueKind.Array, $"[{target}] foreground_processes[].argv");
        }

        var busy = await client.PaneProcessInfoAsync(paneId, cancellationToken);
        busy.PaneId.ShouldBe(paneId, $"[{target}] the typed parse of the busy result");
        if (!herdr.IsReal)
            return;

        busy.ShellPid.ShouldBe(idle.ShellPid, $"[{target}] the shell pid is stable while a child runs");
        var children = (busy.ForegroundProcesses ?? []).Where(p => p.Pid != busy.ShellPid).ToList();
        children.ShouldNotBeEmpty($"[{target}] a running child is a non-shell foreground process");
        foreach (var child in children)
        {
            child.Pid.ShouldBeGreaterThan(0, $"[{target}] foreground pid");
            child.Name.ShouldNotBeNullOrWhiteSpace($"[{target}] foreground name");
            child.Argv.ShouldNotBeNull($"[{target}] foreground argv").ShouldNotBeEmpty($"[{target}] foreground argv");
        }
    }

    /// <summary>
    /// Reads until three consecutive visible reads agree on the text. A real shell may still be drawing its prompt, so
    /// the real target also waits for a non-blank screen; the fake's idle screen is empty until something is typed.
    /// </summary>
    private static async Task<HerdrPaneReadResult> ReadSettledAsync(
        HerdrClient client, string paneId, bool requireText, CancellationToken ct)
    {
        var last = await client.PaneReadAsync(paneId, "visible", stripAnsi: true, lines: null, ct);
        var agreeing = 1;
        for (var i = 0; i < 100; i++)
        {
            if (agreeing >= 3 && (!requireText || last.Text.Trim().Length > 0))
                return last;
            await Task.Delay(100, ct);
            var next = await client.PaneReadAsync(paneId, "visible", stripAnsi: true, lines: null, ct);
            agreeing = next.Text == last.Text ? agreeing + 1 : 1;
            last = next;
        }

        return last;
    }

    /// <summary>Opens one subscription and collects events until <paramref name="done"/> matches or the window closes.</summary>
    private static async Task<List<HerdrEvent>> CollectAsync(
        HerdrClient client, IReadOnlyCollection<HerdrSubscription> subscriptions, Func<HerdrEvent, bool> done,
        CancellationToken cancellationToken, Func<CancellationToken, Task>? afterSubscribed = null)
    {
        var events = new List<HerdrEvent>();
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(SubscriptionWindow);
        try
        {
            await foreach (var item in client.SubscribeEventsAsync(subscriptions, window.Token, afterSubscribed))
            {
                events.Add(item);
                if (done(item))
                    break;
            }
        }
        catch (OperationCanceledException) when (window.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The window closed: the caller asserts on what arrived.
        }

        return events;
    }

    private static string? PaneId(HerdrEvent e) =>
        e.Data.ValueKind == JsonValueKind.Object && e.Data.TryGetProperty("pane_id", out var id) ? id.GetString() : null;
}
