using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The runner lists an ended session for as long as it retains it. The reconciler compares the stored exit evidence
/// first and locks only the rows a snapshot would change or contradict; those are still decided on the locked row.
/// </summary>
[Category("Integration")]
public sealed class SessionReconciliationExitEvidenceTests
{
    private static readonly DateTime Generation = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Test]
    public async Task Unchanged_ended_sessions_take_no_lock_and_no_command_of_their_own()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var one = await SeedAsync(schema, 1);
        var probe = new CommandProbe();
        (await ScanAsync(schema, one, probe)).ShouldBe(0);
        var forOne = probe.Commands.Count;

        var many = one.Concat(await SeedAsync(schema, 40)).ToList();
        probe = new CommandProbe();
        (await ScanAsync(schema, many, probe)).ShouldBe(0);

        probe.Locks.ShouldBe(0);
        probe.Commands.Count.ShouldBe(forOne, string.Join(Environment.NewLine, probe.Commands));
    }

    /// <summary>
    /// Every kind of difference ends as the rule run on each row did before, and a lock is taken for exactly the rows
    /// the rule writes or refuses.
    /// </summary>
    [Test]
    public async Task Every_kind_of_difference_ends_as_the_exit_rule_decides_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var id = Guid.Empty;
        ProcessStopIntentDto Intent(ProcessStopProvenance provenance = ProcessStopProvenance.LiveIssuer,
            ProcessStopOutcome outcome = ProcessStopOutcome.Issued, bool durable = false) => new()
        {
            RequestId = Guid.Parse("11111111-1111-1111-1111-111111111111"), SessionId = id, AcceptedStartedAt = Generation,
            IssuerBootId = Guid.Parse("22222222-2222-2222-2222-222222222222"), RequestedAtUtc = Generation, TargetPid = 7,
            Target = ProcessStopTarget.Child, AttemptedSignal = 9, Path = ProcessStopPath.ProcessTree,
            Outcome = outcome, Provenance = provenance, Durable = durable,
        };
        var cases = new List<(string Name, bool Locks, AgentSession Stored, SessionRunnerSessionDto Snapshot)>();
        void Case(string name, bool locks, int? code, int? signal, Func<string?>? stored, int? newCode, int? newSignal,
            Func<ProcessStopIntentDto?>? seen = null, DateTime? generation = null, SessionStatus status = SessionStatus.Stopped)
        {
            id = Guid.NewGuid();
            var row = Session(id, status);
            (row.ExitCode, row.ExitSignal, row.ExitStopIntentJson) = (code, signal, stored?.Invoke());
            cases.Add((name, locks, row, Exited(id, newCode, newSignal, seen?.Invoke(), generation ?? Generation)));
        }
        string Text(ProcessStopIntentDto intent) => JsonSerializer.Serialize(intent, Json);

        Case("same pair", false, 0, 0, null, 0, 0);
        Case("nothing known", false, null, null, null, null, null);
        Case("replay without the pair", false, 0, 9, null, null, null);
        Case("negative signal is unknown", false, 1, null, null, 1, -1);
        Case("same intent", false, 0, 9, () => Text(Intent()), 0, 9, () => Intent());
        Case("weaker intent", false, 0, 9, () => Text(Intent()), 0, 9, () => Intent(ProcessStopProvenance.RecoveredUnverified));
        Case("intent of another generation", false, 0, 9, null, 0, 9, () => Intent() with { AcceptedStartedAt = Generation.AddDays(1) });
        Case("snapshot of another generation", false, null, null, null, 0, 9, generation: Generation.AddDays(1));
        Case("code arrives", true, null, null, null, 3, null);
        Case("signal arrives", true, 0, null, null, 0, 9);
        Case("complete pair replaces a legacy code", true, -1, null, null, 0, 9);
        Case("conflicting signal", true, 0, 9, null, 0, 15);
        Case("conflicting code", true, 0, 0, null, 1, 0);
        Case("conflicting legacy code", true, 0, null, null, 1, null);
        Case("intent arrives", true, 0, 9, null, 0, 9, () => Intent());
        Case("live intent over a recovered one", true, 0, 9, () => Text(Intent(ProcessStopProvenance.RecoveredUnverified)), 0, 9, () => Intent());
        Case("issued over requested", true, 0, 9, () => Text(Intent(outcome: ProcessStopOutcome.Requested)), 0, 9, () => Intent());
        Case("durable over the same intent", true, 0, 9, () => Text(Intent()), 0, 9, () => Intent(durable: true));
        Case("unreadable stored intent", true, 0, 9, () => "{", 0, 9, () => Intent());
        Case("failed row, code arrives", true, null, null, null, 1, 0, status: SessionStatus.Failed);

        var refused = 0;
        var expected = new Dictionary<string, (int?, int?, string?)>();
        foreach (var (name, _, stored, snapshot) in cases)
        {
            var row = Session(stored.Id, stored.Status);
            (row.ExitCode, row.ExitSignal, row.ExitStopIntentJson) = (stored.ExitCode, stored.ExitSignal, stored.ExitStopIntentJson);
            if (SessionGeneration.Equal(snapshot.AcceptedStartedAt, row.StartedAt)
                && !SessionExitEvidence.Apply(row, snapshot.ExitCode, snapshot.ExitSignal, snapshot.ExitStopIntent))
                refused++;
            expected[name] = (row.ExitCode, row.ExitSignal, row.ExitStopIntentJson);
        }
        await using (var seed = Db(schema))
        {
            seed.AgentSessions.AddRange(cases.Select(c => c.Stored));
            await seed.SaveChangesAsync();
        }

        var probe = new CommandProbe();
        var log = new WarningLog();
        await ScanAsync(schema, cases.Select(c => c.Snapshot).ToList(), probe, log);

        await using var verify = Db(schema);
        var rows = await verify.AgentSessions.AsNoTracking().ToDictionaryAsync(s => s.Id);
        foreach (var (name, _, stored, _) in cases)
        {
            var row = rows[stored.Id];
            (row.ExitCode, row.ExitSignal, row.ExitStopIntentJson).ShouldBe(expected[name], name);
            row.Status.ShouldBe(stored.Status, name);
        }
        refused.ShouldBe(3);
        log.Conflicts.ShouldBe(refused);
        probe.Locks.ShouldBe(cases.Count(c => c.Locks));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_change_after_the_comparison_is_caught_by_the_next_pass(bool sameContext)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var snapshots = await SeedAsync(schema, 1);
        var id = snapshots[0].SessionId;
        var probe = new CommandProbe();
        await using var first = Db(schema, probe);
        // The comparison has read complete evidence; another writer then leaves the row without its signal.
        probe.AfterRead = ("rt.reconcile.exit-evidence", () => UpdateAsync(schema, id, s => s.ExitSignal = null));
        await Service(first, snapshots).ScanAsync(default);
        probe.Fired.ShouldBeTrue();
        probe.Locks.ShouldBe(0);
        (await ReadAsync(schema, id)).ExitSignal.ShouldBeNull();

        await using var fresh = Db(schema, probe);
        await Service(sameContext ? first : fresh, snapshots).ScanAsync(default);

        probe.Locks.ShouldBe(1);
        (await ReadAsync(schema, id)).ExitSignal.ShouldBe(0);
    }

    [Test]
    public async Task A_row_that_changes_before_its_lock_is_decided_on_the_locked_state()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        // Both look incomplete to the comparison. Before the first lock one is resumed and the other gets its first pair.
        var snapshots = await SeedAsync(schema, 2, signal: null);
        var (resumed, observed) = (snapshots[0].SessionId, snapshots[1].SessionId);
        var probe = new CommandProbe();
        probe.BeforeRead = ("FOR UPDATE", async () =>
        {
            await UpdateAsync(schema, resumed, s =>
            {
                (s.Status, s.StartedAt, s.ExitCode) = (SessionStatus.Running, Generation.AddDays(1), null);
            });
            await UpdateAsync(schema, observed, s => s.ExitSignal = 15);
        });
        var log = new WarningLog();
        await ScanAsync(schema, snapshots, probe, log);

        probe.Fired.ShouldBeTrue();
        probe.Locks.ShouldBe(2);
        var live = await ReadAsync(schema, resumed);
        (live.Status, live.ExitCode, live.ExitSignal).ShouldBe((SessionStatus.Running, (int?)null, (int?)null));
        (await ReadAsync(schema, observed)).ExitSignal.ShouldBe(15);
        log.Conflicts.ShouldBe(1);
    }

    private static async Task<List<SessionRunnerSessionDto>> SeedAsync(IsolatedTestSchema schema, int count, int? signal = 0)
    {
        var rows = Enumerable.Range(0, count).Select(_ => Session(Guid.NewGuid(), SessionStatus.Stopped)).ToList();
        rows.ForEach(r => (r.ExitCode, r.ExitSignal) = (0, signal));
        await using var db = Db(schema);
        db.AgentSessions.AddRange(rows);
        await db.SaveChangesAsync();
        return rows.Select(r => Exited(r.Id, 0, 0, null, Generation)).ToList();
    }

    private static AgentSession Session(Guid id, SessionStatus status) => new()
    {
        Id = id, DefinitionName = "claude", Cwd = "/synthetic", Status = status, CreatedAt = Generation, StartedAt = Generation,
        LastSeenAt = Generation, EndedAt = Generation, TerminationSource = SessionTerminationSource.ProcessExit,
    };

    private static SessionRunnerSessionDto Exited(Guid id, int? code, int? signal, ProcessStopIntentDto? intent, DateTime generation) =>
        new(id, Pid: 1, StartedAt: generation, Status: "Exited", ExitCode: code, ExitReason: Antiphon.Server.Application.Interfaces.AgentExitReason.Unknown,
            LastSequence: 1, AcceptedStartedAt: generation, ExitSignal: signal, ExitStopIntent: intent);

    private static AppDbContext Db(IsolatedTestSchema schema, params IInterceptor[] interceptors) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, interceptors));

    private static SessionReconciliationService Service(AppDbContext db, IReadOnlyList<SessionRunnerSessionDto> sessions,
        ILogger<SessionReconciliationService>? log = null) =>
        SessionReconciliationServiceTests.BuildService(db, new SessionReconciliationServiceTests.FakeRunnerClient { Sessions = sessions },
            new MockEventBus(), launchResumeEnabled: false, logger: log);

    private static async Task<int> ScanAsync(IsolatedTestSchema schema, IReadOnlyList<SessionRunnerSessionDto> sessions,
        CommandProbe probe, WarningLog? log = null)
    {
        await using var db = Db(schema, probe);
        return await Service(db, sessions, log).ScanAsync(default);
    }

    private static async Task UpdateAsync(IsolatedTestSchema schema, Guid id, Action<AgentSession> change)
    {
        await using var db = Db(schema);
        change(await db.AgentSessions.SingleAsync(s => s.Id == id));
        await db.SaveChangesAsync();
    }

    private static async Task<AgentSession> ReadAsync(IsolatedTestSchema schema, Guid id)
    {
        await using var db = Db(schema);
        return await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id);
    }

    private sealed class CommandProbe : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public int Locks => Commands.Count(c => c.Contains("FOR UPDATE"));
        public (string Text, Func<Task> Run)? BeforeRead { get; set; }
        public (string Text, Func<Task> Run)? AfterRead { get; set; }
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            await FireAsync(BeforeRead, command);
            return result;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            await FireAsync(AfterRead, command);
            return result;
        }

        private async Task FireAsync((string Text, Func<Task> Run)? hook, DbCommand command)
        {
            if (Fired || hook is not { } due || !command.CommandText.Contains(due.Text)) return;
            Fired = true;
            await due.Run();
        }
    }

    private sealed class WarningLog : ILogger<SessionReconciliationService>
    {
        public int Conflicts { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Conflicting terminal exit snapshot")) Conflicts++;
        }
    }
}
