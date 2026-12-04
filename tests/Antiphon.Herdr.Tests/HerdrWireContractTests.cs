using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// Herdr/Codex extraction slice 17b: the <see cref="FakeHerdrServer"/> quirks that were modelled from one-off
/// measurements (CARD-0162 E2/E5, CARD-0164) and never checked against real herdr since, as contract rows over
/// <see cref="IHerdrContractTarget"/>: the <c>pane_closed</c> replay buffer, revision stickiness, the error codes of
/// the failures the fake models from its own state, and the <c>pane.process_info</c> shape. Each row asserts the
/// fake's model on both targets, so the first real run either confirms the model or fails naming the drift.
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
    /// E5 (CARD-0162): every new <c>events.subscribe</c> that asks for <c>pane.closed</c> first receives the
    /// historical <c>pane_closed</c> of a pane closed before it subscribed, and so does the next subscriber.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Pane_closed_history_is_replayed_to_every_new_subscriber(string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        var client = herdr.Client;
        var created = await client.WorkspaceCreateAsync(herdr.Root, "c17b-replay-" + Guid.NewGuid().ToString("N")[..8], cancellationToken);
        var doomed = await client.TabCreateAsync(created.WorkspaceId, herdr.Root, env: null, "doomed", cancellationToken);
        await client.PaneCloseAsync(doomed.InitialPaneId, cancellationToken);
        herdr.ArrangePaneClosedHistory(doomed.InitialPaneId, created.WorkspaceId);
        (await client.PaneListAsync(created.WorkspaceId, cancellationToken))
            .ShouldNotContain(p => p.PaneId == doomed.InitialPaneId, $"[{target}] pane.close removed the pane");

        foreach (var subscriber in new[] { "first", "second" })
        {
            var events = await CollectAsync(client, [new HerdrSubscription(HerdrEventTypes.PaneClosedSubscribe)],
                e => e.Name == HerdrEventTypes.PaneClosedWire && PaneId(e) == doomed.InitialPaneId, cancellationToken);
            events.ShouldContain(e => e.Name == HerdrEventTypes.PaneClosedWire && PaneId(e) == doomed.InitialPaneId,
                $"[{target}] the {subscriber} subscriber is replayed the historical pane_closed; saw "
                + string.Join(", ", events.Select(e => e.Name + " " + e.Data.GetRawText())));
            var replayed = events.First(e => e.Name == HerdrEventTypes.PaneClosedWire && PaneId(e) == doomed.InitialPaneId);
            replayed.Data.GetProperty("workspace_id").GetString().ShouldBe(created.WorkspaceId,
                $"[{target}] the replayed pane_closed names the pane's workspace");
        }
    }

    /// <summary>
    /// CARD-0164: herdr's <c>revision</c> is sticky. Two reads of an idle pane agree on text and revision, pane.get and
    /// pane.read report the same revision, and visible text typed into the composer changes the text but not the
    /// revision (the fake never bumps it on its own). Production must never require revision to move.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Pane_revision_is_sticky_across_reads_and_visible_text_changes(string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        var client = herdr.Client;
        var created = await client.WorkspaceCreateAsync(herdr.Root, "c17b-revision-" + Guid.NewGuid().ToString("N")[..8], cancellationToken);
        var paneId = created.RootPane.PaneId;
        var first = await ReadSettledAsync(client, paneId, requireText: herdr.IsReal, cancellationToken);
        var second = await client.PaneReadAsync(paneId, "visible", stripAnsi: true, lines: null, cancellationToken);
        second.Text.ShouldBe(first.Text, $"[{target}] identical consecutive reads of an idle pane are byte-identical");
        second.Revision.ShouldBe(first.Revision, $"[{target}] identical consecutive reads report the same revision");
        (await client.PaneGetAsync(paneId, cancellationToken)).Revision
            .ShouldBe(first.Revision, $"[{target}] pane.get and pane.read report the same revision");

        var marker = "c17b" + Guid.NewGuid().ToString("N")[..10];
        await client.PaneSendTextAsync(paneId, marker, cancellationToken);
        HerdrPaneReadResult typed = second;
        for (var i = 0; i < 100 && !typed.Text.Contains(marker, StringComparison.Ordinal); i++)
        {
            await Task.Delay(50, cancellationToken);
            typed = await client.PaneReadAsync(paneId, "visible", stripAnsi: true, lines: null, cancellationToken);
        }

        typed.Text.ShouldContain(marker, Case.Sensitive, $"[{target}] typed text reaches the visible screen");
        typed.Revision.ShouldBe(first.Revision,
            $"[{target}] revision stays flat when only the visible text changes (CARD-0164 sticky revision)");
    }

    /// <summary>
    /// The failures the fake models from its own state (not FailMethod injections), with the codes it answers. Real
    /// rows report every mismatch at once. Production treats <c>pane_not_found</c> and <c>not_found</c> alike as a
    /// missing pane (HerdrPaneChild, HerdrPaneDisposalService), so a pane row checks that set first and the exact
    /// fake code second.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Missing_targets_fail_with_the_modelled_error_codes(string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        var client = herdr.Client;
        var created = await client.WorkspaceCreateAsync(herdr.Root, "c17b-errors-" + Guid.NewGuid().ToString("N")[..8], cancellationToken);
        var pane = HerdrContractTargets.Unknown(created.RootPane.PaneId);
        var tab = HerdrContractTargets.Unknown(created.Tab.TabId);
        var workspace = HerdrContractTargets.Unknown(created.WorkspaceId);
        string[] missingPane = ["pane_not_found", "not_found"];
        var cases = new (string Name, string Code, bool PaneMissing, Func<Task> Call)[]
        {
            ("pane.get unknown pane", "not_found", true, () => client.PaneGetAsync(pane, cancellationToken)),
            ("pane.process_info unknown pane", "not_found", true, () => client.PaneProcessInfoAsync(pane, cancellationToken)),
            ("pane.read unknown pane", "not_found", true,
                () => client.PaneReadAsync(pane, "visible", stripAnsi: true, lines: null, cancellationToken)),
            ("pane.send_text unknown pane", "not_found", true, () => client.PaneSendTextAsync(pane, "x", cancellationToken)),
            ("pane.close unknown pane", "not_found", true, () => client.PaneCloseAsync(pane, cancellationToken)),
            ("tab.get unknown tab", "tab_not_found", false, () => client.TabGetAsync(tab, cancellationToken)),
            ("tab.rename unknown tab", "not_found", false, () => client.TabRenameAsync(tab, "x", cancellationToken)),
            ("tab.close unknown tab", "not_found", false, () => client.TabCloseAsync(tab, cancellationToken)),
            ("tab.list unknown workspace", "not_found", false, () => client.TabListAsync(workspace, cancellationToken)),
            ("workspace.get unknown workspace", "not_found", false, () => client.WorkspaceGetAsync(workspace, cancellationToken)),
            ("agent.rename pane without a live agent", "not_found", false,
                () => client.AgentRenameAsync(created.RootPane.PaneId, "c17b-name", cancellationToken)),
        };

        var drift = new List<string>();
        foreach (var (name, code, paneMissing, call) in cases)
        {
            try
            {
                await call();
                drift.Add($"{name}: succeeded, the fake answers '{code}'");
            }
            catch (HerdrApiException ex)
            {
                if (paneMissing && !missingPane.Contains(ex.Code))
                    drift.Add($"{name}: '{ex.Code}' is not a code production reads as a missing pane ({string.Join("/", missingPane)})");
                else if (ex.Code != code)
                    drift.Add($"{name}: '{ex.Code}', the fake answers '{code}'");
            }
        }

        drift.ShouldBeEmpty($"[{target}] error-code drift between real herdr and FakeHerdrServer:\n" + string.Join("\n", drift));
    }

    /// <summary>
    /// E2 (CARD-0162): an <c>events.subscribe</c> whose status entry names an unknown pane fails the whole call with
    /// <c>pane_not_found</c> under a suffixed request id (<c>&lt;id&gt;:sub:N:probe</c>), which HerdrClient surfaces as
    /// <see cref="HerdrApiException"/>. The fake rejects only a pane it is told to (RejectSubscribePaneId).
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Subscribe_naming_an_unknown_pane_fails_the_whole_call(string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        var client = herdr.Client;
        var created = await client.WorkspaceCreateAsync(herdr.Root, "c17b-subscribe-" + Guid.NewGuid().ToString("N")[..8], cancellationToken);
        var unknown = HerdrContractTargets.Unknown(created.RootPane.PaneId);
        herdr.ArrangeUnknownSubscribePane(unknown);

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

        await herdr.ArrangeForegroundChildAsync(paneId, cancellationToken);
        var busy = await client.PaneProcessInfoAsync(paneId, cancellationToken);
        Console.WriteLine($"[{target}] busy pane.process_info {(await client.SendRequestAsync("pane.process_info", new { pane_id = paneId }, cancellationToken)).GetRawText()}");
        busy.PaneId.ShouldBe(paneId);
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
        CancellationToken cancellationToken)
    {
        var events = new List<HerdrEvent>();
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(SubscriptionWindow);
        try
        {
            await foreach (var item in client.SubscribeEventsAsync(subscriptions, window.Token))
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
