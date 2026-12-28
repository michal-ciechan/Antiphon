using System.Text.Json;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The server ended after it had stored an attempt. Whether the message was typed is unknown. When nobody looks at the
/// attempt within the hour (CARD-2850), or no copy may follow it (CARD-2844), a person must hear of it, once.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2850ForgottenAttemptTests
{
    private const string Body = "the brief that the server was about to type";
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Test]
    [Arguments(AgentKind.Codex, 65, true, QueuedMessageOrigin.Delegation)]
    [Arguments(AgentKind.Codex, 200, true, QueuedMessageOrigin.Delegation)]
    [Arguments(AgentKind.ClaudeCode, 65, true, QueuedMessageOrigin.Delegation)]
    [Arguments(AgentKind.Codex, 65, false, QueuedMessageOrigin.Ui)]
    public async Task C2850_An_attempt_that_nobody_looked_at_pages_once(
        AgentKind kind, int age, bool alwaysOn, QueuedMessageOrigin origin)
    {
        await using var h = await CreateAsync(kind, alwaysOn);
        var attempt = h.Now.AddMinutes(-age);
        var id = await SeedAsync(h, attempt, origin: origin);

        for (var minute = 0; minute < 3; minute++)
            await SweepAtAsync(h, attempt.AddMinutes(age + minute));

        h.Adapter.Inputs.ShouldBeEmpty("it may have arrived an hour ago");
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        var page = (await PagesAsync(h)).ShouldHaveSingleItem();
        page.Severity.ShouldBe(AlertSeverity.Error);
        page.Title.ShouldContain("nothing confirms that it arrived. It is parked. Look at the session first");

        // What the page proposes works.
        await h.Queue.RequireSendNowAsync(h.SessionId, id, Ct);
        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    /// <summary>It did arrive, and the agent worked on it while the server was away.</summary>
    [Test]
    [Arguments(AgentKind.Codex, false)]
    [Arguments(AgentKind.ClaudeCode, false)]
    [Arguments(AgentKind.Codex, true)]
    public async Task C2850_An_attempt_with_a_record_does_not_page(AgentKind kind, bool onlyInTheRunner)
    {
        await using var h = await CreateAsync(kind);
        var attempt = h.Now.AddMinutes(-65);
        var baseline = await h.CurrentTranscriptMaxSequenceAsync();
        await SeedAsync(h, attempt, baseline: baseline);
        if (onlyInTheRunner)
        {
            // The runner is not connected in the first pass after the start of the server.
            h.Runner.TranscriptPull = (_, _) => throw new HttpRequestException("not connected yet");
            await SweepAtAsync(h, h.Now);
            (await PagesAsync(h)).ShouldBeEmpty();
            h.Runner.TranscriptPull = null;
            h.Runner.SetTranscript(new(h.SessionId, [new(h.SessionId, baseline + 1, TranscriptKinds.UserPrompt,
                Guid.NewGuid().ToString("N"), null, attempt.AddSeconds(1), "user", Body, null, null, null, null, null)], baseline + 1));
        }
        else
            await h.InsertTurnAsync(Body, "done");

        await SweepAtAsync(h, h.Now);

        (await PagesAsync(h)).ShouldBeEmpty();
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
    }

    /// <summary>A correction can wait in Claude for the end of a turn of more than an hour.</summary>
    [Test]
    public async Task C2850_During_a_turn_nobody_is_paged()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        var attempt = h.Now.AddMinutes(-65);
        await SeedAsync(h, attempt);
        await h.MarkWorkingAsync();
        await SweepAtAsync(h, h.Now);
        (await PagesAsync(h)).ShouldBeEmpty();
        (await RowAsync(h)).Status.ShouldBe(QueuedMessageStatus.Sent);

        await h.MarkIdleAsync();
        await SweepAtAsync(h, h.Now);

        (await PagesAsync(h)).Count.ShouldBe(1);
    }

    /// <summary>The supervisor revives this session, and the queue then goes on.</summary>
    [Test]
    public async Task C2850_An_attempt_in_a_session_that_is_not_running_waits_for_it()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        await SeedAsync(h, h.Now.AddMinutes(-65));
        await using (var db = BridgeQueueHarness.CreateContext())
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));

        await SweepAtAsync(h, h.Now);

        (await RowAsync(h)).Status.ShouldBe(QueuedMessageStatus.Sent);
        (await PagesAsync(h)).ShouldBeEmpty();
    }

    /// <summary>These have an owner of their own, which tells the operator or decides.</summary>
    [Test]
    [Arguments("grok")]
    [Arguments("maintenance")]
    [Arguments("rules")]
    [Arguments("resume-note")]
    [Arguments("auto-compact")]
    public async Task C2850_An_attempt_with_another_owner_is_left_alone(string row)
    {
        await using var h = await CreateAsync(row == "grok" ? AgentKind.Grok : AgentKind.ClaudeCode);
        var attempt = h.Now.AddMinutes(-65);
        var id = await SeedAsync(h, attempt, origin: row switch
        {
            "resume-note" => QueuedMessageOrigin.System,
            "auto-compact" => QueuedMessageOrigin.Supervision,
            _ => QueuedMessageOrigin.Delegation,
        });
        await using (var db = BridgeQueueHarness.CreateContext())
        {
            var saved = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            if (row == "maintenance") saved.MaintenanceKind = RemoteControlMaintenanceKind.AutomaticArm;
            if (row == "rules") saved.RulesRefreshKey = "refresh:test";
            if (row == "resume-note") saved.RuntimeActionKey = "standing-resume-note:test";
            await db.SaveChangesAsync();
        }

        await SweepAtAsync(h, h.Now);

        (await RowAsync(h)).Status.ShouldBe(QueuedMessageStatus.Sent);
        (await PagesAsync(h)).Count(a => a.Id == id).ShouldBe(0);
        if (row == "grok") (await PagesAsync(h)).ShouldHaveSingleItem().Severity.ShouldBe(AlertSeverity.Error);
    }

    /// <summary>
    /// The server comes back every eight minutes, so no server looks for ten minutes. After an hour two minutes are enough.
    /// </summary>
    [Test]
    [Arguments(QueuedMessageStatus.Sent)]
    [Arguments(QueuedMessageStatus.Pending)]
    public async Task C2850_A_server_that_restarts_all_the_time_still_pages(QueuedMessageStatus status)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        var attempt = h.Now;
        await SeedAsync(h, attempt, status: status);
        h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride = "\n  Starting...\n";
        var queue = h.Queue;

        for (var minute = 2; minute <= 80; minute++)
        {
            Advance(h, attempt.AddMinutes(minute));
            if (minute % 8 == 0) queue = ActivatorUtilities.CreateInstance<SessionMessageQueueService>(h.Provider);
            await queue.FlushStrandedQueuesAsync(Ct);
            if (minute < 60) (await PagesAsync(h)).ShouldBeEmpty($"minute {minute}");
        }

        (await PagesAsync(h)).ShouldHaveSingleItem();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    /// <summary>Control. A server that has just come back gives the box its two minutes, also after more than an hour.</summary>
    [Test]
    public async Task C2850_A_box_that_appears_soon_after_the_start_gets_the_brief()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        var attempt = h.Now.AddMinutes(-65);
        await SeedAsync(h, attempt, status: QueuedMessageStatus.Pending);
        h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride = h.Now < attempt.AddMinutes(66.5)
            ? "\n  Starting...\n" : Box(h.Adapter.ComposerText);

        await SweepAtAsync(h, attempt.AddMinutes(65));
        await SweepAtAsync(h, attempt.AddMinutes(66));
        await SweepAtAsync(h, attempt.AddMinutes(66.75));

        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        (await PagesAsync(h)).ShouldBeEmpty();
    }

    /// <summary>
    /// CARD-2844. A running Codex gets no second copy of a brief that names a file, because an empty box does not prove that
    /// nothing is on its way (CARD-1521). So the brief waits for a new process, and a person must hear of it.
    /// </summary>
    [Test]
    [Arguments(2, true)]
    [Arguments(2, false)]
    [Arguments(65, true)]
    public async Task C2844_A_file_brief_that_gets_no_second_copy_pages_once(int serverBack, bool alwaysOn)
    {
        await using var h = await CreateAsync(AgentKind.Codex, alwaysOn);
        var body = Pointer();
        var attempt = h.Now.AddMinutes(-serverBack);
        await SeedAsync(h, attempt, body: body);
        for (var minute = serverBack; minute <= 9; minute++)
            await SweepAtAsync(h, attempt.AddMinutes(minute));
        if (serverBack < 9) (await PagesAsync(h)).Count(a => a.Severity >= AlertSeverity.Error).ShouldBe(0);

        await SweepAtAsync(h, attempt.AddMinutes(serverBack + 11));
        await SweepAtAsync(h, attempt.AddMinutes(serverBack + 12));

        h.Adapter.Inputs.ShouldBeEmpty();
        var page = (await PagesAsync(h)).Where(a => a.Severity >= AlertSeverity.Error).ShouldHaveSingleItem();
        page.Title.ShouldContain("nothing confirms that it arrived");
        page.Title.ShouldContain(alwaysOn ? "restart the session" : "start the task again");
        page.Detail.ShouldNotBeNull().ShouldNotContain("send-now");
        if (!alwaysOn) return;

        // What the page proposes works.
        await using (var db = BridgeQueueHarness.CreateContext())
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, h.Now));
        await SweepAtAsync(h, h.Now);
        h.Adapter.SubmittedBodies.ShouldBe([body]);
    }

    /// <summary>Control. The turn may be that of the brief, and a new process gets the brief again.</summary>
    [Test]
    [Arguments("turn")]
    [Arguments("new-process")]
    public async Task C2844_A_file_brief_that_may_still_arrive_does_not_page(string because)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        await SeedAsync(h, h.Now.AddMinutes(-11), body: Pointer(), status: QueuedMessageStatus.Pending);
        if (because == "turn")
            await h.MarkWorkingAsync();
        else
            await using (var db = BridgeQueueHarness.CreateContext())
                await db.AgentSessions.Where(s => s.Id == h.SessionId)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, h.Now));

        await h.Queue.PageLostDeliveriesAsync(null, Ct);

        (await PagesAsync(h)).ShouldBeEmpty();
    }

    private static string Pointer()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, ".antiphon/fixtures/card-1521/partial-boot-pointers.approved.json");
            if (!File.Exists(path)) continue;
            using var fixture = JsonDocument.Parse(File.ReadAllText(path));
            return fixture.RootElement.GetProperty("pointer").GetString()!;
        }
        throw new FileNotFoundException("CARD-1521 approved capture fixture");
    }

    private static string Box(string text) => $"\n\u203a {text}\n\n  GPT-6.1-Sol medium \u00b7 /test/cwd";

    private static Task<Guid> SeedAsync(BridgeQueueHarness h, DateTime attempt, string body = Body, long? baseline = 2,
        QueuedMessageStatus status = QueuedMessageStatus.Sent, QueuedMessageOrigin origin = QueuedMessageOrigin.Delegation) =>
        h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: baseline, status: status, origin: origin,
            createdAtUtc: attempt, lastDeliveryStartedAt: attempt);

    private static async Task<BridgeQueueHarness> CreateAsync(AgentKind kind, bool alwaysOn = true)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = alwaysOn,
            TimeProvider = QueueTestClock.Advancing(20),
            ConfigureDeliveryVerification = v =>
            {
                v.PollIntervalMs = 500;
                v.TranscriptConfirmTimeoutSeconds = 30;
                v.ReEnterIntervalSeconds = 7;
                v.PostFailureConfirmGraceSeconds = 20;
            },
        });
        if (kind != AgentKind.ClaudeCode)
        {
            h.Adapter.DialogGuardEnabled = h.Adapter.ClaudeComposerChrome = false;
            h.Adapter.RenderedScreenIncludesComposer = true;
            h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride = Box(h.Adapter.ComposerText);
        }
        await using var db = BridgeQueueHarness.CreateContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.AgentKind, kind).SetProperty(s => s.GrokRulesState, GrokRulesState.Ready));
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }

    private static void Advance(BridgeQueueHarness h, DateTime at)
    {
        if (at > h.Now)
            ((ScaledTimeProvider)h.Clock).Advance(at - h.Now);
    }

    private static async Task SweepAtAsync(BridgeQueueHarness h, DateTime at)
    {
        Advance(h, at);
        await h.Queue.FlushStrandedQueuesAsync(Ct);
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
    }

    private static async Task<List<Alert>> PagesAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.Alerts.AsNoTracking().Where(a => a.SessionId == h.SessionId).ToListAsync();
    }
}
