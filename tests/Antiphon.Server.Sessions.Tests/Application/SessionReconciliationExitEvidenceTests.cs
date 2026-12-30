using System.Data.Common;
using System.Diagnostics;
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
using Npgsql;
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
    public async Task C2883_Repair_two_get_deadlines_bound_each_pass_and_rotate_the_first_probe()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Db(schema);
        var sessions = Enumerable.Range(0, 4).Select(_ => LiveSession()).ToArray();
        db.AddRange(sessions);
        await db.SaveChangesAsync();
        var gets = new List<Guid>();
        var runner = new SessionReconciliationFixture.FakeRunnerClient
        {
            GetOverride = id =>
            {
                gets.Add(id);
                throw new TaskCanceledException("deadline");
            },
        };
        var service = SessionReconciliationFixture.BuildService(db, runner, new MockEventBus());

        for (var pass = 0; pass < 2; pass++)
        {
            (await service.ScanAsync(default)).ShouldBe(0);
            gets.Count.ShouldBe(2 * (pass + 1));
        }
        gets.Distinct().Count().ShouldBe(4);
        (await db.AgentSessions.AsNoTracking().CountAsync(s => s.Status == SessionStatus.Running)).ShouldBe(4);

        var silent = gets[0];
        runner.GetOverride = id => throw (id == silent
            ? new TaskCanceledException("deadline") : new KeyNotFoundException());
        (await service.ScanAsync(default)).ShouldBe(3);
        (await ReadAsync(schema, silent)).Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task C2890_One_buffer_deadline_probes_the_next_failed_session_in_the_same_pass()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Db(schema);
        var rows = new[] { Session(Guid.NewGuid(), SessionStatus.Failed), Session(Guid.NewGuid(), SessionStatus.Failed) };
        db.AddRange(rows);
        await db.SaveChangesAsync();
        var calls = 0;
        Guid? hung = null;
        var runner = new SessionReconciliationFixture.FakeRunnerClient
        {
            Sessions = rows.Select(s => Exited(s.Id, null, null, null, Generation) with { Status = "Running" }).ToList(),
            OnProbe = (id, _) =>
            {
                calls++;
                if (calls == 1)
                {
                    hung = id;
                    throw new OperationCanceledException();
                }

                return Task.CompletedTask;
            },
        };
        var service = SessionReconciliationFixture.BuildService(db, runner, new MockEventBus());

        (await service.ScanAsync(default)).ShouldBe(1);
        calls.ShouldBe(2);
        hung.ShouldNotBeNull();
        var saved = await db.AgentSessions.AsNoTracking().ToListAsync();
        saved.Single(s => s.Id == hung).Status.ShouldBe(SessionStatus.Failed);
        saved.Single(s => s.Id != hung).Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task C2883_A_local_only_inventory_deadline_is_not_an_empty_inventory()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Db(schema);
        var live = LiveSession();
        db.Add(live);
        await db.SaveChangesAsync();
        var runner = new SessionReconciliationFixture.FakeRunnerClient { ListError = new OperationCanceledException() };
        var service = SessionReconciliationFixture.BuildService(db, runner, new MockEventBus());
        (await service.ScanAsync(default)).ShouldBe(0);
        (await ReadAsync(schema, live.Id)).Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    [Arguments("cancel")]
    [Arguments("http")]
    public async Task C2883_A_failed_refresh_keeps_confirmed_absence_and_bounds_further_requests(string fault)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Db(schema);
        db.AddRange(LiveSession(), LiveSession(), LiveSession());
        await db.SaveChangesAsync();
        var gets = new List<Guid>();
        var runner = new SessionReconciliationFixture.FakeRunnerClient
        {
            GetOverride = id =>
            {
                gets.Add(id);
                if (gets.Count == 1)
                    throw new HttpRequestException("missing", null, System.Net.HttpStatusCode.NotFound);
                if (fault == "cancel") throw new TaskCanceledException("deadline");
                throw new HttpRequestException("runner unavailable");
            },
        };
        var bus = new MockEventBus();
        var service = SessionReconciliationFixture.BuildService(db, runner, bus, launchResumeEnabled: false);

        (await service.ScanAsync(default)).ShouldBe(1);
        gets.Count.ShouldBe(fault == "cancel" ? 3 : 2);
        bus.PublishedEvents.Count(e => e.EventName == "SessionExited").ShouldBe(1);
        var rows = await db.AgentSessions.AsNoTracking().ToListAsync();
        rows.Single(s => s.Id == gets[0]).Status.ShouldBe(SessionStatus.Failed);
        rows.Where(s => s.Id != gets[0]).ShouldAllBe(s => s.Status == SessionStatus.Running && s.EndedAt == null);

        runner.GetOverride = null;
        (await service.ScanAsync(default)).ShouldBe(2, "the next pass can ask this runner again");
    }

    /// <summary>
    /// One session answers 500, or its buffer read or kill hangs, on every pass. The other three must still be asked.
    /// Before the miss is recorded, the same first session ends every pass and the others stay at zero.
    /// </summary>
    [Test]
    [Arguments("get")]
    [Arguments("buffer")]
    [Arguments("kill")]
    public async Task C2890_One_session_fault_still_reaches_the_other_three_in_ten_passes(string fault)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Db(schema);
        var bad = Id(1);
        var others = new[] { Id(2), Id(3), Id(4) };
        var status = fault switch
        {
            "buffer" => SessionStatus.Failed,
            "kill" => SessionStatus.Stopped,
            _ => SessionStatus.Running,
        };
        var rows = new[] { bad }.Concat(others).Select(id =>
        {
            var row = status == SessionStatus.Running ? LiveSession() : Session(id, status);
            row.Id = id;
            return row;
        }).ToArray();
        db.AddRange(rows);
        await db.SaveChangesAsync();

        var seen = new List<Guid>();
        var runner = new SessionReconciliationFixture.FakeRunnerClient();
        if (fault == "get")
        {
            runner.GetOverride = id =>
            {
                seen.Add(id);
                if (id == bad)
                    throw new HttpRequestException("runner 500", null, System.Net.HttpStatusCode.InternalServerError);
                throw new KeyNotFoundException();
            };
        }
        else
        {
            runner.Sessions = rows.Select(r => Exited(r.Id, null, null, null, Generation) with { Status = "Running" }).ToList();
            if (fault == "buffer")
            {
                runner.OnProbe = (id, _) =>
                {
                    seen.Add(id);
                    if (id == bad)
                        throw new OperationCanceledException("deadline");
                    return Task.CompletedTask;
                };
            }
            else
            {
                runner.KillFault = id =>
                {
                    seen.Add(id);
                    return id == bad ? new OperationCanceledException("deadline") : null;
                };
            }
        }

        var service = SessionReconciliationFixture.BuildService(db, runner, new MockEventBus());
        for (var pass = 0; pass < 10; pass++)
            await service.ScanAsync(default);

        var reached = others.Count(id => seen.Contains(id));
        reached.ShouldBe(3, $"{fault}: {reached} of 3 others in 10 passes");
    }

    private static Guid Id(int n) => Guid.Parse($"00000000-0000-0000-0000-00000000000{n}");

    [Test]
    public async Task C2868_Stall_and_reconciliation_can_lock_the_same_live_and_ended_sessions()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var low = LiveSession();
        var high = Session(Guid.NewGuid(), SessionStatus.Stopped);
        if (low.Id.CompareTo(high.Id) > 0) (low.Id, high.Id) = (high.Id, low.Id);
        await using var stall = Db(schema);
        stall.AddRange(high, low);
        await stall.SaveChangesAsync();
        using var deadline = new CancellationTokenSource(CapacityLockProbe.Deadline);
        var ct = deadline.Token;
        var probe = new CommandProbe();
        await using var scan = Db(schema, probe);
        await scan.Database.OpenConnectionAsync(ct);
        var holder = ((NpgsqlConnection)scan.Database.GetDbConnection()).ProcessID;
        async Task ReserveBothAsync()
        {
            await using var transaction = await stall.Database.BeginTransactionAsync(ct);
            var rows = await new RunAttemptStallStore(stall).LockGenerationsAsync([high.Id, low.Id], ct);
            rows.Count.ShouldBe(2);
            await transaction.CommitAsync(ct);
        }

        // At the first lock, let the real ordered stall query run up to the held row.
        // If the ended (high) row was first, stall now holds low and the next lock closes the cycle.
        Task? reservation = null;
        probe.AfterRead = ("FOR ", async () =>
        {
            reservation = ReserveBothAsync();
            while (!reservation.IsCompleted && await CapacityLockProbe.BlockedByAsync(schema.ConnectionString, holder, ct) is null)
                await Task.Delay(10, ct);
        });
        var sessions = new[] { Exited(high.Id, 1, 0, null, Generation), Exited(low.Id, 0, 0, null, Generation) };
        try
        {
            (await Service(scan, sessions).ScanAsync(ct)).ShouldBe(1);
        }
        finally
        {
            if (reservation is not null) await reservation;
        }
        probe.Fired.ShouldBeTrue();
        probe.LockIds.ShouldBe(new[] { low.Id, high.Id });
        probe.Commits.ShouldBe(2);
        probe.Commands.Count(c => c.Contains("FOR NO KEY UPDATE")).ShouldBe(2);
        (await ReadAsync(schema, low.Id)).Status.ShouldBe(SessionStatus.Stopped);
        (await ReadAsync(schema, high.Id)).ExitCode.ShouldBe(1);
    }

    [Test]
    public async Task C2868_A_writer_can_finish_while_the_runner_is_answering()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var row = LiveSession();
        await using var writer = Db(schema);
        writer.Add(row);
        await writer.SaveChangesAsync();
        using var deadline = new CancellationTokenSource(CapacityLockProbe.Deadline);
        var ct = deadline.Token;
        var probe = new CommandProbe();
        await using var scan = Db(schema, probe);
        await scan.Database.OpenConnectionAsync(ct);
        var holder = ((NpgsqlConnection)scan.Database.GetDbConnection()).ProcessID;
        var asking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ListedInventoryRunner
        {
            BeforeGet = () =>
            {
                asking.SetResult();
                return answer.Task.WaitAsync(ct);
            }
        };
        var service = SessionReconciliationFixture.BuildService(scan, runner, new MockEventBus());
        var sweep = service.ScanAsync(ct);
        bool blocked;
        try
        {
            await asking.Task.WaitAsync(ct);
            var watch = Stopwatch.StartNew();
            var write = writer.AgentSessions.Where(s => s.Id == row.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Cols, 81), ct);
            while (!write.IsCompleted && await CapacityLockProbe.BlockedByAsync(schema.ConnectionString, holder, ct) is null)
                await Task.Delay(10, ct);
            blocked = !write.IsCompleted;
            // Pay the 12-second stand-in only when PostgreSQL confirms the regression.
            if (blocked) await Task.Delay(TimeSpan.FromSeconds(12), ct);
            answer.SetResult();
            (await write).ShouldBe(1);
            Console.WriteLine($"C2868 writer={watch.Elapsed.TotalMilliseconds:F1}ms blocked={blocked}");
        }
        finally
        {
            answer.TrySetResult();
            await sweep;
        }
        blocked.ShouldBeFalse();
        var saved = await ReadAsync(schema, row.Id);
        saved.Cols.ShouldBe(81);
        saved.FailureReason.ShouldBe(SessionReconciliationService.RunnerUnknownSessionReason);
    }

    [Test]
    [Arguments("ended")]
    [Arguments("replaced")]
    [Arguments("stopping")]
    [Arguments("moved")]
    [Arguments("deleted")]
    public async Task C2868_A_change_between_refresh_and_lock_wins(string change)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var row = LiveSession();
        await using var writer = Db(schema);
        writer.Add(row);
        await writer.SaveChangesAsync();
        var refreshed = false;
        var runner = new SessionReconciliationFixture.FakeRunnerClient
        {
            GetOverride = id =>
            {
                refreshed = true;
                if (change == "replaced") throw new KeyNotFoundException();
                return Exited(id, 1, 0, null, Generation);
            }
        };
        var probe = new CommandProbe();
        var changedAfterRefresh = false;
        probe.BeforeRead = ("FOR ", async () =>
        {
            changedAfterRefresh = refreshed;
            switch (change)
            {
                case "ended":
                    row.Status = SessionStatus.Stopped;
                    row.EndedAt = Generation.AddMinutes(1);
                    row.ExitCode = 0;
                    break;
                case "replaced": row.StartedAt = Generation.AddHours(1); break;
                case "stopping": row.Status = SessionStatus.Stopping; break;
                case "moved":
                    (row.RunnerId, row.RunnerStoreId, row.RunnerCwd) = ("other", Guid.NewGuid(), "/other");
                    break;
                case "deleted": writer.Remove(row); break;
            }
            await writer.SaveChangesAsync();
        });
        await using var scan = Db(schema, probe);
        var bus = new MockEventBus();
        (await SessionReconciliationFixture.BuildService(scan, runner, bus).ScanAsync(default)).ShouldBe(0);
        changedAfterRefresh.ShouldBeTrue();
        bus.PublishedEvents.ShouldBeEmpty();
        var saved = await writer.AgentSessions.AsNoTracking().SingleOrDefaultAsync();
        if (change == "deleted") saved.ShouldBeNull();
        else
        {
            saved.ShouldNotBeNull();
            (saved.Status, saved.StartedAt, saved.EndedAt, saved.ExitCode, saved.RunnerId)
                .ShouldBe((row.Status, row.StartedAt, row.EndedAt, row.ExitCode, row.RunnerId));
            saved.FailureReason.ShouldBeNull();
            saved.ExitSignal.ShouldBeNull();
        }
    }

    [Test]
    public async Task C2868_A_failed_close_cannot_escape_through_a_later_save()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var row = LiveSession();
        await using (var seed = Db(schema))
        {
            seed.Add(row);
            await seed.SaveChangesAsync();
        }
        await using var scan = Db(schema, new ThrowOnceSaveInterceptor());
        (await Should.ThrowAsync<InvalidOperationException>(() => Service(scan, []).ScanAsync(default)))
            .Message.ShouldContain("ThrowOnceSaveInterceptor");
        await scan.SaveChangesAsync();
        (await ReadAsync(schema, row.Id)).Status.ShouldBe(SessionStatus.Running);
        scan.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static AgentSession LiveSession() => new()
    {
        Id = Guid.NewGuid(), DefinitionName = "claude", Cwd = "/synthetic", Status = SessionStatus.Running,
        StartedAt = Generation, CreatedAt = Generation, LastSeenAt = Generation,
    };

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
        probe.BeforeRead = ("FOR NO KEY UPDATE", async () =>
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
        SessionReconciliationFixture.BuildService(db, new SessionReconciliationFixture.FakeRunnerClient { Sessions = sessions },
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

    private sealed class CommandProbe : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public List<string> Commands { get; } = [];
        public List<Guid> LockIds { get; } = [];
        public int Locks => LockIds.Count;
        public int Commits { get; private set; }
        private long _lockStart;
        public (string Text, Func<Task> Run)? BeforeRead { get; set; }
        public (string Text, Func<Task> Run)? AfterRead { get; set; }
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            await FireAsync(BeforeRead, command);
            if (command.CommandText.Contains("FOR UPDATE") || command.CommandText.Contains("FOR NO KEY UPDATE"))
            {
                LockIds.Add((Guid)command.Parameters[0].Value!);
                _lockStart = Stopwatch.GetTimestamp();
            }
            return result;
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Commits++;
            if (_lockStart != 0)
                Console.WriteLine($"C2868 lock request through commit={Stopwatch.GetElapsedTime(_lockStart).TotalMilliseconds:F1}ms");
            return Task.CompletedTask;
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
