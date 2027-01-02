using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Application.Services;
using Npgsql;
using Shouldly;
using TUnit.Core;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Application.Dtos;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed partial class AgentTaskLandNotificationPersistenceTests
{
    [Test]
    public async Task C488_ApprovalOutcomeTransactionAtomic()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.TerminalCut = "before-save";
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        await using (var cut = h.CreateContext())
        {
            (await cut.AgentTaskEvents.CountAsync(e => e.AgentTaskId == h.Fixture.TaskId && e.IsLandTerminal)).ShouldBe(0);
            (await cut.AgentTaskLandNotifications.CountAsync(n => n.TaskId == h.Fixture.TaskId && n.Kind == LandNotificationKind.Outcome)).ShouldBe(0);
        }
        h.Fault.TerminalCut = null;
        await h.RestartServicesAsync();
        await h.RunAsync();
        await using var db = h.CreateContext();
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == h.Fixture.TaskId && n.Kind == LandNotificationKind.Outcome);
        (await db.AgentTaskEvents.CountAsync(e => e.LandRequestId == note.RequestId && e.IsLandTerminal)).ShouldBe(1);
    }

    [Test]
    public async Task C508_AfterSaveRollsBackOutcome()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.TerminalCut = "after-save";
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        await using (var cut = h.CreateContext())
        {
            (await cut.AgentTaskEvents.CountAsync(e => e.AgentTaskId == h.Fixture.TaskId && e.IsLandTerminal)).ShouldBe(0);
            (await cut.AgentTaskLandNotifications.CountAsync(n => n.TaskId == h.Fixture.TaskId && n.Kind == LandNotificationKind.Outcome)).ShouldBe(0);
        }
        h.Fault.TerminalCut = null;
        await h.RestartServicesAsync();
        await h.RunAsync();
        await using var db = h.CreateContext();
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == h.Fixture.TaskId && n.Kind == LandNotificationKind.Outcome);
        (await db.AgentTaskEvents.CountAsync(e => e.LandRequestId == note.RequestId && e.IsLandTerminal)).ShouldBe(1);
    }

    [Test]
    public async Task C467_V07_ConcurrentSettlementAndExplicitCleanup()
    {
        await using var h = new LandingSafetyHarness(); await h.InitializeAsync(); await h.AddSourceAsync(); await h.RunAsync();
        h.Fixture.Git.Trace.Clear();
        await Task.WhenAll(h.FailAsync(new IOException("lost acknowledgement A")), h.FailAsync(new IOException("lost acknowledgement B")));
        await using var db = h.CreateContext();
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == h.Fixture.TaskId);
        (await db.AgentTaskEvents.CountAsync(e => e.LandRequestId == note.RequestId && e.IsLandTerminal)).ShouldBe(1);
        h.Fixture.Git.Trace.ShouldBeEmpty();
        db.AgentTaskLandNotifications.Add(new AgentTaskLandNotification { Id = Guid.NewGuid(), TaskId = note.TaskId,
            RequestId = note.RequestId, SourceEventId = note.SourceEventId, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow });
        var duplicate = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        ((PostgresException)duplicate.InnerException!).SqlState.ShouldBe("23505"); db.ChangeTracker.Clear();
        db.AgentTaskEvents.Add(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = note.TaskId, LandRequestId = note.RequestId,
            IsLandTerminal = true, Type = AgentTaskEventType.LandRefused, At = DateTime.UtcNow });
        await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync()); db.ChangeTracker.Clear();
        db.AgentTaskLandRequests.Add(new AgentTaskLandRequest { Id = Guid.NewGuid(), TaskId = note.TaskId,
            RequestedAt = DateTime.UtcNow, LastProgressAt = DateTime.UtcNow, LastEvaluatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        db.AgentTaskLandRequests.Add(new AgentTaskLandRequest { Id = Guid.NewGuid(), TaskId = note.TaskId,
            RequestedAt = DateTime.UtcNow, LastProgressAt = DateTime.UtcNow, LastEvaluatedAt = DateTime.UtcNow });
        await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync()); db.ChangeTracker.Clear();
        db.AgentTaskEvents.AddRange(new[] { AgentTaskEventType.Held, AgentTaskEventType.LandAged }.Select(type => new AgentTaskEvent {
            Id = Guid.NewGuid(), AgentTaskId = note.TaskId, LandRequestId = note.RequestId, Type = type, At = DateTime.UtcNow }));
        await db.SaveChangesAsync();
        (await db.AgentTaskEvents.CountAsync(e => e.LandRequestId == note.RequestId && !e.IsLandTerminal)).ShouldBeGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task The_scan_reads_every_note_that_has_not_ended_and_finds_it_by_its_state()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sql = new List<string>();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(
                TestDbFixture.CreateDbContextOptions(schema.ConnectionString))
            .LogTo(sql.Add, [RelationalEventId.CommandExecuted]).Options);
        var now = DateTime.UtcNow;
        var notes = new List<AgentTaskLandNotification>();
        foreach (var state in Enum.GetValues<LandNotificationState>())
        {
            var note = await LandReceiptFixture.SeedAsync(db, Guid.NewGuid());
            (note.State, note.NextAttemptAt) = (state, now.AddMinutes(-1));
            notes.Add(note);
        }
        await db.SaveChangesAsync();
        // A state that is not named here counts as open, so a new one fails until the scan knows it.
        LandNotificationState[] ended = [LandNotificationState.Confirmed, LandNotificationState.NotRequired,
            LandNotificationState.Canceled, LandNotificationState.LegacyUnverified];
        var open = notes.Where(n => !ended.Contains(n.State)).Select(n => n.Id).ToList();
        sql.Clear();

        var first = new List<Guid>();
        await foreach (var id in LandNotificationReconcileQueries.DueNoteIds(db, now)) first.Add(id);
        first.ShouldBe(open, ignoreOrder: true);
        var rest = new List<Guid>();
        await foreach (var id in LandNotificationReconcileQueries.DueNoteIdsAfter(db, now, first[0])) rest.Add(id);
        rest.ShouldBe(first.Skip(1));

        var pages = sql.Where(text => text.Contains(LandNotificationReconcileQueries.CompiledTag)).ToList();
        pages.Count.ShouldBe(2);
        pages.ShouldAllBe(text => text.Contains("\"State\" IN (") && !text.Contains("NOT IN"));

        foreach (var note in notes) note.Kind = LandNotificationKind.DeliveryFailure;
        await db.SaveChangesAsync();
        sql.Clear();
        (await AgentTaskDispatcherStore.DueDeliveryFailureIds(db, now).ToListAsync()).ShouldBe(open, ignoreOrder: true);
        sql.ShouldHaveSingleItem().ShouldContain("\"State\" IN (");
    }

    [Test]
    [Arguments("landed")]
    [Arguments("already-present")]
    [Arguments("residue-cleanup")]
    [Arguments("preoperation-refusal")]
    public async Task C467_V05_OutcomeObligationMatrix(string outcome)
    {
        // Outside the E2E project no other real-git test reads the note of an already-present land.
        await using var h = new OutcomeLand(realGit: outcome == "already-present");
        await h.InitializeAsync();
        if (outcome != "already-present") await h.AddSourceAsync();
        var residue = Path.Combine(h.Source, ".antiphon", "valuable.txt");
        if (outcome == "residue-cleanup")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(residue)!);
            await File.WriteAllTextAsync(residue, "owned residue");
        }
        if (outcome == "preoperation-refusal")
        {
            await using var db = h.CreateContext();
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.TaskId);
            task.WorktreeBranch = null;
            await db.SaveChangesAsync();
        }
        await h.RunAsync();
        await using var observer = h.CreateContext();
        var request = await observer.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.TaskId == h.TaskId);
        request.IsPending.ShouldBeFalse();
        request.State.ShouldBe(LandRequestState.Completed);
        var note = await observer.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.RequestId == request.Id);
        note.SourceEventId.ShouldBe(request.TerminalEventId!.Value);
        note.State.ShouldBe(LandNotificationState.NotRequired);
        note.Body.ShouldContain(request.Id.ToString("N"));
        note.Body.ShouldContain(note.Id.ToString("N"));
        note.Body.ShouldContain("publication=");
        note.Body.ShouldContain("cleanup=");
        note.ConfirmedAt.ShouldBeNull();
        (await observer.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == h.TaskId)).LandRequestedAt.ShouldBeNull();
        var terminal = await observer.AgentTaskEvents.SingleAsync(e => e.Id == note.SourceEventId);
        terminal.IsLandTerminal.ShouldBeTrue();
        terminal.Type.ShouldBe(outcome switch {
            "already-present" => AgentTaskEventType.AlreadyPresent,
            "residue-cleanup" => AgentTaskEventType.LandedWithResidue,
            "preoperation-refusal" => AgentTaskEventType.LandRefused,
            _ => AgentTaskEventType.Landed,
        });
        if (outcome != "preoperation-refusal") await h.AssertRemoteSourceAsync();
        await h.FailAsync(new IOException("lost acknowledgement"));
        (await observer.AgentTaskLandNotifications.CountAsync(n => n.RequestId == request.Id)).ShouldBe(1);
        if (outcome == "residue-cleanup")
        {
            File.Delete(residue);
            await h.RepostAsync();
            await h.RunAsync();
            var notes = await observer.AgentTaskLandNotifications.AsNoTracking().Where(n => n.TaskId == h.TaskId).ToListAsync();
            notes.Count.ShouldBe(2);
            notes.Select(n => n.RequestId).Distinct().Count().ShouldBe(2);
            notes.Select(n => n.ContentDigest).Distinct().Count().ShouldBe(2);
            notes.Select(n => n.LandingOperationId).Distinct().Count().ShouldBe(1);
            (await observer.AgentTaskEvents.CountAsync(e => e.AgentTaskId == h.TaskId && e.Type == AgentTaskEventType.LandingCleanup)).ShouldBe(1);
        }
    }

    /// <summary>One land on real git or on the controlled git.</summary>
    private sealed class OutcomeLand(bool realGit) : IAsyncDisposable
    {
        private readonly LandingSafetyHarness? _real = realGit ? new() : null;
        private readonly LandingProtocolHarness? _controlled = realGit ? null : new();

        public Guid TaskId => _real?.Fixture.TaskId ?? _controlled!.Fixture.TaskId;
        public string Source => _real?.Fixture.Source ?? _controlled!.Fixture.Source;
        public Task InitializeAsync() => _real?.InitializeAsync() ?? _controlled!.InitializeAsync();
        public Task AddSourceAsync() => _real?.AddSourceAsync() ?? _controlled!.AddSourceAsync();
        public Task RunAsync() => _real?.RunAsync() ?? _controlled!.RunAsync();
        public Task FailAsync(Exception error) => _real?.FailAsync(error) ?? _controlled!.FailAsync(error);
        public Task RepostAsync() => _real?.RepostAsync() ?? _controlled!.RepostAsync();
        public Task AssertRemoteSourceAsync() => _real?.Fixture.AssertRemoteSourceAsync() ?? _controlled!.Fixture.AssertRemoteSourceAsync();
        public AppDbContext CreateContext() => _real?.CreateContext() ?? _controlled!.CreateContext();
        public ValueTask DisposeAsync() => _real?.DisposeAsync() ?? _controlled!.DisposeAsync();
    }

    [Test]
    public async Task C498_FailureOutcomeBodyCarriesDiagnostic()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        Exception? thrown = null;
        h.Fixture.Git.BeforeCommand = (_, args) =>
        {
            if (args[0] == "ls-remote") thrown = new InvalidOperationException("synthetic-secret-marker://user:pw@host/?q=1");
            return thrown is null ? Task.FromResult<LandingGitResult?>(null) : throw thrown;
        };
        await Should.ThrowAsync<InvalidOperationException>(() => h.RunAsync());
        await h.FailAsync(thrown!);
        await using var db = h.CreateContext();
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Fixture.TaskId);
        request.TerminalFailureCode.ShouldBe("landing_unexpected_exception");
        request.FailureExceptionType.ShouldBe("InvalidOperationException");
        request.FailureDiagnosticId.ShouldNotBeNull();
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == h.Fixture.TaskId && n.Kind == LandNotificationKind.Outcome);
        note.Body.ShouldContain("landing_unexpected_exception; diagnostic=" + request.FailureDiagnosticId!.Value.ToString("N") + "; exception=InvalidOperationException");
        note.Body.ShouldContain("expected=" + (request.ExpectedSourceSha ?? "null"));
        note.Body.ShouldContain("local=" + (request.LocalBeforeSha ?? "null"));
        note.Body.ShouldNotContain("synthetic-secret-marker");
        await h.Fixture.AssertRemoteSourceAsync();
    }
}
