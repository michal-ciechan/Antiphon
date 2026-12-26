using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ExpectationResponseTests
{
    [Test]
    public async Task C650_Only_complete_UserPrompt_opens_ack_window()
    {
        var f = new ResponseWorld();
        var n = f.SeedAttempt();
        f.AppendTranscript(f.SessionId, TranscriptKinds.UserPrompt, n.Body[..(n.Body.Length / 2)]);
        f.AppendTranscript(f.SessionId, TranscriptKinds.AssistantText,
            ExpectationPromptFormatter.AckMarker(n.Id) + "\nI will inspect the queue.");
        await f.ReconcileAsync();
        f.Reload(n.Id).AnsweredAt.ShouldBeNull();
        f.AppendTranscript(f.SessionId, TranscriptKinds.UserPrompt, n.Body);
        f.AppendTranscript(f.SessionId, TranscriptKinds.AssistantText,
            ExpectationPromptFormatter.AckMarker(n.Id) + "\nI will inspect the queue.");
        await f.ReconcileAsync();
        var answered = f.Reload(n.Id);
        answered.ReceiptSequence.ShouldNotBeNull();
        answered.AnsweredSequence.ShouldNotBeNull();
        answered.AnsweredSequence!.Value.ShouldBeGreaterThan(answered.ReceiptSequence!.Value);
    }

    [Test]
    public async Task C650_Assistant_ack_needs_matching_id_turn_and_action()
    {
        var id = Guid.NewGuid();
        var marker = ExpectationPromptFormatter.AckMarker(id);
        Entry($"Quote: {marker}\nI will inspect").IsAnswer(id).ShouldBeFalse();
        Entry($"> {marker}\nI will inspect").IsAnswer(id).ShouldBeFalse();
        Entry($"```\n{marker}\n```\nI will inspect").IsAnswer(id).ShouldBeFalse();
        Entry(marker).IsAnswer(id).ShouldBeFalse();
        Entry(ExpectationPromptFormatter.AckMarker(Guid.NewGuid()) + "\nI will inspect").IsAnswer(id).ShouldBeFalse();
        Entry(marker + "\nI will inspect the task.").IsAnswer(id).ShouldBeTrue();
        Entry(marker + "\nI will inspect", kind: TranscriptKinds.UserPrompt).IsAnswer(id).ShouldBeFalse();
        Entry(marker + "\nI will inspect", error: true).IsAnswer(id).ShouldBeFalse();
        await Task.CompletedTask;
    }

    [Test]
    public async Task C650_Wrong_session_generation_and_sequence_do_not_answer()
    {
        var f = new ResponseWorld();
        var n = f.SeedAttempt();
        var other = f.AddSession();
        f.AppendTranscript(other, TranscriptKinds.UserPrompt, n.Body);
        f.AppendTranscript(other, TranscriptKinds.AssistantText,
            ExpectationPromptFormatter.AckMarker(n.Id) + "\nI will inspect.");
        await f.ReconcileAsync();
        f.Reload(n.Id).AnsweredAt.ShouldBeNull();
        f.AppendTranscript(f.SessionId, TranscriptKinds.AssistantText,
            ExpectationPromptFormatter.AckMarker(n.Id) + "\nI will inspect.");
        f.AppendTranscript(f.SessionId, TranscriptKinds.UserPrompt, n.Body);
        await f.ReconcileAsync();
        f.Reload(n.Id).AnsweredAt.ShouldBeNull("pre-receipt ACK is not an answer");
        var generation = f.Store.SessionStarts[f.SessionId];
        f.Store.SessionStarts[f.SessionId] = generation.AddSeconds(1);
        f.AppendTranscript(f.SessionId, TranscriptKinds.AssistantText,
            ExpectationPromptFormatter.AckMarker(n.Id) + "\nI will inspect.");
        await f.ReconcileAsync();
        f.Reload(n.Id).AnsweredAt.ShouldBeNull("a different generation cannot answer");
        f.Store.SessionStarts[f.SessionId] = generation;
        await f.ReconcileAsync();
        f.Reload(n.Id).AnsweredAt.ShouldNotBeNull();
    }

    [Test]
    public async Task C650_Queued_submission_is_not_delivery_or_answer()
    {
        var f = new ResponseWorld();
        var n = f.SeedAttempt();
        f.AppendTranscript(f.SessionId, TranscriptKinds.QueuedUserPrompt, n.Body);
        f.AppendTranscript(f.SessionId, TranscriptKinds.AssistantText,
            ExpectationPromptFormatter.AckMarker(n.Id) + "\nI will inspect.");
        await f.ReconcileAsync();
        var queued = f.Reload(n.Id);
        queued.ReceiptAt.ShouldBeNull();
        queued.AnsweredAt.ShouldBeNull();
        f.AppendTranscript(f.SessionId, TranscriptKinds.UserPrompt, n.Body);
        f.AppendTranscript(f.SessionId, TranscriptKinds.AssistantText,
            ExpectationPromptFormatter.AckMarker(n.Id) + "\nI will inspect.");
        await f.ReconcileAsync();
        f.Reload(n.Id).AnsweredAt.ShouldNotBeNull();
    }

    [Test]
    public async Task C650_Receipt_without_ack_still_becomes_due()
    {
        var f = new ResponseWorld();
        var n = f.SeedAttempt();
        f.AppendTranscript(f.SessionId, TranscriptKinds.UserPrompt, n.Body);
        f.Store.Nudges.Edit(n.Id, row => row.AnswerDueAt = f.Clock.GetUtcNow().UtcDateTime.AddSeconds(-1));
        await f.ReconcileAsync();
        var stored = f.Reload(n.Id);
        stored.ReceiptAt.ShouldNotBeNull();
        stored.AnsweredAt.ShouldBeNull();
        stored.OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.Due);
    }

    [Test]
    public async Task C650_Late_ack_suppresses_unpublished_debt()
    {
        var f = new ResponseWorld();
        var n = f.SeedAttempt();
        f.Store.Nudges.Edit(n.Id, row => row.OperatorOutboxState = ExpectationOperatorOutboxState.Due);
        f.AppendTranscript(f.SessionId, TranscriptKinds.UserPrompt, n.Body);
        f.AppendTranscript(f.SessionId, TranscriptKinds.AssistantText,
            ExpectationPromptFormatter.AckMarker(n.Id) + "\nI will inspect.");
        await f.ReconcileAsync();
        f.Reload(n.Id).OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.Suppressed);
    }

    private static TranscriptEntry Entry(string text, string kind = TranscriptKinds.AssistantText,
        bool error = false) => new() { Kind = kind, Text = text, IsApiError = error };

    private sealed class ResponseWorld
    {
        private readonly ExpectationDirectiveSettings _directive = new() { Id = "response", Enabled = true };

        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        public InMemoryExpectationResponseStore Store { get; } = new();
        public Guid SessionId { get; }

        public ResponseWorld() => SessionId = AddSession();

        public Guid AddSession()
        {
            var id = Guid.NewGuid();
            Store.SessionStarts.Add(id, Clock.GetUtcNow().UtcDateTime);
            return id;
        }

        public ExpectationNudge SeedAttempt()
        {
            var now = Clock.GetUtcNow().UtcDateTime;
            var nudge = new ExpectationNudge
            {
                Id = Guid.NewGuid(), DirectiveId = _directive.Id, ConfigDigest = InMemoryExpectationResponseStore.Digest,
                Body = "Inspect the queue and acknowledge this expectation.", DestinationSessionId = SessionId,
                DestinationGeneration = Store.SessionStarts[SessionId], BaselineSequence = 0,
                AttemptState = ExpectationAttemptState.Submitted, AttemptStartedAt = now, CreatedAt = now,
            };
            Store.Nudges.Insert(nudge);
            return nudge;
        }

        public void AppendTranscript(Guid sessionId, string kind, string text) =>
            Store.Transcript.Add(new TranscriptEntry
            {
                AgentSessionId = sessionId, Sequence = Store.Transcript.Count(t => t.AgentSessionId == sessionId) + 1,
                Kind = kind, Text = text, CreatedAt = Clock.GetUtcNow().UtcDateTime,
            });

        public ExpectationNudge Reload(Guid id) => Store.Nudges.Snapshot().Single(n => n.Id == id);

        public Task ReconcileAsync() =>
            new ExpectationResponseService(Store, Store.Database.OpenUnitOfWork(), new InMemorySetBasedWriter(Store.Database),
                Clock, NoExpectationCatchUp.Instance, new ExpectationTimingSettings()).ReconcileAsync(_directive, default);
    }
}

