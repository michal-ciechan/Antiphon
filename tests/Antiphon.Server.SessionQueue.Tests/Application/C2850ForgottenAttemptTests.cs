using System.Text.Json;
using Antiphon.Server.Application.Dtos;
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
            h.Runner.SetTranscript(new(h.SessionId, [Record(h, baseline + 1, TranscriptKinds.UserPrompt, Body)], baseline + 1));
        }
        else
            await h.InsertTurnAsync(Body, "done");

        await SweepAtAsync(h, h.Now);

        (await PagesAsync(h)).ShouldBeEmpty();
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
    }

    /// <summary>
    /// Server and runner were restarted together. The runner answers, but has not found the transcript file yet, so an
    /// empty answer proves nothing. When it stays empty for ten minutes, the operator must hear of it all the same.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2850_An_empty_transcript_after_a_restart_proves_nothing(bool found)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        var start = h.Now;
        var baseline = await h.CurrentTranscriptMaxSequenceAsync();
        await SeedAsync(h, start.AddMinutes(-65), baseline: baseline);
        h.Runner.SetTranscript(new(h.SessionId, [], 0));
        for (var minute = 0; minute <= 9; minute += 3)
            await SweepAtAsync(h, start.AddMinutes(minute));
        (await PagesAsync(h)).ShouldBeEmpty();
        (await RowAsync(h)).Status.ShouldBe(QueuedMessageStatus.Sent);

        if (found) h.Runner.SetTranscript(new(h.SessionId, [Record(h, baseline + 1, TranscriptKinds.UserPrompt, Body)], baseline + 1));
        await SweepAtAsync(h, start.AddMinutes(11));

        (await PagesAsync(h)).Count.ShouldBe(found ? 0 : 1);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(found ? DeliveryVerdict.LateConfirmed : DeliveryVerdict.NoTranscriptRecord);
    }

    /// <summary>One look at the session answers for all of them.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2850_Several_forgotten_attempts_of_a_session_get_one_page(bool ends)
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode, alwaysOn: false);
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
            ids.Add(await SeedAsync(h, h.Now.AddMinutes(-65 - i * 60), body: $"forgotten message number {i} for the agent"));

        for (var minute = 0; minute < 3; minute++)
            await SweepAtAsync(h, h.Now.AddMinutes(1));
        if (ends)
        {
            await using var db = BridgeQueueHarness.CreateContext();
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
            await SweepAtAsync(h, h.Now.AddMinutes(1));
        }

        var page = (await PagesAsync(h)).ShouldHaveSingleItem();
        page.Title.ShouldContain("6 messages");
        page.Title.ShouldContain("nothing confirms that they arrived");
        foreach (var id in ids)
            page.Detail.ShouldNotBeNull().ShouldContain(id.ToString("D"));
        if (ends) return;

        // The operator follows the page. The last message is still covered by it.
        foreach (var id in ids.Take(5))
            await h.Queue.CancelAsync(h.SessionId, id, Ct);
        await SweepAtAsync(h, h.Now.AddMinutes(1));
        (await PagesAsync(h)).Count.ShouldBe(1);

        // A message that is lost later is not covered by that page.
        var later = await SeedAsync(h, h.Now.AddMinutes(-61), body: "another message for the agent");
        await SweepAtAsync(h, h.Now.AddMinutes(1));
        (await PagesAsync(h)).Count.ShouldBe(2);
        (await PagesAsync(h)).ShouldContain(a => a.Id == later);
    }

    /// <summary>
    /// A shared page speaks only for the rows that it names. In one case the same sweep parks a third row a moment later. In
    /// the other the server stopped between the parking and the page, and the next one parks a third row before it pages.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2850_A_shared_page_hides_no_other_row(bool stopped)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        var ids = new List<Guid>();
        foreach (var body in new[] { "the first forgotten message", "the second forgotten message" })
            ids.Add(await SeedAsync(h, h.Now.AddMinutes(-65), body: body,
                status: stopped ? QueuedMessageStatus.Pending : QueuedMessageStatus.Sent));
        ids.Add(await SeedAsync(h, h.Now.AddMinutes(-64), body: "a third message for the agent",
            status: stopped ? QueuedMessageStatus.Sent : QueuedMessageStatus.Pending));
        if (stopped)
        {
            var parkedAt = h.Now.AddMinutes(-3);
            await using var db = BridgeQueueHarness.CreateContext();
            await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId && m.Id != ids[2])
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.DeliveryAttempts, 3).SetProperty(m => m.DeliveryVerdictAt, parkedAt)
                    .SetProperty(m => m.DeliveryVerdict, DeliveryVerdict.NoTranscriptRecord));
        }
        else
        {
            h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride = "\n something without a box\n";
            h.Runner.SetTranscript(new(h.SessionId, [], 0));
        }

        var start = h.Now;
        foreach (var minute in new[] { 1, 11, 12, 13, 20 })
            await SweepAtAsync(h, start.AddMinutes(minute));

        var pages = await PagesAsync(h);
        pages.Count.ShouldBe(2);
        foreach (var id in ids)
            pages.Count(p => p.Detail!.Contains(id.ToString("D"))).ShouldBe(1);
    }

    /// <summary>
    /// The page would ask for work that is done or not wanted any more. As Sent the row would block an agent switch, and
    /// nobody could delete it.
    /// </summary>
    [Test, MatrixDataSource]
    public async Task C2850_A_brief_of_a_task_that_is_over_does_not_page(
        [Matrix(AgentTaskStatus.Succeeded, AgentTaskStatus.Canceled, AgentTaskStatus.Working)] AgentTaskStatus status,
        [Matrix(true, false)] bool file)
    {
        await using var h = await CreateAsync(AgentKind.Codex, alwaysOn: false);
        await SeedBriefAsync(h, h.Now.AddMinutes(file ? -12 : -65), status, file ? Pointer() : Body);

        await SweepAtAsync(h, h.Now);
        await SweepAtAsync(h, h.Now.AddMinutes(1));

        var over = status != AgentTaskStatus.Working;
        (await PagesAsync(h)).Count(a => a.Severity >= AlertSeverity.Error).ShouldBe(over ? 0 : 1);
        h.Adapter.Inputs.ShouldBeEmpty();
        if (file) return;
        var row = await RowAsync(h);
        row.Status.ShouldBe(over ? QueuedMessageStatus.Canceled : QueuedMessageStatus.Pending);
        row.CanceledAt.HasValue.ShouldBe(over);
    }

    /// <summary>The record is asked first.</summary>
    [Test]
    public async Task C2850_A_brief_that_arrived_is_not_canceled_when_its_task_is_over()
    {
        await using var h = await CreateAsync(AgentKind.Codex, alwaysOn: false);
        await SeedBriefAsync(h, h.Now.AddMinutes(-65), AgentTaskStatus.Succeeded, Body);
        await h.InsertTurnAsync(Body, "done");

        await SweepAtAsync(h, h.Now);

        var row = await RowAsync(h);
        (row.Status, row.DeliveryVerdict).ShouldBe((QueuedMessageStatus.Sent, DeliveryVerdict.LateConfirmed));
    }

    /// <summary>In Grok one row without a verdict holds back every message behind it.</summary>
    [Test]
    public async Task C2850_In_Grok_a_brief_of_a_task_that_is_over_frees_the_queue()
    {
        await using var h = await CreateAsync(AgentKind.Grok);
        var brief = await SeedBriefAsync(h, h.Now.AddMinutes(-65), AgentTaskStatus.Canceled, Body);
        await SweepAtAsync(h, h.Now);
        await using (var db = BridgeQueueHarness.CreateContext())
            (await db.SessionQueuedMessages.SingleAsync(m => m.Id == brief)).Status.ShouldBe(QueuedMessageStatus.Canceled);

        await h.Queue.EnqueueAsync(h.SessionId, "the next message for the agent", MessageSendMode.WhenIdle, Ct);

        h.Adapter.SubmittedBodies.ShouldBe(["the next message for the agent"]);
    }

    /// <summary>The alert of the 80th second said that the operator must decide. A second one adds nothing.</summary>
    [Test]
    public async Task C2850_An_attempt_that_a_dialog_held_for_an_hour_alerts_once()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        var attempt = h.Now;
        await SeedAsync(h, attempt);
        h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride =
            "\n Do you want to proceed?\n \u276f 1. Yes\n   2. No\n\n Esc to cancel";

        foreach (var minute in new[] { 2, 30, 59, 61, 70 })
            await SweepAtAsync(h, attempt.AddMinutes(minute));

        (await PagesAsync(h)).ShouldHaveSingleItem();
        h.Adapter.Inputs.ShouldBeEmpty();
        var row = await RowAsync(h);
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 3));

        // The dialog is closed. Now a person can send the message.
        h.Adapter.BeforeRenderedSnapshot = null;
        h.Adapter.RenderedScreenOverride = null;
        h.Adapter.PrimeComposer(string.Empty);
        await h.Queue.SendNowAsync(h.SessionId, row.Id, Ct);

        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        (await PagesAsync(h)).Count.ShouldBe(1);
    }

    /// <summary>The alert asked for a decision in the session. When the session ends within the hour, that is news.</summary>
    [Test]
    public async Task C2850_The_alert_about_a_dialog_does_not_hide_the_end_of_the_session()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode, alwaysOn: false);
        var attempt = h.Now;
        await SeedAsync(h, attempt);
        h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride =
            "\n Do you want to proceed?\n \u276f 1. Yes\n   2. No\n\n Esc to cancel";
        await SweepAtAsync(h, attempt.AddMinutes(2));
        (await PagesAsync(h)).ShouldHaveSingleItem();

        await using (var db = BridgeQueueHarness.CreateContext())
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
        await SweepAtAsync(h, attempt.AddMinutes(4));

        (await PagesAsync(h)).ShouldContain(a => a.Title.Contains("was not delivered before session"));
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

    /// <summary>
    /// Attempts of more than a day ago are left as they are, also when the session stops and is resumed. Nobody can say any
    /// more what became of them, and a page for each of them would hide the ones that matter.
    /// </summary>
    [Test, MatrixDataSource]
    public async Task C2850_An_attempt_of_more_than_a_day_ago_stays_as_it_is(
        [Matrix(AgentKind.ClaudeCode, AgentKind.Codex)] AgentKind kind, [Matrix(true, false)] bool alwaysOn,
        [Matrix(true, false)] bool file)
    {
        await using var h = await CreateAsync(kind, alwaysOn);
        var attempt = h.Now.AddHours(-25);
        await SeedAsync(h, attempt, body: file ? Pointer() : Body);

        await SweepAtAsync(h, h.Now);
        await SessionAsync(SessionStatus.Stopped);
        await SweepAtAsync(h, h.Now.AddMinutes(1));
        await SessionAsync(SessionStatus.Running);
        foreach (var minutes in new[] { 1, 11, 50, 61 })
            await SweepAtAsync(h, h.Now.AddMinutes(minutes));

        var row = await RowAsync(h);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBeNull();
        row.DeliveryAttempts.ShouldBe(1);
        row.LastDeliveryStartedAt!.Value.ShouldBe(attempt, TimeSpan.FromMilliseconds(1));
        (await PagesAsync(h)).ShouldBeEmpty();
        h.Adapter.Inputs.ShouldBeEmpty();

        async Task SessionAsync(SessionStatus status)
        {
            var started = h.Now;
            await using var db = BridgeQueueHarness.CreateContext();
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, status).SetProperty(s => s.StartedAt, started));
        }
    }

    /// <summary>
    /// The alert about an unknown delivery comes within the hour after the attempt. One from before or after speaks of
    /// another attempt. A row that has it is not named on the page of the others either.
    /// </summary>
    [Test]
    [Arguments(-5, true)]
    [Arguments(2, false)]
    [Arguments(63, true)]
    public async Task C2850_Only_the_alert_of_this_attempt_replaces_its_page(int minute, bool pages)
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        var attempt = h.Now.AddMinutes(-65);
        var id = await SeedAsync(h, attempt);
        var other = await SeedAsync(h, attempt.AddMinutes(-200), body: "an older message for the agent");
        await using (var db = BridgeQueueHarness.CreateContext())
        {
            db.AgentIncidents.Add(new AgentIncident
            {
                Id = Guid.NewGuid(), AgentId = h.AgentId, SessionId = h.SessionId, CreatedAt = attempt.AddMinutes(minute),
                Kind = AgentIncidentKind.DeliveryTransportFailed, Severity = AlertSeverity.Error,
                Message = "an attempt", FailureReason = "input-delivery-unknown",
            });
            await db.SaveChangesAsync();
        }

        await SweepAtAsync(h, h.Now);
        await SweepAtAsync(h, h.Now.AddMinutes(1));

        var page = (await PagesAsync(h)).ShouldHaveSingleItem();
        page.Detail!.ShouldContain(other.ToString("D"));
        page.Detail!.Contains(id.ToString("D")).ShouldBe(pages);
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

    private static SessionRunnerTranscriptEvent Record(BridgeQueueHarness h, long sequence, string kind, string? text) =>
        new(h.SessionId, sequence, kind, Guid.NewGuid().ToString("N"), null, h.Now, "user", text,
            null, null, null, null, null);

    private static string Box(string text) => $"\n\u203a {text}\n\n  GPT-6.1-Sol medium \u00b7 /test/cwd";

    private static Task<Guid> SeedAsync(BridgeQueueHarness h, DateTime attempt, string body = Body, long? baseline = 2,
        QueuedMessageStatus status = QueuedMessageStatus.Sent, QueuedMessageOrigin origin = QueuedMessageOrigin.Delegation) =>
        h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: baseline, status: status, origin: origin,
            createdAtUtc: attempt, lastDeliveryStartedAt: attempt);

    private static async Task<Guid> SeedBriefAsync(BridgeQueueHarness h, DateTime attempt, AgentTaskStatus status, string body)
    {
        var id = await SeedAsync(h, attempt, body: body);
        var task = await SessionMessageQueueBootWedgeTests.SeedDispatchedTaskAsync(h);
        await using var db = BridgeQueueHarness.CreateContext();
        await db.AgentTasks.Where(t => t.Id == task).ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, status));
        await db.SessionQueuedMessages.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.ExecutionTaskId, task));
        return id;
    }

    private static async Task<BridgeQueueHarness> CreateAsync(AgentKind kind, bool alwaysOn = true)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = alwaysOn,
            TimeProvider = QueueTestClock.SkippingDelays(),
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
        // A test that says otherwise takes this away again.
        await ReadByRunnerAsync(h);
        return h;
    }

    /// <summary>The runner has read the session's transcript file, so what is missing there did not arrive.</summary>
    internal static async Task ReadByRunnerAsync(BridgeQueueHarness h)
    {
        var last = Math.Max(1, await h.CurrentTranscriptMaxSequenceAsync());
        h.Runner.SetTranscript(new(h.SessionId, [Record(h, last, TranscriptKinds.TurnEnd, null)], last));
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
