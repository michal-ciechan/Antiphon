using System.Text.Json;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class ExpectationObservationAdapterTests
{
    [Test]
    public async Task C650_Composition_reads_actual_catalog_and_policy()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await ExpectationTestWorld.CreateAsync(schema.ConnectionString);
        await using var db = world.Db();
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var directory = new PhoneHomeRunnerDirectory(null!,
            Options.Create(new PhoneHomeRunnerSettings { Enabled = true, AllowedRunnerId = "server2" }),
            provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var adapter = new ExpectationObservationAdapter(db, directory, null!, null!, null!,
            Options.Create(new SubscriptionQuotaGateSettings()), TimeProvider.System);
        var catalog = await adapter.ReferencesAsync(world.Directive, CancellationToken.None);
        catalog.Agents[world.AgentId].BoardId.ShouldBe(world.BoardId);
        catalog.CardBoards[world.CardId].ShouldBe(world.BoardId);
        catalog.ChannelsEnabled[world.Directive.OperatorChannelId].ShouldBeTrue();
        catalog.ConfiguredRunnerIds.ShouldContain("server2");
        ExpectationDirectiveReferences.Evaluate(world.Directive, catalog).ShouldBeEmpty();
        await db.ChatChannels.Where(c => c.Id == world.Directive.OperatorChannelId)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.Enabled, false));
        var changed = await adapter.ReferencesAsync(world.Directive, CancellationToken.None);
        ExpectationDirectiveReferences.Evaluate(world.Directive, changed)
            .Select(f => f.Code).ShouldContain("channel_disabled");
    }

    [Test]
    public async Task C650_Unknown_runner_preserves_other_due_conditions()
    {
        var now = new DateTime(2026, 9, 28, 1, 0, 0, DateTimeKind.Utc);
        var directive = new ExpectationDirectiveSettings { Id = "d", Enabled = true, BoardId = Guid.NewGuid() };
        var note = Guid.NewGuid();
        var eval = ExpectationWatchdogPolicy.Evaluate(new ExpectationSnapshot
        {
            AsOf = now,
            OpenEpisodes = [new ExpectationOpenEpisode { Kind = ExpectationEpisodeKind.CapacityDeficit,
                SubjectKey = ExpectationSubjects.Capacity("d", "server2"), FirstObservedAt = now.AddMinutes(-20) }],
            Notes = [new ExpectationNoteDebt { NotificationId = note, TaskId = Guid.NewGuid(),
                Kind = LandNotificationKind.Held, State = LandNotificationState.Queued,
                CreatedAt = now.AddMinutes(-11) }],
            Lanes = [new ExpectationLaneSnapshot { RunnerId = "server2", Target = 3,
                ObservationKnown = false, DeficitSince = now.AddMinutes(-20) }],
        }, directive);
        eval.UndeliveredNotes.ShouldHaveSingleItem().SubjectKey.ShouldBe(ExpectationSubjects.Note("d", note));
        eval.Capacity.ShouldHaveSingleItem().IsDue.ShouldBeFalse();
        eval.UnknownSubjectKeys.ShouldContain(ExpectationSubjects.Capacity("d", "server2"));
        await Task.CompletedTask;
    }

    [Test]
    public async Task C650_Prepared_remote_path_defeats_repository_wide_fence()
    {
        var now = new DateTime(2026, 9, 28, 1, 0, 0, DateTimeKind.Utc);
        var repo = "repo:/src/antiphon";
        var directive = new ExpectationDirectiveSettings { Id = "d", Enabled = true, BoardId = Guid.NewGuid() };
        var snapshot = new ExpectationSnapshot
        {
            AsOf = now, RepositoryScope = repo,
            Queued =
            [
                new ExpectationQueuedTask { TaskId = Guid.NewGuid(), RepositoryScope = repo,
                    StintStartedAt = now.AddMinutes(-1), HoldClass = ExpectationHoldClass.RepositoryFenced },
                new ExpectationQueuedTask { TaskId = Guid.NewGuid(), RunnerId = "server2",
                    RepositoryScope = repo, StintStartedAt = now.AddMinutes(-1), RemotePrepared = true,
                    HoldClass = ExpectationHoldClass.RepositoryFenced },
            ],
        };
        var eval = ExpectationWatchdogPolicy.Evaluate(snapshot, directive);
        eval.DispatchFence.ShouldBeNull();
        eval.ScopedFences.ShouldNotBeEmpty();
        await Task.CompletedTask;
    }

    [Test]
    public async Task C650_Live_dead_and_unknown_journals_do_not_grant_recovery()
    {
        using var git = new ControlledLandingGit();
        var common = git.CommonDir;
        var children = Path.Combine(common, "antiphon", "children");
        Directory.CreateDirectory(children);
        var path = Path.Combine(children, Guid.NewGuid().ToString("N") + ".json");
        var record = new RepositoryChildJournal.ChildRecord(1, common, 1234, 5678);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(record));
        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(path, now.AddMinutes(-10).UtcDateTime);
        var inspector = new RepositoryChildJournalInspector(git);
        foreach (var (live, expected) in new (bool?, JournalRecordState)[]
            { (true, JournalRecordState.Alive), (false, JournalRecordState.Dead), (null, JournalRecordState.Unknown) })
        {
            git.JournalChild = (1234, 5678, live);
            var finding = (await inspector.InspectCommonAsync(common, TimeSpan.FromMinutes(5), now,
                CancellationToken.None)).Findings.ShouldHaveSingleItem();
            finding.State.ShouldBe(expected);
            File.Exists(path).ShouldBeTrue();
        }
        git.Commands.ShouldBeEmpty(); // Already resolved common directory: no git command on the read path.

        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await ExpectationTestWorld.CreateAsync(schema.ConnectionString);
        var taskId = Guid.NewGuid();
        await using var db = world.Db();
        var task = world.Task(taskId, AgentTaskStatus.Queued, null);
        task.RepoPath = git.Repository;
        db.AgentTasks.Add(task);
        db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = taskId, IsPending = true,
            RepositoryPathSnapshot = git.Repository, SourceCommonDirectory = common,
            RequestedAt = world.Now, LastEvaluatedAt = world.Now, LastProgressAt = world.Now,
        });
        await db.SaveChangesAsync();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var directory = new PhoneHomeRunnerDirectory(null!,
            Options.Create(new PhoneHomeRunnerSettings { Enabled = true, AllowedRunnerId = "server2" }),
            services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var adapter = new ExpectationObservationAdapter(db, directory,
            new SubscriptionUsageReader(new Antiphon.Server.Infrastructure.Data.SubscriptionUsageSampleReader(db), TimeProvider.System), new NeverHeld(),
            new AgentTuiRunnerCatalog(), Options.Create(new SubscriptionQuotaGateSettings()),
            TimeProvider.System, journalInspector: inspector);
        var observed = await adapter.ObserveAsync(world.Directive, CancellationToken.None);
        observed.Journals![ExpectationRepository.For(git.Repository, world.BoardId)].Unknown.ShouldBe(1);
        git.Commands.ShouldBeEmpty();
    }

    [Test]
    public async Task C650_Catchup_precedes_absence_judgment()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await ExpectationTestWorld.CreateAsync(schema.ConnectionString);
        var taskId = Guid.NewGuid();
        var queue = Note(world, taskId, 1);
        queue.LastDeliveryBaselineSequence = 0;
        queue.DeliveryAttempts = 1;
        await using (var db = world.Db())
        {
            db.AgentTasks.Add(world.Task(taskId, AgentTaskStatus.Succeeded, world.Now.AddMinutes(-20)));
            db.SessionQueuedMessages.Add(queue);
            await db.SaveChangesAsync();
        }
        var catchUp = new InsertPrompt(world, queue);
        var clock = new FakeTimeProvider(new DateTimeOffset(world.Now, TimeSpan.Zero));
        await using var scanDb = world.Db();
        var scan = await world.Service(scanDb, clock, catchUp).ScanAsync(world.Directive,
            ExpectationProbeInput.None, CancellationToken.None);
        catchUp.Calls.ShouldBe(1);
        scan.NudgesCommitted.ShouldBe(0);
        await using var read = world.Db();
        (await read.ExpectationNudges.CountAsync()).ShouldBe(0);
        (await read.SessionQueuedMessages.SingleAsync()).Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    public async Task C650_Paged_observation_eventually_visits_all_subjects()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await ExpectationTestWorld.CreateAsync(schema.ConnectionString);
        var taskId = Guid.NewGuid();
        await using (var db = world.Db())
        {
            db.AgentTasks.Add(world.Task(taskId, AgentTaskStatus.Succeeded, world.Now.AddMinutes(-30)));
            db.SessionQueuedMessages.AddRange(Enumerable.Range(1, 105).Select(i => Note(world, taskId, i)));
            await db.SaveChangesAsync();
        }
        await using var firstDb = world.Db();
        var first = await new ExpectationSnapshotReader(new ExpectationSnapshotStore(firstDb)).ReadAsync(world.Directive,
            world.Digest, world.Now, ExpectationProbeInput.None, CancellationToken.None);
        first.Notes.Count.ShouldBe(100);
        first.NoteCoverageIncomplete.ShouldBeTrue();
        var clock = new FakeTimeProvider(new DateTimeOffset(world.Now, TimeSpan.Zero));
        await using (var scanDb = world.Db())
            await world.Service(scanDb, clock).ScanAsync(world.Directive, ExpectationProbeInput.None, CancellationToken.None);
        await using var secondDb = world.Db();
        var second = await new ExpectationSnapshotReader(new ExpectationSnapshotStore(secondDb)).ReadAsync(world.Directive,
            world.Digest, world.Now.AddMinutes(1), ExpectationProbeInput.None, CancellationToken.None);
        second.Notes.Count.ShouldBe(5);
        first.Notes.Select(n => n.NotificationId).Concat(second.Notes.Select(n => n.NotificationId))
            .Distinct().Count().ShouldBe(105);
        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var scanDb = world.Db())
            await world.Service(scanDb, clock).ScanAsync(world.Directive, ExpectationProbeInput.None, CancellationToken.None);
        await using var verify = world.Db();
        (await verify.ExpectationEpisodes.CountAsync(e => e.ResolvedAt == null)).ShouldBe(105);
    }

    [Test]
    [Arguments(500)]
    [Arguments(1500)]
    public async Task C650_Note_scan_cost_is_bounded_at_history_scale(int historySize)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await ExpectationTestWorld.CreateAsync(schema.ConnectionString);
        var taskId = Guid.NewGuid();
        await using (var db = world.Db())
        {
            db.AgentTasks.Add(world.Task(taskId, AgentTaskStatus.Succeeded, world.Now.AddMinutes(-30)));
            db.SessionQueuedMessages.AddRange(Enumerable.Range(1, historySize).Select(i =>
            {
                var note = Note(world, taskId, i);
                note.Status = QueuedMessageStatus.Sent;
                note.DeliveryAttempts = 1;
                note.LastDeliveryBaselineSequence = 0;
                note.LastDeliveryStartedAt = world.Now.AddMinutes(-1);
                return note;
            }));
            await db.SaveChangesAsync();
        }

        var probe = new NoteReadProbe();
        var reading = new DbContextOptionsBuilder<AppDbContext>(world.Options).AddInterceptors(probe).Options;
        await using var firstDb = new AppDbContext(reading);
        var first = await new ExpectationSnapshotReader(new ExpectationSnapshotStore(firstDb)).ReadAsync(world.Directive,
            world.Digest, world.Now, ExpectationProbeInput.None, CancellationToken.None);
        first.Notes.Count.ShouldBe(100);
        first.NoteCoverageIncomplete.ShouldBeTrue();
        first.NextNoteQueueCursorId.ShouldNotBeNull();
        probe.Queries.ShouldBeGreaterThan(0);
        probe.Queries.ShouldBeLessThan(historySize);
        probe.OutboxPageLimits.Count.ShouldBe(1, probe.Describe());
        probe.OutboxPageLimits.Single().ShouldBe(101, probe.Describe());
        probe.QueuePageLimits.Count.ShouldBe(1, probe.Describe());
        probe.QueuePageLimits.Single().ShouldBe(101, probe.Describe());

        var clock = new FakeTimeProvider(new DateTimeOffset(world.Now, TimeSpan.Zero));
        await using (var scanDb = world.Db())
            await world.Service(scanDb, clock).ScanAsync(world.Directive,
                ExpectationProbeInput.None, CancellationToken.None);
        await using var nextDb = world.Db();
        var next = await new ExpectationSnapshotReader(new ExpectationSnapshotStore(nextDb)).ReadAsync(world.Directive,
            world.Digest, world.Now.AddMinutes(1), ExpectationProbeInput.None, CancellationToken.None);
        next.Notes.Count.ShouldBe(100);
        first.CheckedNoteIds.Intersect(next.CheckedNoteIds).ShouldBeEmpty();
    }

    [Test]
    public async Task C650_More_than_one_page_of_delivered_notes_clears_episode_and_scan()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await ExpectationTestWorld.CreateAsync(schema.ConnectionString);
        var taskId = Guid.NewGuid();
        var notes = Enumerable.Range(1, 105).Select(i => Note(world, taskId, i)).ToList();
        await using (var db = world.Db())
        {
            db.AgentTasks.Add(world.Task(taskId, AgentTaskStatus.Succeeded, world.Now.AddMinutes(-30)));
            db.SessionQueuedMessages.AddRange(notes);
            await db.SaveChangesAsync();
        }
        var clock = new FakeTimeProvider(new DateTimeOffset(world.Now, TimeSpan.Zero));
        await using (var db = world.Db())
            await world.Service(db, clock).ScanAsync(world.Directive, ExpectationProbeInput.None, CancellationToken.None);
        await using (var db = world.Db())
        {
            foreach (var (note, index) in notes.Select((note, index) => (note, index)))
            {
                await db.SessionQueuedMessages.Where(row => row.Id == note.Id).ExecuteUpdateAsync(u => u
                    .SetProperty(row => row.Status, QueuedMessageStatus.Sent)
                    .SetProperty(row => row.DeliveryAttempts, 1)
                    .SetProperty(row => row.LastDeliveryBaselineSequence, 0L)
                    .SetProperty(row => row.LastDeliveryStartedAt, world.Now.AddSeconds(-1)));
                db.TranscriptEntries.Add(ExpectationTestWorld.Transcript(world.OwnedSessionId, index + 1,
                    TranscriptKinds.UserPrompt, world.Now, note.Body));
            }
            await db.SaveChangesAsync();
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var db = world.Db())
            await world.Service(db, clock).ScanAsync(world.Directive, ExpectationProbeInput.None, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var db = world.Db())
            await world.Service(db, clock).ScanAsync(world.Directive, ExpectationProbeInput.None, CancellationToken.None);
        await using var read = world.Db();
        (await read.ExpectationEpisodes.CountAsync(row => row.ResolvedAt == null)).ShouldBe(0);
        (await read.ExpectationWatchStates.SingleAsync()).LastSuccessfulScanAt.ShouldBe(world.Now.AddMinutes(2));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C650_Confirmed_and_canceled_notes_clear_even_outside_the_page(bool pagedHistory)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await ExpectationTestWorld.CreateAsync(schema.ConnectionString);
        var taskId = Guid.NewGuid();
        var (source, outbox) = ExpectationTestWorld.Note(taskId, world.OwnedSessionId,
            LandNotificationState.AwaitingReceipt, world.Now.AddMinutes(-11));
        var queueOnly = Note(world, taskId, 1);
        await using (var db = world.Db())
        {
            db.AgentTasks.Add(world.Task(taskId, AgentTaskStatus.Succeeded, world.Now.AddMinutes(-30)));
            db.AgentTaskEvents.Add(source);
            db.AgentTaskLandNotifications.Add(outbox);
            db.SessionQueuedMessages.Add(queueOnly);
            await db.SaveChangesAsync();
        }
        var clock = new FakeTimeProvider(new DateTimeOffset(world.Now, TimeSpan.Zero));
        await using (var db = world.Db())
            await world.Service(db, clock).ScanAsync(world.Directive, ExpectationProbeInput.None, CancellationToken.None);
        await using (var db = world.Db())
        {
            (await db.ExpectationEpisodes.CountAsync(e => e.ResolvedAt == null
                && e.Kind == ExpectationEpisodeKind.UndeliveredNote)).ShouldBe(2);
            await db.AgentTaskLandNotifications.Where(n => n.Id == outbox.Id).ExecuteUpdateAsync(u => u
                .SetProperty(n => n.State, LandNotificationState.Confirmed)
                .SetProperty(n => n.ConfirmedAt, world.Now));
            await db.SessionQueuedMessages.Where(n => n.Id == queueOnly.Id).ExecuteUpdateAsync(u => u
                .SetProperty(n => n.Status, QueuedMessageStatus.Canceled)
                .SetProperty(n => n.CanceledAt, world.Now));
            if (pagedHistory)
            {
                db.SessionQueuedMessages.AddRange(Enumerable.Range(2, 105).Select(i =>
                {
                    var note = Note(world, taskId, i);
                    note.CreatedAt = world.Now.AddMinutes(-20);
                    return note;
                }));
                await db.SaveChangesAsync();
            }
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var db = world.Db())
            await world.Service(db, clock).ScanAsync(world.Directive, ExpectationProbeInput.None, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var db = world.Db())
            await world.Service(db, clock).ScanAsync(world.Directive, ExpectationProbeInput.None, CancellationToken.None);
        await using var read = world.Db();
        var targets = new[] { ExpectationSubjects.Note(world.Directive.Id, outbox.Id),
            ExpectationSubjects.Note(world.Directive.Id, queueOnly.Id) };
        (await read.ExpectationEpisodes.AsNoTracking()
            .Where(e => targets.Contains(e.SubjectKey)).ToListAsync())
            .ShouldAllBe(e => e.ResolvedAt == world.Now.AddMinutes(2));
        if (pagedHistory)
            (await read.ExpectationEpisodes.CountAsync(e => e.ResolvedAt == null
                && e.Kind == ExpectationEpisodeKind.UndeliveredNote)).ShouldBe(105);
    }

    [Test]
    public async Task C650_Three_pages_of_still_owed_notes_never_resolve_between_scans()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await ExpectationTestWorld.CreateAsync(schema.ConnectionString);
        var taskId = Guid.NewGuid();
        var notes = Enumerable.Range(1, 205).Select(i => Note(world, taskId, i)).ToList();
        await using (var db = world.Db())
        {
            db.AgentTasks.Add(world.Task(taskId, AgentTaskStatus.Succeeded, world.Now.AddMinutes(-30)));
            db.SessionQueuedMessages.AddRange(notes);
            await db.SaveChangesAsync();
        }

        var clock = new FakeTimeProvider(new DateTimeOffset(world.Now, TimeSpan.Zero));
        for (var scan = 0; scan < 3; scan++)
        {
            await using (var db = world.Db())
                await world.Service(db, clock).ScanAsync(world.Directive,
                    ExpectationProbeInput.None, CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        await using var read = world.Db();
        (await read.ExpectationEpisodes.CountAsync(e => e.Kind == ExpectationEpisodeKind.UndeliveredNote
            && e.ResolvedAt == null)).ShouldBe(notes.Count);
        (await read.ExpectationEpisodes.CountAsync(e => e.Kind == ExpectationEpisodeKind.UndeliveredNote
            && e.ResolvedAt != null)).ShouldBe(0);
    }

    private static SessionQueuedMessage Note(ExpectationTestWorld world, Guid taskId, int sequence)
    {
        var row = ExpectationTestWorld.Queued(Guid.NewGuid(), world.OwnedSessionId,
            QueuedMessageStatus.Pending, world.Now.AddMinutes(-11), sequence);
        row.Origin = QueuedMessageOrigin.Delegation;
        row.SourceTaskId = taskId;
        row.NoteHeader = "Completion for task " + taskId.ToString("D");
        row.Body = "[task " + taskId.ToString("D") + "] completed " + sequence;
        return row;
    }

    private sealed class InsertPrompt(ExpectationTestWorld world, SessionQueuedMessage queue) : IExpectationCatchUp
    {
        public int Calls { get; private set; }
        public async Task CatchUpAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
        {
            Calls++;
            sessionIds.ShouldContain(world.OwnedSessionId);
            await using var db = world.Db();
            db.TranscriptEntries.Add(ExpectationTestWorld.Transcript(world.OwnedSessionId, 1,
                TranscriptKinds.UserPrompt, world.Now, queue.Body));
            await db.SaveChangesAsync(ct);
        }
    }
    private sealed class NeverHeld : IModelAvailability
    {
        public Task<bool> IsHeldAsync(AgentKind kind, string alias, CancellationToken ct) => Task.FromResult(false);
    }

    /// <summary>
    /// Counts reader commands and the LIMIT/FETCH page size on each note table.
    /// Each of the outbox and queue page queries must carry its own 101
    /// (100 plus the incomplete-page probe), for every history size.
    /// </summary>
    private sealed class NoteReadProbe : DbCommandInterceptor
    {
        public int Queries { get; private set; }
        public List<int> OutboxPageLimits { get; } = [];
        public List<int> QueuePageLimits { get; } = [];
        private readonly List<string> _sql = [];

        public string Describe()
        {
            var sample = string.Join(" || ", _sql.Take(8).Select(sql => sql.Length <= 240 ? sql : sql[..240]));
            return $"queries={Queries} outbox=[{string.Join(",", OutboxPageLimits)}] queue=[{string.Join(",", QueuePageLimits)}] sql={sample}";
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Note(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Note(command);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }

        private void Note(DbCommand command)
        {
            Queries++;
            var text = command.CommandText ?? "";
            if (_sql.Count < 12)
                _sql.Add(text.Replace('\n', ' ').Replace('\r', ' '));
            var outbox = text.Contains("AgentTaskLandNotifications", StringComparison.Ordinal);
            var queue = text.Contains("SessionQueuedMessages", StringComparison.Ordinal);
            if (!outbox && !queue)
                return;
            if (TryReadLimit(text, "LIMIT", out var literal, out var name)
                || TryReadLimit(text, "FETCH", out literal, out name))
                Add(command, literal, name, outbox, queue);
        }

        private void Add(DbCommand command, int? literal, string? name, bool outbox, bool queue)
        {
            if (literal is int limit)
            {
                Record(limit, outbox, queue);
                return;
            }
            if (name is null)
                return;
            var wanted = name.TrimStart('@', ':');
            foreach (DbParameter parameter in command.Parameters)
            {
                var actual = parameter.ParameterName.TrimStart('@', ':');
                if (!string.Equals(actual, wanted, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (parameter.Value is int number)
                    Record(number, outbox, queue);
                else if (parameter.Value is long wide && wide is >= 0 and <= int.MaxValue)
                    Record((int)wide, outbox, queue);
            }
        }

        private void Record(int limit, bool outbox, bool queue)
        {
            if (outbox)
                OutboxPageLimits.Add(limit);
            if (queue)
                QueuePageLimits.Add(limit);
        }

        private static bool TryReadLimit(string text, string keyword, out int? literal, out string? name)
        {
            literal = null;
            name = null;
            var index = text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
                return false;
            var cursor = index + keyword.Length;
            while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
                cursor++;
            if (text.AsSpan(cursor).StartsWith("NEXT", StringComparison.OrdinalIgnoreCase))
            {
                cursor += 4;
                while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
                    cursor++;
            }
            if (cursor < text.Length && char.IsDigit(text[cursor]))
            {
                var start = cursor;
                while (cursor < text.Length && char.IsDigit(text[cursor]))
                    cursor++;
                if (int.TryParse(text.AsSpan(start, cursor - start), out var value))
                    literal = value;
                return true;
            }
            if (cursor >= text.Length || text[cursor] is not ('@' or ':'))
                return false;
            var token = cursor;
            cursor++;
            while (cursor < text.Length && (char.IsLetterOrDigit(text[cursor]) || text[cursor] == '_'))
                cursor++;
            name = text[token..cursor];
            return true;
        }
    }
}
