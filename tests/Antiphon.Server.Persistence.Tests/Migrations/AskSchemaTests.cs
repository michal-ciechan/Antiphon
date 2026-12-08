using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #183: after AddAsks the ask tables exist with their columns and indexes; an ask with recipients and a thread round-trips
/// through AppDbContext (AskStore); a second ask under the same dedupe key is refused; a stale writer loses on the version; the
/// open-gate query finds an open review gate with no ask (and not once it has one) and the settled query finds the ask once its
/// gate is decided; and an ask's changes go out through the review outbox as ask.opened and ask.answered (keyed ask:&lt;id&gt;)
/// and raise the #185 AskAnswered schedule event.
/// </summary>
[Category("Integration")]
public sealed class AskSchemaTests
{
    [Test]
    public async Task Migrated_ask_tables_round_trip_an_ask_and_its_changes_raise_outbox_and_trigger_events()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sink = new CollectingSink();
        DbContextOptions<AppDbContext> Options() => new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString))
            .AddInterceptors(new ReviewOutboxCapture(), new ScheduleEventCapture(sink, TimeProvider.System)).Options;
        await using var db = new AppDbContext(Options());
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261208105942_AddAsks");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || '.' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name IN ('Asks', 'AskRecipients', 'AskThreadEntries')
            """).ToListAsync();
        columns.ShouldContain("Asks.Version:integer:NO");
        columns.ShouldContain("Asks.ActionsJson:jsonb:NO");
        columns.ShouldContain("Asks.DataJson:jsonb:NO");
        columns.ShouldContain("Asks.State:character varying:NO");
        columns.ShouldContain("Asks.ExpiresAt:timestamp with time zone:YES");
        columns.ShouldContain("Asks.DeferredUntil:timestamp with time zone:YES");
        columns.ShouldContain("AskRecipients.Reason:character varying:NO");
        columns.ShouldContain("AskThreadEntries.Pending:boolean:NO");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema()
              AND tablename IN ('Asks', 'AskRecipients', 'AskThreadEntries')
            """).ToListAsync();
        foreach (var index in new[]
                 {
                     "IX_Asks_DedupeKey", "IX_Asks_State_ExpiresAt", "IX_Asks_SubjectKind_SubjectId", "IX_AskRecipients_AskId_Login",
                     "IX_AskRecipients_Login", "IX_AskThreadEntries_AskId_Seq", "IX_AskThreadEntries_Pending",
                 })
            indexes.ShouldContain(index);

        // An open review gate with no ask yet.
        var now = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Status = ReviewRunStatus.AtGate, StartedBy = "lee",
            Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/asks", PrNumber = 7, Title = "Asks", AuthorLogin = "dana" },
        };
        var gate = new ReviewGate
        {
            Id = Guid.NewGuid(), RunId = run.Id, Kind = ReviewGateKind.ApprovalGate, NodeId = "human-approve", Iteration = 1,
            Status = ReviewQueueItemStatus.Unassigned, OpenedAt = now, Reasons = ["blast radius"],
        };
        db.ReviewRuns.Add(run);
        db.ReviewGates.Add(gate);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AskStore(db);
        var candidate = (await store.ListOpenGatesWithoutAskAsync(500, default)).Where(c => c.GateId == gate.Id).ShouldHaveSingleItem();
        (candidate.Repo, candidate.PrNumber, candidate.AuthorLogin, candidate.StartedBy).ShouldBe(("acme/asks", 7, "dana", "lee"));
        candidate.Reasons.ShouldBe(["blast radius"]);

        var ask = new Ask
        {
            Id = Guid.NewGuid(), Kind = "review-gate", SubjectKind = "review-gate", SubjectId = gate.Id.ToString("D"), SubjectLink = "/reviews/x",
            Title = "acme/asks#7: approval gate", Body = "Why", ActionsJson = """[{"id":"accept","label":"Accept","command":"/accept"}]""",
            AllowsPrompt = true, DedupeKey = $"review-gate:{gate.Id:D}", DataJson = $$"""{"gateId":"{{gate.Id:D}}"}""", CreatedBy = "antiphon",
            CreatedAt = now, UpdatedAt = now, ExpiresAt = now.AddDays(1),
            Recipients = [new AskRecipient { Id = Guid.NewGuid(), Login = "Lee", Reason = "started the review", AddedAt = now }],
        };
        ask.Thread.Add(new AskThreadEntry { Id = Guid.NewGuid(), AskId = ask.Id, Seq = 1, At = now, Author = "antiphon", Channel = "antiphon", Kind = "note", Text = "Opened" });
        (await store.TryAddAsync(ask, default)).ShouldBeTrue();
        (await store.TryAddAsync(new Ask
        {
            Id = Guid.NewGuid(), Kind = "review-gate", SubjectKind = "review-gate", SubjectId = gate.Id.ToString("D"), DedupeKey = ask.DedupeKey,
            CreatedAt = now, UpdatedAt = now,
        }, default)).ShouldBeFalse("one ask per dedupe key");
        (await store.ListOpenGatesWithoutAskAsync(500, default)).ShouldNotContain(c => c.GateId == gate.Id, "the gate has its ask now");
        (await store.ListForRecipientAsync("lee", [AskState.Open], 50, default)).ShouldHaveSingleItem().Id.ShouldBe(ask.Id);

        var opened = await db.ReviewOutboxEvents.AsNoTracking().SingleAsync(e => e.PartitionKey == $"ask:{ask.Id:D}");
        opened.Type.ShouldBe("ask.opened");
        opened.RunId.ShouldBe(Guid.Empty);
        using (var data = System.Text.Json.JsonDocument.Parse(opened.Data))
        {
            var recipient = data.RootElement.GetProperty("recipients").EnumerateArray().ShouldHaveSingleItem();
            (recipient.GetProperty("login").GetString(), recipient.GetProperty("reason").GetString()).ShouldBe(("Lee", "started the review"));
            data.RootElement.GetProperty("subject").GetProperty("id").GetString().ShouldBe(gate.Id.ToString("D"));
        }

        // Two writers: the first answer wins on the version, the stale one is refused.
        await using var other = new AppDbContext(Options());
        var stale = await new AskStore(other).FindAsync(ask.Id, tracked: true, default);
        var tracked = (await store.FindAsync(ask.Id, tracked: true, default)).ShouldNotBeNull();
        tracked.Thread.ShouldHaveSingleItem().Text.ShouldBe("Opened");
        tracked.State = AskState.Answered;
        tracked.AnsweredBy = "lee";
        tracked.AnsweredAt = now.AddMinutes(5);
        tracked.AnswerActionId = "accept";
        tracked.Version++;
        tracked.Thread.Add(new AskThreadEntry { Id = Guid.NewGuid(), AskId = ask.Id, Seq = 2, At = now, Author = "lee", Channel = "inbox", Kind = "action", Text = "/accept", ActionId = "accept" });
        (await store.TrySaveAsync(default)).ShouldBeTrue();
        stale!.State = AskState.Cancelled;
        stale.Version++;
        (await new AskStore(other).TrySaveAsync(default)).ShouldBeFalse("the version moved");

        var reloaded = (await store.FindAsync(ask.Id, tracked: false, default)).ShouldNotBeNull();
        (reloaded.State, reloaded.AnsweredBy, reloaded.Version, reloaded.Thread.Count).ShouldBe((AskState.Answered, "lee", 2, 2));
        var types = await db.ReviewOutboxEvents.AsNoTracking().Where(e => e.PartitionKey == $"ask:{ask.Id:D}").OrderBy(e => e.Sequence)
            .Select(e => e.Type).ToListAsync();
        types.ShouldBe(["ask.opened", "ask.answered"]);
        var answered = sink.Events.Where(e => e.Kind == ScheduleTriggerEvent.AskAnswered).ShouldHaveSingleItem();
        answered.Subject.ShouldBe(ask.Id.ToString("D"));
        answered.Fields["ask.answer"].ShouldBe("accept");
        answered.Fields["ask.answeredBy"].ShouldBe("lee");
        answered.Fields["ask.kind"].ShouldBe("review-gate");

        // Refusal audit lines append without moving the version.
        await store.AppendAsync(ask.Id, new AskThreadEntry { At = now, Author = "mallory", Channel = "api", Kind = "refusal", Text = "not asked" }, default);
        (await store.FindAsync(ask.Id, tracked: false, default))!.Thread.Select(t => t.Seq).ShouldBe([1, 2, 3]);

        // The gate decided elsewhere while another ask on it was open: the settled query finds that ask.
        var second = new Ask
        {
            Id = Guid.NewGuid(), Kind = "review-gate", SubjectKind = "review-gate", SubjectId = gate.Id.ToString("D"), Title = "again", Body = "",
            DedupeKey = $"review-gate:{gate.Id:D}:again", CreatedAt = now, UpdatedAt = now,
        };
        (await store.TryAddAsync(second, default)).ShouldBeTrue();
        (await store.ListSettledGateAsksAsync(50, default)).ShouldNotContain(s => s.AskId == second.Id);
        await db.ReviewGates.Where(g => g.Id == gate.Id).ExecuteUpdateAsync(set => set
            .SetProperty(g => g.Status, ReviewQueueItemStatus.Done).SetProperty(g => g.Decision, ReviewGateDecision.Approve).SetProperty(g => g.DecidedBy, "kim"));
        (await store.ListSettledGateAsksAsync(50, default)).ShouldContain(s => s.AskId == second.Id && s.DecidedBy == "kim" && s.Decision == ReviewGateDecision.Approve);
    }

    private sealed class CollectingSink : IScheduleEventSink
    {
        public List<ScheduleEvent> Events { get; } = [];

        public void Raise(ScheduleEvent evt)
        {
            lock (Events)
                Events.Add(evt);
        }
    }
}
