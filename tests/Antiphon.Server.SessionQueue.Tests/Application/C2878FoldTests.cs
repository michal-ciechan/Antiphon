using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.C2878PruneTests;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2878: a session that got nothing for days starts again. One line takes the place of Antiphon's old notes, once per
/// generation; what a person wrote and what still needs an answer is typed.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class C2878FoldTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Test]
    [Timeout(120_000)]
    public async Task C2878_Two_thousand_old_notes_become_one_line_and_people_are_still_heard(CancellationToken ct)
    {
        var commands = new FullCommandCounter();
        await using var h = await CreateAsync(o => o.AddInterceptors(commands));
        var restart = await RestartAsync(h);
        var read = await TaskAsync(h, AgentTaskStatus.Succeeded, null);
        var asking = await TaskAsync(h, AgentTaskStatus.Blocked, null);
        var unread = new List<Guid>();
        for (var n = 0; n < 25; n++) unread.Add(await TaskAsync(h, n == 3 ? AgentTaskStatus.Failed : AgentTaskStatus.Succeeded, null));
        await using (var db = h.CreateObserverContext())
        {
            foreach (var task in await db.AgentTasks.Where(t => t.ParentSessionId == h.SessionId).ToListAsync(ct))
            {
                task.CompletedAt = restart.AddDays(-2).AddMinutes(unread.IndexOf(task.Id));
                task.Result = task.Status == AgentTaskStatus.Failed ? null : "a report";
                if (task.Id != read) continue;
                (task.ReceivedReportCompletedAt, task.ReceivedReportSessionId) = (task.CompletedAt, h.SessionId);
            }
            db.SessionQueuedMessages.AddRange(Enumerable.Range(1, 2_000).Select(n => Old(h, restart, n,
                n <= 25 ? QueuedMessageOrigin.Delegation : n % 3 == 0 ? QueuedMessageOrigin.System
                    : n % 3 == 1 ? QueuedMessageOrigin.Check : QueuedMessageOrigin.Delegation,
                m => m.SourceTaskId = n <= 25 ? unread[n - 1] : m.Origin == QueuedMessageOrigin.Delegation ? read : null)));
            await db.SaveChangesAsync(ct);
        }
        var person = await RowAsync(h, QueuedMessageOrigin.Ui, Shape(restart, "a person's question"));
        var question = await RowAsync(h, QueuedMessageOrigin.Delegation, m => { Shape(restart, "may I delete it?")(m); m.SourceTaskId = asking; });
        var refused = await LandRowAsync(h, read, LandNotificationKind.Outcome, AgentTaskEventType.LandRefused);
        var landing = await LandRowAsync(h, asking, LandNotificationKind.Held, AgentTaskEventType.LandRequested, waits: true);
        var rules = await RowAsync(h, QueuedMessageOrigin.System, Shape(restart, ChannelPreamble.PolicyDriftNotifyBody("AGENTS.md")));
        var young = await RowAsync(h, QueuedMessageOrigin.System, m => { Shape(restart, "a young note")(m); m.CreatedAt = restart.AddHours(-23); });
        await using (var db = h.CreateObserverContext())
            foreach (var (id, body) in new[] { (refused, "the landing was refused"), (landing, "the landing is held") })
                await db.SessionQueuedMessages.Where(m => m.Id == id).ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Body, body).SetProperty(m => m.CreatedAt, restart.AddDays(-2)), ct);
        commands.Reset();

        await h.Queue.FlushSessionAsync(h.SessionId, ct);

        commands.Total.ShouldBeLessThan(120, "the notes are not folded one by one");
        var line = await LineAsync(h);
        var newest = Enumerable.Reverse(unread).Select(DelegationReportFormatter.Short).ToList();
        line.Body.ShouldBe($"[older notes] 2000 note(s) that waited since before this session was started again on {restart:yyyy-MM-dd HH:mm} UTC "
            + "were not typed, because they were older than 24 hours: 658 check(s), 684 task note(s), 658 system note(s). "
            + $"25 task(s) among them ended and nobody has read the result, newest first: {string.Join(", ", newest.Take(20))} and 5 more; "
            + "all of them: scripts/antiphon delegate inbox --canceled --unread. One result: scripts/antiphon delegate status <id>. "
            + "Every note that was not typed: scripts/antiphon delegate inbox --canceled.");
        var after = await StatusesAsync(h);
        after.Values.Count(s => s == QueuedMessageStatus.Canceled).ShouldBe(2_000);
        foreach (var kept in new[] { person, question, refused, landing, rules, young, line.Id }) after[kept].ShouldNotBe(QueuedMessageStatus.Canceled);

        for (var n = 0; n < 12 && (await StatusesAsync(h)).Values.Any(s => s == QueuedMessageStatus.Pending); n++)
            await h.Queue.FlushSessionAsync(h.SessionId, ct);
        (await StatusesAsync(h)).Values.ShouldAllBe(s => s == QueuedMessageStatus.Canceled || s == QueuedMessageStatus.Sent);
        h.Adapter.SubmittedBodies.Count(b => b.Contains("a person's question")).ShouldBe(1, "it was typed again");
        var typed = string.Join("\n", h.Adapter.SubmittedBodies);
        typed.ShouldNotContain(Text, customMessage: "an old note was typed");
        foreach (var body in new[] { "a person's question", "may I delete it?", "the landing was refused",
                     "the landing is held", "your standing instructions changed", "a young note", "[older notes]" }) typed.ShouldContain(body);

        var canceled = await h.Queue.ListCanceledNotesAsync(h.SessionId, 0, 100, ct);
        canceled.Messages[0].Record.ShouldBe($"queue-prune; session={h.SessionId:D}; 2000 waiting note(s) canceled by Antiphon. "
            + $"Reason: older than 24 hours when the session was started again at {restart:O}");
        (await h.Queue.ListCanceledNotesAsync(h.SessionId, 0, 100, ct, unread: true)).Messages.Select(m => m.SourceTaskId)
            .ShouldBe(unread.Select(id => (Guid?)id));
        await using var after2 = h.CreateObserverContext();
        (await new CallerWakeStore(after2).ListOwedReportsAsync(h.Now, h.Now.AddDays(-30), h.SessionId, ct)).Ids
            .ShouldContain(unread[0], "the caller's wake still owes the result");
        await after2.AgentTasks.Where(t => t.Id == unread[0]).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.ReceivedReportCompletedAt, t => t.CompletedAt).SetProperty(t => t.ReceivedReportSessionId, h.SessionId), ct);
        (await h.Queue.ListCanceledNotesAsync(h.SessionId, 0, 100, ct, unread: true)).Messages.Count.ShouldBe(24, "one was read");
    }

    /// <summary>Nothing is folded unless old notes were withheld in an earlier generation.</summary>
    [Test]
    [Arguments("a row was withheld", 24, true)]
    [Arguments("only the alert says so", 24, true)]
    [Arguments("nothing was withheld", 24, false)]
    [Arguments("the runner adopted the same process again", 24, false)]
    [Arguments("the alert is from this generation", 24, false)]
    [Arguments("the setting is 0", 0, false)]
    [Arguments("the bound is longer", 72, false)]
    public async Task C2878_Only_old_withheld_notes_are_folded(string situation, int hours, bool folded)
    {
        await using var h = await CreateAsync(hours: hours);
        var restart = await RestartAsync(h);
        await RowAsync(h, QueuedMessageOrigin.System, m =>
        {
            Shape(restart, "first old note")(m);
            m.FirstWithheldAt = situation switch
            {
                "a row was withheld" or "the setting is 0" or "the bound is longer" => restart.AddDays(-1),
                "the runner adopted the same process again" => restart.AddHours(1),
                _ => null,
            };
        });
        await RowAsync(h, QueuedMessageOrigin.Check, m => { Shape(restart, "second old note")(m); m.FirstWithheldAt = null; });
        if (situation.Contains("alert"))
        {
            await using var db = h.CreateObserverContext();
            db.Alerts.Add(new Alert
            {
                Id = Guid.NewGuid(), Severity = AlertSeverity.Error, Source = "supervisor", Title = "deaf", SessionId = h.SessionId,
                DedupKey = DeafSession.AlertKeyPrefix + Guid.NewGuid(),
                CreatedAt = restart.AddHours(situation.StartsWith("only") ? -30 : 1),
            });
            await db.SaveChangesAsync();
        }

        await h.Queue.FlushSessionAsync(h.SessionId, Ct);
        await h.Queue.FlushSessionAsync(h.SessionId, Ct);

        var typed = string.Join("\n", h.Adapter.SubmittedBodies);
        typed.Contains("[older notes] 2 note(s)").ShouldBe(folded, typed);
        typed.Contains("old note").ShouldBe(!folded, typed);
        if (folded) typed.ShouldContain("1 check(s), 1 system note(s). No unread task result is among them.");
    }

    /// <summary>The old notes wait for the next flush then; everything else is typed.</summary>
    [Test]
    public async Task C2878_A_locked_session_row_holds_up_the_old_notes_only()
    {
        await using var h = await CreateAsync();
        var restart = await RestartAsync(h);
        await RowAsync(h, QueuedMessageOrigin.System, Shape(restart, "old note"));
        var person = await RowAsync(h, QueuedMessageOrigin.Ui, Shape(restart, "a person's question"));
        h.Queue.PruneStatementTimeout = TimeSpan.FromMilliseconds(300);
        await using (var other = h.CreateObserverContext())
        await using (await other.Database.BeginTransactionAsync())
        {
            await other.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"AgentSessions\" WHERE \"Id\" = {h.SessionId} FOR UPDATE");
            (await FoldAsync(h, restart)).ShouldBe([person]);
        }

        (await FoldAsync(h, restart)).ShouldBe([person, (await LineAsync(h)).Id]);
    }

    /// <summary>A second flush, a second server and a restart in between make no second line. The next generation makes its own.</summary>
    [Test]
    public async Task C2878_One_line_per_generation_and_a_line_is_never_folded()
    {
        await using var h = await CreateAsync();
        var restart = await RestartAsync(h);
        for (var n = 0; n < 20; n++) await RowAsync(h, QueuedMessageOrigin.System, Shape(restart, "old note"));

        // A flush that read the session before it was started again types nothing and folds nothing.
        (await FoldAsync(h, restart.AddMinutes(-1))).ShouldBeEmpty();
        (await StatusesAsync(h)).Values.ShouldAllBe(s => s == QueuedMessageStatus.Pending);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => FoldAsync(h, restart)));

        var line = await LineAsync(h);
        (await StatusesAsync(h)).Values.Count(s => s == QueuedMessageStatus.Canceled).ShouldBe(20);
        var late = await RowAsync(h, QueuedMessageOrigin.System, Shape(restart, "it became free after the fold"));
        (await FoldAsync(h, restart)).ShouldBe([line.Id, late]);

        // Nobody could type the line either. After the next deaf time it is typed with the new one.
        await using (var db = h.CreateObserverContext())
            await db.SessionQueuedMessages.Where(m => m.Id == line.Id || m.Id == late).ExecuteUpdateAsync(s => s
                .SetProperty(m => m.CreatedAt, restart.AddMinutes(1)).SetProperty(m => m.FirstWithheldAt, restart.AddMinutes(2)));
        var next = await RestartAsync(h, restart.AddDays(3));
        var left = await FoldAsync(h, next);

        left.Count.ShouldBe(2);
        left[0].ShouldBe(line.Id);
        (await StatusesAsync(h))[late].ShouldBe(QueuedMessageStatus.Canceled);
        await using var verify = h.CreateObserverContext();
        (await verify.SessionQueuedMessages.SingleAsync(m => m.Id == left[1])).Body.ShouldStartWith("[older notes] 1 note(s)");
    }

    private static Task<BridgeQueueHarness> CreateAsync(Action<DbContextOptionsBuilder>? configure = null, int hours = 24) =>
        CreateIdleAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = true, TimeProvider = QueueTestClock.SkippingDelays(), ConfigureDbContext = configure,
            Delegation = new DelegationSettings { FoldWithheldNotesAfterHours = hours },
        });

    private static async Task<BridgeQueueHarness> CreateIdleAsync(BridgeQueueHarness.HarnessOptions options)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(options);
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }

    /// <summary>The generation the session runs in now, or the one a new start gives it.</summary>
    private static async Task<DateTime> RestartAsync(BridgeQueueHarness h, DateTime? at = null)
    {
        await using var db = h.CreateObserverContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        if (at is { } next) session.StartedAt = SessionGeneration.Normalize(next);
        await db.SaveChangesAsync();
        return SessionGeneration.Normalize(session.StartedAt);
    }

    private static Action<SessionQueuedMessage> Shape(DateTime restart, string body) => m =>
        (m.Body, m.CreatedAt, m.FirstWithheldAt, m.WithholdCount) = (body, restart.AddDays(-2), restart.AddDays(-1), 1);

    private static SessionQueuedMessage Old(BridgeQueueHarness h, DateTime restart, long sequence, QueuedMessageOrigin origin,
        Action<SessionQueuedMessage> more) => New(h, sequence, origin, m => { Shape(restart, Text)(m); more(m); });

    private static async Task<SessionQueuedMessage> LineAsync(BridgeQueueHarness h)
    {
        await using var db = h.CreateObserverContext();
        return await db.SessionQueuedMessages.AsNoTracking()
            .SingleAsync(m => m.AgentSessionId == h.SessionId && m.Body.StartsWith("[older notes]"));
    }

    /// <summary>What one flush of one server does first. The ids are what it may still type.</summary>
    private static async Task<List<Guid>> FoldAsync(BridgeQueueHarness h, DateTime generation)
    {
        await using var db = h.CreateObserverContext();
        var store = new SessionMessageQueueStore(db);
        var pending = await store.ListDeliverablePendingAsync(h.SessionId, rulesClosed: false, Ct);
        return (await h.Queue.FoldWithheldNotesAsync(store, h.SessionId, pending, generation, Ct)).Select(m => m.Id).ToList();
    }
}