[Category("Integration")]
[NotInParallel("MessageQueue")]
public sealed class ExpectationResponsePostgresTests
{
    [Test]
    public async Task C650_Deadline_survives_restart_and_catchup_failure()
    {
        await using var f = await ExpectationDeliveryFixture.CreateAsync();
        var n = await AttemptedAsync(f);
        var due = DateTime.UtcNow.AddMinutes(-1);
        await using (var db = f.Db())
            await db.ExpectationNudges.Where(x => x.Id == n.Id).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.AnswerDueAt, due)
                .SetProperty(x => x.AttemptStartedAt, due.AddMinutes(-5)));
        await using (var db = f.Db())
            await new ExpectationResponseService(new ExpectationResponseStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), TimeProvider.System, new FailingCatchUp(),
                new ExpectationTimingSettings()).ReconcileAsync(f.World.Directive, CancellationToken.None);
        var stored = await f.ReloadAsync(n.Id);
        stored.AnswerDueAt.ShouldNotBeNull();
        stored.AnswerDueAt.Value.ShouldBe(due, TimeSpan.FromMicroseconds(1));
        stored.OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.Due);
    }

    [Test]
    public async Task C650_Ack_does_not_resolve_or_retype_uncertain_prompt()
    {
        await using var f = await ExpectationDeliveryFixture.CreateAsync();
        var n = await AttemptedAsync(f, ExpectationAttemptState.Uncertain);
        var episode = new ExpectationEpisode
        {
            Id = Guid.NewGuid(), DirectiveId = f.World.Directive.Id,
            ConfigDigest = f.World.Digest, Kind = ExpectationEpisodeKind.StalledPipeline,
            SubjectKey = "queue:one", Evidence = "still held",
            FirstObservedAt = DateTime.UtcNow.AddMinutes(-20), LastObservedAt = DateTime.UtcNow,
        };
        await using (var db = f.Db()) { db.ExpectationEpisodes.Add(episode); await db.SaveChangesAsync(); }
        await f.AppendTranscriptAsync(f.SessionId, TranscriptKinds.UserPrompt, n.Body);
        await f.AppendTranscriptAsync(f.SessionId, TranscriptKinds.AssistantText,
            ExpectationPromptFormatter.AckMarker(n.Id) + "\nI will inspect.");
        await ReconcileAsync(f);
        (await f.ReloadAsync(n.Id)).AnsweredAt.ShouldNotBeNull();
        await using (var db = f.Db())
            (await db.ExpectationEpisodes.AsNoTracking().SingleAsync(e => e.Id == episode.Id)).ResolvedAt.ShouldBeNull();
        f.Harness.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C650_Reconcile_bounds_unanswered_history_per_pass_and_rotates_pages()
    {
        await using var f = await ExpectationDeliveryFixture.CreateAsync();
        for (var i = 0; i < 60; i++)
            await f.NudgeAsync();
        await using (var db = f.Db())
            await db.ExpectationNudges.Where(n => n.DirectiveId == f.World.Directive.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(n => n.CreatedAt, DateTime.UtcNow.AddMinutes(-10)));
        var now = DateTimeOffset.UtcNow;
        var minute = now.UtcDateTime.Ticks / TimeSpan.TicksPerMinute;
        var clock = new FakeTimeProvider(now.AddMinutes((3 - minute % 3) % 3));
        await using (var db = f.Db())
            await new ExpectationResponseService(new ExpectationResponseStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), clock, f.CatchUp,
                new ExpectationTimingSettings()).ReconcileAsync(f.World.Directive, CancellationToken.None);
        await using (var db = f.Db())
            (await db.ExpectationNudges.CountAsync(n => n.DirectiveId == f.World.Directive.Id
                && n.OperatorOutboxState == ExpectationOperatorOutboxState.Due)).ShouldBe(25);
        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var db = f.Db())
            await new ExpectationResponseService(new ExpectationResponseStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), clock, f.CatchUp,
                new ExpectationTimingSettings()).ReconcileAsync(f.World.Directive, CancellationToken.None);
        await using var verify = f.Db();
        (await verify.ExpectationNudges.CountAsync(n => n.DirectiveId == f.World.Directive.Id
            && n.OperatorOutboxState == ExpectationOperatorOutboxState.Due)).ShouldBe(50);
    }

    [Test]
    public async Task C650_Published_history_cannot_delay_fresh_operator_page()
    {
        await using var f = await ExpectationDeliveryFixture.CreateAsync();
        for (var i = 0; i < 250; i++) await f.NudgeAsync();
        await using (var db = f.Db())
            await db.ExpectationNudges.Where(n => n.DirectiveId == f.World.Directive.Id)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(n => n.CreatedAt, DateTime.UtcNow.AddDays(-1))
                    .SetProperty(n => n.OperatorOutboxState, ExpectationOperatorOutboxState.Published));
        var fresh = await f.NudgeAsync();
        await using (var db = f.Db())
            await db.ExpectationNudges.Where(n => n.Id == fresh.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(n => n.CreatedAt, DateTime.UtcNow.AddMinutes(-10)));
        await ReconcileAsync(f);
        (await f.ReloadAsync(fresh.Id)).OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.Due);
    }

    [Test]
    public async Task Ack_and_audit_are_atomic_but_the_receipt_survives_an_audit_failure()
    {
        await using var f = await ExpectationDeliveryFixture.CreateAsync();
        var nudge = await AttemptedAsync(f);
        await f.AppendTranscriptAsync(f.SessionId, TranscriptKinds.UserPrompt, nudge.Body);
        await f.AppendTranscriptAsync(f.SessionId, TranscriptKinds.AssistantText,
            ExpectationPromptFormatter.AckMarker(nudge.Id) + "\nI will inspect.");
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(
            f.Schema.ConnectionString, new RefuseAuditSave())))
        {
            var service = new ExpectationResponseService(new ExpectationResponseStore(db), new EfUnitOfWork(db),
                new EfSetBasedWriter(db), TimeProvider.System, f.CatchUp, new ExpectationTimingSettings());
            await Should.ThrowAsync<InvalidOperationException>(() => service.ReconcileAsync(f.World.Directive, default));
        }

        var afterFailure = await f.ReloadAsync(nudge.Id);
        afterFailure.ReceiptSequence.ShouldNotBeNull();
        afterFailure.AnsweredSequence.ShouldBeNull();
        afterFailure.OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.None);

        await ReconcileAsync(f);
        (await f.ReloadAsync(nudge.Id)).AnsweredSequence.ShouldNotBeNull();
        await using var read = f.Db();
        var prefix = $"[expectation-nudge:{nudge.Id:D}]";
        (await read.CardComments.CountAsync(c => c.CardId == f.World.CardId && c.Body.StartsWith(prefix))).ShouldBe(1);
    }

    private sealed class RefuseAuditSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            eventData.Context!.ChangeTracker.Entries<CardComment>()
                .ShouldContain(e => e.State == EntityState.Added);
            throw new InvalidOperationException("Audit save refused.");
        }
    }

    private static async Task<ExpectationNudge> AttemptedAsync(ExpectationDeliveryFixture f,
        ExpectationAttemptState state = ExpectationAttemptState.Submitted) =>
        await f.NudgeAsync(state: state, destination: f.SessionId,
            generation: await f.GenerationAsync(), baseline: await f.MaxSequenceAsync());

    private static async Task ReconcileAsync(ExpectationDeliveryFixture f)
    {
        await using var db = f.Db();
        await new ExpectationResponseService(new ExpectationResponseStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), TimeProvider.System, f.CatchUp,
            new ExpectationTimingSettings()).ReconcileAsync(f.World.Directive, CancellationToken.None);
    }

    private sealed class FailingCatchUp : IExpectationCatchUp
    {
        public Task CatchUpAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct) =>
            throw new IOException("probe failed");
    }
}

internal static class ExpectationResponseTestExtensions
{
    public static bool IsAnswer(this TranscriptEntry entry, Guid nudgeId) =>
        ExpectationResponseMatcher.IsAnswer(entry, nudgeId);
}
