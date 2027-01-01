using System.Data.Common;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class Card2913ReadTests
{
    private static readonly DateTime At = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Receipt_matches_the_full_ordered_scan_but_only_sends_pages_through_the_hit(bool completion, bool inTransaction)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var probe = new ReadProbe();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, probe));
        var session = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession
        {
            Id = session, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Cwd = Path.GetTempPath(),
            Status = SessionStatus.Stopped, Cols = 80, Rows = 24, CreatedAt = At, StartedAt = At, LastSeenAt = At,
        });

        const string early = "first eligible receipt";
        const string late = "complete message with a distinctive ending";
        const string queued = "only in a queued prompt";
        const string weak = "ok!";
        const int pageSize = 1536;
        TranscriptEntry Prompt(long seq, string? text, string kind = TranscriptKinds.UserPrompt) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session, Sequence = seq, Kind = kind, Text = text,
            Timestamp = seq < 10 ? At.AddSeconds(-1) : At, CreatedAt = At,
        };
        var rows = new List<TranscriptEntry>
        {
            Prompt(9, late), Prompt(11, null), Prompt(12, late, TranscriptKinds.AssistantText),
            Prompt(13, queued, TranscriptKinds.QueuedUserPrompt), Prompt(14, early),
        };
        // Leave sequence gaps, a clipped copy, a match on the first row of page three and a duplicate.
        for (var i = 1; i < 2 * pageSize; i++)
            rows.Add(Prompt(14 + 3 * i, i == pageSize ? late[..22] : "unrelated"));
        rows.Add(Prompt(20000, late.Replace(" ", "\r\n")));
        rows.Add(Prompt(20004, late));
        rows.Add(Prompt(20005, "prefix " + weak));
        db.TranscriptEntries.AddRange(rows.AsEnumerable().Reverse());
        await db.SaveChangesAsync();
        // The provider-warning writer already holds a read-committed transaction.
        await using var transaction = inTransaction ? await db.Database.BeginTransactionAsync() : null;
        var costs = new List<(string Body, int Commands, int Largest)>();
        foreach (var body in new[] { early, late, queued, weak, "absent from this transcript" })
        {
            var task = TaskRow();
            task.ParentSessionId = session;
            task.Result = body;
            task.CompletedAt = At;
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            var message = new SessionQueuedMessage
            {
                AgentSessionId = session, SourceTaskId = task.Id, Origin = QueuedMessageOrigin.Delegation,
                ConversationKey = "task:" + task.Id, ContentDigest = DelegationNoteDigest.Compute(body),
                Body = body, CreatedAt = At, LastDeliveryBaselineSequence = body == weak ? null : 9,
                LastDeliveryStartedAt = body == weak ? At : At.AddMinutes(1),
            };
            var expected = rows.Where(p => p.Text != null && (body == weak ? p.Timestamp >= At : p.Sequence > 9)
                    && (p.Kind == TranscriptKinds.UserPrompt || !completion && p.Kind == TranscriptKinds.QueuedUserPrompt))
                .OrderBy(p => p.Sequence).FirstOrDefault(p => !completion ? LandNoteReceipt.IsReceipt(body, p.Text!)
                    : PromptSubmissionMatch.RequiresTextMatch(body) ? PromptSubmissionMatch.IsCompleteIn(body, p.Text)
                    : p.Text!.Contains(body, StringComparison.Ordinal));
            probe.Reads.Clear();
            // A second connection backfills a gap after page one. A single ordered
            // SELECT cannot see that new, earlier match on the way to the original hit.
            if (body == late)
                probe.AfterPromptPage = async () =>
                {
                    await using var writer = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
                    writer.TranscriptEntries.Add(Prompt(15000, late));
                    await writer.SaveChangesAsync();
                };
            if (completion)
            {
                await CompletionNoteStamp.RecordReceiptsAsync(db, [message], default);
                await db.Entry(task).ReloadAsync();
                task.ReceivedReportPromptSequence.ShouldBe(expected?.Sequence, body);
            }
            else
            {
                var note = new AgentTaskLandNotification { Kind = LandNotificationKind.Outcome };
                var receipt = await new LandNotificationStore(db).FindReceiptAsync(session, note, message, body, 0, default);
                (receipt?.Sequence).ShouldBe(expected?.Sequence, body);
                (receipt?.Text).ShouldBe(expected?.Text, body);
            }
            var pages = probe.Reads.Where(r => ReadProbe.IsPromptPage(r.Sql)).ToList();
            if (!completion && !inTransaction) pages.ShouldAllBe(p => ReceiptScanRecognizer.IsReceiptScan(p.Sql));
            costs.Add((body, pages.Count, pages.Max(p => p.Rows)));
        }
        costs.Max(c => c.Largest).ShouldBeLessThanOrEqualTo(pageSize, "including rows drained by the driver");
        costs.Single(c => c.Body == early).Commands.ShouldBe(1);
        costs.Single(c => c.Body == late).Commands.ShouldBe(3);
        costs.Max(c => c.Commands).ShouldBe(3);
    }

    [Test]
    public async Task Warm_pool_keeps_the_newest_eligible_task_per_agent_without_reading_payloads()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var probe = new ReadProbe();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, probe));
        Guid[] pool = [Guid.NewGuid(), Guid.NewGuid()];
        var source = TaskRow();
        var landing = new AgentTaskLanding { Id = Guid.NewGuid(), TaskId = source.Id, CreatedAt = At, UpdatedAt = At };
        db.AgentTasks.Add(source);
        db.AgentTaskLandings.Add(landing);
        void Add(Guid agent, string? runner, int minute, Guid? operation = null)
        {
            var task = TaskRow();
            task.AgentId = agent;
            task.RunnerId = runner;
            task.CreatedAt = At.AddMinutes(minute);
            task.SourceLandingOperationId = operation;
            task.Goal = new string('g', 4096);
            if (runner == " LOCAL ") task.Status = AgentTaskStatus.Blocked;
            db.AgentTasks.Add(task);
        }
        Add(pool[0], "old", 1);
        Add(pool[1], "other", 2);
        Add(pool[0], "new", 3);
        Add(pool[0], " LOCAL ", 4);
        Add(pool[1], "sourced", 5, landing.Id);
        Add(pool[1], "\t", 6);
        Add(Guid.NewGuid(), "outside", 7);
        for (var i = 0; i < 40; i++) Add(pool[1], null, i + 10);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var former = await db.AgentTasks.AsNoTracking().Where(t => t.AgentId != null && pool.Contains(t.AgentId.Value))
            .OrderByDescending(t => t.CreatedAt).ToListAsync();
        probe.Reads.Clear();
        var actual = await Phase9DispatcherStore.Create(db).ListWarmPoolRunnerTasksNewestFirstAsync(pool, default);
        foreach (var parking in new[] { true, false })
        {
            bool Owns(string? runner, AgentTaskStatus status, Guid? operation) =>
                !string.IsNullOrWhiteSpace(runner) && (!RunnerRequestIntent.IsDesktopAlias(runner)
                    || status == AgentTaskStatus.Blocked && parking) && operation == null;
            var expected = former.Where(t => Owns(t.RunnerId, t.Status, t.SourceLandingOperationId))
                .DistinctBy(t => t.AgentId).Select(t => t.Id);
            actual.Where(t => TerminalRunnerSeatReleaseService.EligibleForAutomaticPath(
                    t.RunnerId, t.Status, t.SourceLandingOperationId, parking))
                .DistinctBy(t => t.AgentId).Select(t => t.Id).ShouldBe(expected);
        }
        var read = probe.For("AgentTasks").ShouldHaveSingleItem();
        read.Rows.ShouldBeLessThanOrEqualTo(6);
        read.Columns.ShouldBeLessThanOrEqualTo(5);
    }

    [Test]
    public async Task Health_sweep_matches_full_classification_with_only_disk_ids_and_ref_owners()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var probe = new ReadProbe();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, probe));
        var repo = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var shortOnly = TaskRow();
        shortOnly.Id = shortOnly.RootTaskId = Guid.Parse("aabbccdd-ffff-ffff-ffff-ffffffffffff");
        var owner = TaskRow();
        owner.RepoPath = repo;
        owner.DesktopWorkspaceKind = DesktopWorkspaceKind.RefOnly;
        owner.WorktreeBranch = "refs/heads/feat/card-task-12345678";
        owner.TaskRefWorkspaceBindingId = Guid.NewGuid();
        db.AgentTasks.AddRange(shortOnly, owner);
        for (var i = 0; i < 200; i++)
        {
            var unrelated = TaskRow();
            unrelated.RepoPath = repo;
            unrelated.WorktreePath = Path.Combine(repo, "old");
            db.AgentTasks.Add(unrelated);
        }
        await db.SaveChangesAsync();
        var all = await db.AgentTasks.AsNoTracking().Select(t => new WorktreeHealthService.TaskRow(
            t.Id, t.Status, t.RepoPath, t.WorktreePath, t.WorktreeBranch)
            { DesktopWorkspaceKind = t.DesktopWorkspaceKind, TaskRefWorkspaceBindingId = t.TaskRefWorkspaceBindingId })
            .ToListAsync();
        var entries = new[] { "AABBCCDD", "12345678", "deadbeef" }.Select(id => new DelegateWorktreeScanEntry(
            repo, Path.Combine(repo, id), "feat/card-task-" + id, id, true, true, null, false, false)).ToList();
        var expected = WorktreeHealthService.Classify(entries,
            all.GroupBy(t => DelegationReportFormatter.Short(t.Id))
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase),
            all.Where(t => t.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly).ToList());
        probe.Reads.Clear();
        var service = new WorktreeHealthService(new WorktreeHealthStore(db), new EfUnitOfWork(db),
            new ScanOnly(entries), Options.Create(new DelegationSettings { AllowedRoots = [] }),
            TimeProvider.System, NullLogger<WorktreeHealthService>.Instance);
        var report = await service.SweepAsync(default);
        report.Findings.Select(f => (f.Branch, f.Shape, f.TaskId, f.Detail)).Order()
            .ShouldBe(expected.Select(f => (f.Branch, f.Shape.ToString(), f.TaskId, f.Detail)).Order());
        var reads = probe.For("AgentTasks");
        reads.Sum(r => r.Rows).ShouldBeLessThanOrEqualTo(3, "one repo, the task with only a short id and the RefOnly owner");
        reads.Count.ShouldBeInRange(1, 2);
    }

    private sealed class ScanOnly(List<DelegateWorktreeScanEntry> entries) : IWorktreeManager
    {
        public Task<IReadOnlyList<DelegateWorktreeScanEntry>> ScanDelegateWorktreesAsync(string repoPath, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DelegateWorktreeScanEntry>>(entries);
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => throw new NotSupportedException();
        public Task TouchAsync(string worktreePath, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> PruneStaleAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    [Test]
    public async Task Overlap_only_looks_up_owners_who_can_change_the_fence()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var probe = new ReadProbe();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString, probe);
        await using var db = new AppDbContext(options);
        var repo = Path.Combine(Path.GetTempPath(), "repo");
        var key = WorkspaceReservationKey.For(Path.Combine(repo, "here"), "feat/test", repo);
        var refOnly = TaskRow();
        refOnly.DesktopWorkspaceKind = DesktopWorkspaceKind.RefOnly;
        var checkout = TaskRow();
        db.AgentTasks.AddRange(refOnly, checkout);
        var rows = new List<WorkspaceUseReservation>();
        void Add(Guid? owner, string path, string branch, string common) => rows.Add(new()
        {
            Id = Guid.NewGuid(), CanonicalPath = path, SourceFullRef = branch, CommonDirectory = common,
            TaskId = owner, Kind = WorkspaceReservationKind.Retirement, CreatedAt = At,
        });
        var other = Path.Combine(repo, "there");
        for (var i = 0; i < 1000; i++)
            Add(Guid.NewGuid(), other, "feat/other", repo);
        Add(Guid.NewGuid(), key.CanonicalPath, "", repo);
        Add(Guid.NewGuid(), other, "feat/test", other);
        Add(refOnly.Id, other, " feat/test ", Path.Combine(repo, ".git"));
        Add(refOnly.Id, other, "refs/heads/feat/test", repo);
        Add(checkout.Id, other, "feat/test", repo);
        Add(null, other, "feat/test", repo);
        db.WorkspaceUseReservations.AddRange(rows);
        await db.SaveChangesAsync();
        await using var services = new ServiceCollection().AddScoped(_ => new AppDbContext(options)).BuildServiceProvider();
        var journal = new WorkspaceReservationJournal(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var expected = rows.Where(r => WorkspaceReservationKey.Same(r.CanonicalPath, r.SourceFullRef, r.CommonDirectory, key)
                || r.TaskId == refOnly.Id && WorkspaceReservationKey.NormalizeRef(r.SourceFullRef) == key.SourceFullRef
                    && WorkspaceReservationKey.PathsEqual(
                        WorkspaceReservationKey.NormalizeRepository(r.CommonDirectory, r.CanonicalPath), key.CommonDirectory))
            .Select(r => r.Id).Order();
        probe.Reads.Clear();
        (await journal.ReadActiveAsync(key, default)).Select(r => r.Id).Order().ShouldBe(expected);
        var owners = probe.For("AgentTasks").ShouldHaveSingleItem();
        var unrelated = key with { SourceFullRef = "refs/heads/feat/new" };
        probe.Reads.Clear();
        (await journal.ReadActiveAsync(unrelated, default)).Single().TaskId.ShouldBe(rows[1000].TaskId);
        var redundant = probe.For("AgentTasks").Count;
        // A requester can still fence a row that has no task at all.
        Add(null, other, "feat/new", repo);
        db.WorkspaceUseReservations.Add(rows[^1]);
        await db.SaveChangesAsync();
        var request = new WorkspaceReservationCommand(unrelated with { CanonicalPath = Path.Combine(repo, "third") },
            WorkspaceReservationKind.Launch, refOnly.Id);
        (await journal.TryAdmitConsumerAsync(request, default)).Reason.ShouldBe("workspace_reserved");
        (await journal.TryAdmitConsumerAsync(request with { TaskId = checkout.Id }, default)).Accepted.ShouldBeTrue();
        owners.OwnerCount.ShouldBe(2, $"distinct task ids among {rows.Count - 1} active reservations");
        redundant.ShouldBe(0);
    }

    private static AgentTask TaskRow()
    {
        var id = Guid.NewGuid();
        return new AgentTask
        {
            Id = id, RootTaskId = id, Title = "task", Goal = "read probe", Status = AgentTaskStatus.Working,
            WorkingDirectory = Path.GetTempPath(), CreatedAt = At,
        };
    }

    private sealed record Read(string Sql, int Columns, int OwnerCount, int Rows);

    private sealed class ReadProbe : DbCommandInterceptor
    {
        public Func<Task>? AfterPromptPage { get; set; }
        public List<Read> Reads { get; } = [];
        public List<Read> For(string table) => Reads.Where(r => r.Sql.Contains($"FROM \"{table}\"", StringComparison.Ordinal)).ToList();

        public static bool IsPromptPage(string sql) => sql.Contains("FROM \"TranscriptEntries\"", StringComparison.Ordinal)
            || sql.StartsWith("FETCH ", StringComparison.Ordinal);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default) =>
            new(command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) || IsPromptPage(command.CommandText)
                ? new CountingReader(result) : result);

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (eventData.DataReader is CountingReader reader)
            {
                // Count what Npgsql would drain on close, even when the client breaks at the first match.
                while (await reader.ReadAsync(default)) { }
                var owners = command.Parameters.Cast<DbParameter>().Select(p => p.Value).OfType<Guid[]>().Sum(a => a.Length);
                Reads.Add(new Read(command.CommandText, reader.FieldCount, owners, reader.Rows));
                if (AfterPromptPage is { } after && IsPromptPage(command.CommandText))
                {
                    AfterPromptPage = null;
                    await after();
                }
            }
            return result;
        }
    }
}
