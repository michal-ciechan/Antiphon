using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #394: the data retention sweep removes the queue rows without a uuid that snapshot replays stored again before
/// CARD-2395, from ended sessions only, keeping the first copy, the session's last row, rows with a uuid and rows a runtime
/// action refers to. Each test has its own database, so the global sweep sees only the sessions the test made. Every sweep
/// builds a new service, as after a restart: what the pass remembers is in the database.
/// </summary>
[Category("Integration")]
public sealed class C394DuplicateQueueRowRetentionTests
{
    private static readonly DateTime At = new(2026, 11, 10, 16, 48, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset Sweep0 = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Copies_go_one_sweep_interval_after_the_report_and_the_first_copy_the_last_row_uuid_rows_referenced_rows_and_rows_that_differ_stay()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var ended = await SessionAsync(schema, SessionStatus.Stopped);
        var first = await RowAsync(schema, ended, 1, "QueueEnqueue", "fix the build");
        var prompt = await RowAsync(schema, ended, 2, "UserPrompt", "fix the build", uuid: "u-prompt");
        var copy = await RowAsync(schema, ended, 3, "QueueEnqueue", "fix the build");
        var otherText = await RowAsync(schema, ended, 4, "QueueEnqueue", "fix the build ");
        var otherModel = await RowAsync(schema, ended, 5, "QueueEnqueue", "fix the build", model: "claude-opus-5-5");
        var dequeue = await RowAsync(schema, ended, 6, "QueueDequeue", "fix the build");
        var dequeueCopy = await RowAsync(schema, ended, 7, "QueueDequeue", "fix the build");
        var referenced = await RowAsync(schema, ended, 8, "QueueEnqueue", "fix the build");
        var withUuid = await RowAsync(schema, ended, 9, "QueueEnqueue", "fix the build", uuid: "u-queue");
        var otherKind = await RowAsync(schema, ended, 10, "UserPrompt", "fix the build", uuid: null);
        var otherKindCopy = await RowAsync(schema, ended, 11, "UserPrompt", "fix the build", uuid: null);
        var remove = await RowAsync(schema, ended, 12, "QueueRemove", "fix the build");
        var last = await RowAsync(schema, ended, 13, "QueueRemove", "fix the build");
        await RuntimeActionAsync(schema, ended, referenced);

        var running = await SessionAsync(schema, SessionStatus.Running);
        var runningFirst = await RowAsync(schema, running, 1, "QueueEnqueue", "fix the build");
        var runningCopy = await RowAsync(schema, running, 2, "QueueEnqueue", "fix the build");
        await RowAsync(schema, running, 3, "UserPrompt", "next", uuid: "u-next");

        (await SweepAsync(schema, Sweep0)).ShouldBe(0, "the first search that finds copies only reports them");
        (await RowIdsAsync(schema, ended)).Count.ShouldBe(13);
        var check = await CheckAsync(schema, ended);
        check.ShouldNotBeNull();
        check.ReportedAt.ShouldBe(Sweep0.UtcDateTime);
        check.ReportedRows.ShouldBe(2);

        (await SweepAsync(schema, Sweep0.AddHours(5))).ShouldBe(0, "the delete waits about SweepHours (6) after the report");
        (await RowIdsAsync(schema, ended)).Count.ShouldBe(13);

        (await SweepAsync(schema, Sweep0.AddHours(5).AddMinutes(40))).ShouldBe(2,
            "a sweep a little under SweepHours later deletes, so a later timer tick is not missed by minutes");
        var kept = await RowIdsAsync(schema, ended);
        kept.ShouldBe(new[] { first, prompt, otherText, otherModel, dequeue, referenced, withUuid, otherKind, otherKindCopy, remove, last },
            ignoreOrder: true);
        kept.ShouldNotContain(copy);
        kept.ShouldNotContain(dequeueCopy);
        (await RowIdsAsync(schema, running)).Count.ShouldBe(3, "a session that is still running is not touched");
        runningFirst.ShouldNotBe(runningCopy);

        (await SweepAsync(schema, Sweep0.AddHours(12))).ShouldBe(0);
        check = await CheckAsync(schema, ended);
        check!.CleanThroughSequence.ShouldBeNull("the referenced copy is only held while its runtime action exists");
        (await CheckAsync(schema, running)).ShouldBeNull();

        await using (var db = Db(schema))
            await db.SessionRuntimeActions.Where(a => a.TranscriptEntryId == referenced).ExecuteDeleteAsync();
        (await SweepAsync(schema, Sweep0.AddHours(18))).ShouldBe(1, "once released, the held copy goes too");
        (await RowIdsAsync(schema, ended)).ShouldNotContain(referenced);
        (await SweepAsync(schema, Sweep0.AddHours(24))).ShouldBe(0);
        check = await CheckAsync(schema, ended);
        check!.ReportedAt.ShouldBeNull("a search that finds nothing clears the report");
        check.CleanThroughSequence.ShouldBe(13);
    }

    [Test]
    public async Task By_default_the_pass_only_counts_and_reports_and_deletes_once_switched_on()
    {
        new RetentionSettings().DuplicateQueueRowDeleteEnabled.ShouldBeFalse("the delete ships off");
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var withCopies = await SessionAsync(schema, SessionStatus.Stopped);
        await RowAsync(schema, withCopies, 1, "QueueEnqueue", "count me");
        var copy = await RowAsync(schema, withCopies, 2, "QueueEnqueue", "count me");
        await RowAsync(schema, withCopies, 3, "TurnEnd", "done", uuid: "u-end");
        var clean = await SessionAsync(schema, SessionStatus.Stopped);
        await RowAsync(schema, clean, 1, "QueueEnqueue", "only once");
        await RowAsync(schema, clean, 2, "TurnEnd", "done", uuid: "u-end");

        var finds = new List<Guid>();
        (await SweepAsync(schema, Sweep0, finds: finds, deleteEnabled: false)).ShouldBe(0);
        (await CheckAsync(schema, withCopies))!.ReportedRows.ShouldBe(1, "the copies are counted and the report stored");
        (await CheckAsync(schema, clean))!.CleanThroughSequence.ShouldBe(2, "a clean session is still marked clean");
        (await SweepAsync(schema, Sweep0.AddDays(3), finds: finds, deleteEnabled: false)).ShouldBe(0);
        finds.Count.ShouldBe(2, "a reported session is not searched again while the delete is off");
        (await RowIdsAsync(schema, withCopies)).ShouldContain(copy);

        (await SweepAsync(schema, Sweep0.AddDays(3).AddHours(6), finds: finds)).ShouldBe(1, "switched on, the reported copies go at the next sweep");
        (await RowIdsAsync(schema, withCopies)).ShouldNotContain(copy);
    }

    [Test]
    public async Task Batches_per_sweep_are_bounded_and_the_stored_report_lets_later_sweeps_after_restarts_finish_the_work()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var session = await SessionAsync(schema, SessionStatus.Failed);
        var first = await RowAsync(schema, session, 1, "QueueEnqueue", "rerun the tests");
        for (var sequence = 2; sequence <= 6; sequence++)
            await RowAsync(schema, session, sequence, "QueueEnqueue", "rerun the tests");
        var last = await RowAsync(schema, session, 7, "TurnEnd", "done", uuid: "u-end");
        var settings = new RetentionSettings { DuplicateQueueRowBatchSize = 2, RowPruneMaxBatchesPerSweep = 1 };

        (await SweepAsync(schema, Sweep0, settings)).ShouldBe(0);
        // A restart right after the report (a startup sweep) does not report again and does not delete early.
        (await SweepAsync(schema, Sweep0.AddHours(1), settings)).ShouldBe(0);
        (await CheckAsync(schema, session))!.ReportedAt.ShouldBe(Sweep0.UtcDateTime);
        // A second server that reports the same session keeps the first report time, so it cannot push the delete back.
        await using (var db = Db(schema))
            await new DataRetentionStore(db, new EfUnitOfWork(db)).ReportDuplicateQueueRowsAsync(session, 5, Sweep0.AddHours(2).UtcDateTime, default);
        var check = await CheckAsync(schema, session);
        check!.ReportedAt.ShouldBe(Sweep0.UtcDateTime);
        check.ReportedRows.ShouldBe(5);
        (await SweepAsync(schema, Sweep0.AddHours(6), settings)).ShouldBe(2, "one batch of two per sweep");
        (await SweepAsync(schema, Sweep0.AddHours(7), settings)).ShouldBe(2, "a sweep after a restart goes on deleting");
        (await SweepAsync(schema, Sweep0.AddHours(13), settings)).ShouldBe(1);
        (await SweepAsync(schema, Sweep0.AddHours(19), settings)).ShouldBe(0);
        (await CheckAsync(schema, session))!.CleanThroughSequence.ShouldBe(7);
        (await RowIdsAsync(schema, session)).ShouldBe(new[] { first, last }, ignoreOrder: true);
    }

    [Test]
    public async Task A_clean_session_is_not_searched_again_after_a_restart_until_it_gets_new_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sessions = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var session = await SessionAsync(schema, SessionStatus.Stopped);
            await RowAsync(schema, session, 1, "QueueEnqueue", "first");
            await RowAsync(schema, session, 2, "QueueDequeue", "first");
            await RowAsync(schema, session, 3, "QueueEnqueue", "second");
            sessions.Add(session);
        }

        var settings = new RetentionSettings { DuplicateQueueRowSessionsPerSweep = 2 };
        var finds = new List<Guid>();
        (await SweepAsync(schema, Sweep0, settings, finds)).ShouldBe(0);
        finds.Count.ShouldBe(2, "at most DuplicateQueueRowSessionsPerSweep sessions are looked at per sweep");
        (await SweepAsync(schema, Sweep0.AddHours(6), settings, finds)).ShouldBe(0);
        finds.SequenceEqual(sessions.Order()).ShouldBeTrue("the next sweep searches the session left over, in id order");
        (await SweepAsync(schema, Sweep0.AddHours(12), settings, finds)).ShouldBe(0);
        finds.Count.ShouldBe(3, "a session found clean is not searched again, though every sweep is a new service");

        // The session ran again and ended again: only it is searched, and its new copy is reported.
        var resumed = sessions[1];
        await RowAsync(schema, resumed, 4, "QueueEnqueue", "second");
        await RowAsync(schema, resumed, 5, "TurnEnd", "done", uuid: "u-end");
        (await SweepAsync(schema, Sweep0.AddHours(18), settings, finds)).ShouldBe(0);
        finds.Count.ShouldBe(4);
        finds[^1].ShouldBe(resumed);
        (await CheckAsync(schema, resumed))!.ReportedRows.ShouldBe(1);
        foreach (var session in sessions)
            (await RowIdsAsync(schema, session)).Count.ShouldBe(session == resumed ? 5 : 3);
    }

    [Test]
    public async Task Reported_sessions_come_before_unchecked_ones_under_the_sessions_cap()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sessions = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            var session = await SessionAsync(schema, SessionStatus.Stopped);
            await RowAsync(schema, session, 1, "QueueEnqueue", "again");
            await RowAsync(schema, session, 2, "QueueEnqueue", "again");
            await RowAsync(schema, session, 3, "TurnEnd", "done", uuid: "u-end");
            sessions.Add(session);
        }

        var unchecked_ = sessions.Order().First();
        var reported = sessions.Order().Last();
        await using (var db = Db(schema))
            await new DataRetentionStore(db, new EfUnitOfWork(db)).ReportDuplicateQueueRowsAsync(reported, 1, Sweep0.AddHours(-6).UtcDateTime, default);

        var finds = new List<Guid>();
        (await SweepAsync(schema, Sweep0, new RetentionSettings { DuplicateQueueRowSessionsPerSweep = 1 }, finds)).ShouldBe(1);
        finds.SequenceEqual([reported]).ShouldBeTrue("the reported session goes first although its id sorts last");
        (await CheckAsync(schema, unchecked_)).ShouldBeNull();
        (await RowIdsAsync(schema, unchecked_)).Count.ShouldBe(3);
    }

    [Test]
    public async Task A_session_whose_copy_a_runtime_action_still_names_is_not_marked_clean()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var session = await SessionAsync(schema, SessionStatus.Stopped);
        await RowAsync(schema, session, 1, "QueueEnqueue", "hold on");
        var copy = await RowAsync(schema, session, 2, "QueueEnqueue", "hold on");
        await RowAsync(schema, session, 3, "TurnEnd", "done", uuid: "u-end");
        await RuntimeActionAsync(schema, session, copy);

        (await SweepAsync(schema, Sweep0)).ShouldBe(0);
        (await CheckAsync(schema, session)).ShouldBeNull("the held copy may become removable, so the session must be searched again");

        await using (var db = Db(schema))
            await db.SessionRuntimeActions.Where(a => a.TranscriptEntryId == copy).ExecuteDeleteAsync();
        (await SweepAsync(schema, Sweep0.AddHours(6))).ShouldBe(0);
        (await CheckAsync(schema, session))!.ReportedRows.ShouldBe(1, "once the action is gone the copy is found and reported");
    }

    [Test]
    public async Task An_agents_persistent_session_is_skipped_however_its_id_is_written()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var persistent = await SessionAsync(schema, SessionStatus.Failed);
        await RowAsync(schema, persistent, 1, "QueueEnqueue", "carry on");
        await RowAsync(schema, persistent, 2, "QueueEnqueue", "carry on");
        await RowAsync(schema, persistent, 3, "TurnEnd", "done", uuid: "u-end");
        await AgentAsync(schema, persistent.ToString("B").ToUpperInvariant());

        var finds = new List<Guid>();
        (await SweepAsync(schema, Sweep0, finds: finds)).ShouldBe(0);
        (await SweepAsync(schema, Sweep0.AddHours(6), finds: finds)).ShouldBe(0);
        finds.ShouldBeEmpty("resuming it would store a record without an identity again where its copy was deleted");
        (await CheckAsync(schema, persistent)).ShouldBeNull();
        (await RowIdsAsync(schema, persistent)).Count.ShouldBe(3);
    }

    [Test]
    public async Task The_delete_checks_every_condition_again_when_the_state_changed_after_the_search()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();

        // Each session: the first row, its copy, and a later last row; the copy is the row the search returned.
        async Task<(Guid Session, Guid First, Guid Copy, Guid Last)> CaseAsync()
        {
            var session = await SessionAsync(schema, SessionStatus.Stopped);
            var first = await RowAsync(schema, session, 1, "QueueEnqueue", "ship it");
            var copy = await RowAsync(schema, session, 2, "QueueEnqueue", "ship it");
            var last = await RowAsync(schema, session, 3, "TurnEnd", "done", uuid: "u-end");
            return (session, first, copy, last);
        }

        var resumed = await CaseAsync();
        var referenced = await CaseAsync();
        var adopted = await CaseAsync();
        var firstGone = await CaseAsync();
        var nowLast = await CaseAsync();
        var plain = await CaseAsync();
        // A first copy named by the caller that is not identical to the row.
        var different = await SessionAsync(schema, SessionStatus.Stopped);
        var differentFirst = await RowAsync(schema, different, 1, "QueueEnqueue", "ship it");
        var differentRow = await RowAsync(schema, different, 2, "QueueEnqueue", "ship it!");
        await RowAsync(schema, different, 3, "TurnEnd", "done", uuid: "u-end");
        await using (var db = Db(schema))
        {
            var found = await new DataRetentionStore(db, new EfUnitOfWork(db)).ReadDuplicateQueueRowsAsync(plain.Session, 10, default);
            found.Total.ShouldBe(1);
            found.Copies.ShouldBe(new[] { new DuplicateQueueCopy(plain.Copy, plain.First) });
            await db.AgentSessions.Where(s => s.Id == resumed.Session)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running));
            await db.TranscriptEntries.Where(t => t.Id == firstGone.First || t.Id == nowLast.Last).ExecuteDeleteAsync();
        }

        await RuntimeActionAsync(schema, referenced.Session, referenced.Copy);
        await AgentAsync(schema, adopted.Session.ToString("P").ToUpperInvariant());

        foreach (var (name, c) in new[] { ("resumed", resumed), ("referenced", referenced), ("adopted", adopted),
                     ("first copy gone", firstGone), ("now the last row", nowLast) })
            (await DeleteAsync(schema, c.Session, c.Copy, c.First)).ShouldBe(0, name);
        (await DeleteAsync(schema, different, differentRow, differentFirst)).ShouldBe(0, "the named first copy differs in Text");
        (await DeleteAsync(schema, plain.Session, plain.Copy, plain.First)).ShouldBe(1);
        (await DeleteAsync(schema, plain.Session, plain.First, plain.First)).ShouldBe(0, "the first copy is never a copy");
        (await RowIdsAsync(schema, plain.Session)).ShouldBe(new[] { plain.First, plain.Last }, ignoreOrder: true);
    }

    [Test]
    public async Task A_session_that_fails_does_not_stop_the_others_and_the_pass_reports_the_failure()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sessions = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            var session = await SessionAsync(schema, SessionStatus.Stopped);
            await RowAsync(schema, session, 1, "QueueEnqueue", "look again");
            await RowAsync(schema, session, 2, "QueueEnqueue", "look again");
            await RowAsync(schema, session, 3, "TurnEnd", "done", uuid: "u-end");
            sessions.Add(session);
        }

        var broken = sessions.Order().First();
        var other = sessions.Order().Last();
        var error = await Should.ThrowAsync<InvalidOperationException>(() => SweepAsync(schema, Sweep0, failOn: broken));
        error.Message.ShouldContain("1 session(s)");
        (await CheckAsync(schema, broken)).ShouldBeNull();
        (await CheckAsync(schema, other))!.ReportedRows.ShouldBe(1, "the session after the failing one is still searched");
    }

    [Test]
    public async Task The_delete_waits_for_the_sessions_state_gate_and_reloads_the_cached_state_afterwards()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var session = await SessionAsync(schema, SessionStatus.Stopped);
        await RowAsync(schema, session, 1, "QueueEnqueue", "review the diff");
        var copy = await RowAsync(schema, session, 2, "QueueEnqueue", "review the diff");
        await RowAsync(schema, session, 3, "TurnEnd", "done", uuid: "u-end");
        var loader = new CountingLoader();
        using var states = new SessionStateStore(loader, TimeProvider.System, Options.Create(new SessionStateSettings()));
        (await SweepAsync(schema, Sweep0, states: states)).ShouldBe(0);

        Task<int> sweeping;
        int loadsBefore;
        using (await states.BeginWriteAsync(session, default))
        {
            states.NextGateWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            sweeping = SweepAsync(schema, Sweep0.AddHours(6), states: states);
            await states.NextGateWait.Task.WaitAsync(TimeSpan.FromSeconds(10));
            (await RowIdsAsync(schema, session)).ShouldContain(copy, "nothing is deleted while another writer holds the gate");
            loadsBefore = loader.Loads(session);
        }

        (await sweeping).ShouldBe(1);
        (await RowIdsAsync(schema, session)).ShouldNotContain(copy);
        loader.Loads(session).ShouldBeGreaterThan(loadsBefore, "the cached state is reloaded after the delete");
    }

    /// <summary>One sweep of the pass by a new service; the delete is on unless <paramref name="deleteEnabled"/> says otherwise.</summary>
    private static async Task<int> SweepAsync(IsolatedTestSchema schema, DateTimeOffset now, RetentionSettings? settings = null,
        List<Guid>? finds = null, SessionStateStore? states = null, Guid? failOn = null, bool deleteEnabled = true)
    {
        settings ??= new RetentionSettings();
        settings.DuplicateQueueRowDeleteEnabled = deleteEnabled;
        await using var db = Db(schema);
        IDataRetentionStore store = new DataRetentionStore(db, new EfUnitOfWork(db));
        if (finds is not null || failOn is not null)
            store = FindCounter.Wrap(store, finds ?? [], failOn);
        var audit = Options.Create(new AuditSettings());
        var service = new DataRetentionService(store, new EfUnitOfWork(db), Options.Create(settings), audit,
            new FakeTimeProvider(now), NullLogger<DataRetentionService>.Instance,
            new AuditService(new AuditStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), audit), states);
        return await service.RemoveDuplicateQueueRowsAsync(CancellationToken.None);
    }

    private static async Task<int> DeleteAsync(IsolatedTestSchema schema, Guid session, Guid row, Guid first)
    {
        await using var db = Db(schema);
        return await new DataRetentionStore(db, new EfUnitOfWork(db))
            .DeleteDuplicateQueueRowsAsync(session, [new DuplicateQueueCopy(row, first)], default);
    }

    private static async Task<TranscriptQueueDuplicateCheck?> CheckAsync(IsolatedTestSchema schema, Guid session)
    {
        await using var db = Db(schema);
        return await db.TranscriptQueueDuplicateChecks.AsNoTracking().SingleOrDefaultAsync(c => c.AgentSessionId == session);
    }

    private static async Task AgentAsync(IsolatedTestSchema schema, string persistentSessionId)
    {
        await using var db = Db(schema);
        var id = Guid.NewGuid();
        db.Agents.Add(new Agent
        {
            Id = id, Name = "c394-" + id.ToString("N")[..8], Slug = "c394-" + id.ToString("N")[..12],
            WorkingDirectory = Path.GetTempPath(), Status = AgentStatus.Idle, PersistentSessionId = persistentSessionId,
            CreatedAt = At, UpdatedAt = At,
        });
        await db.SaveChangesAsync();
    }

    private static AppDbContext Db(IsolatedTestSchema schema) => new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    private static async Task<Guid> SessionAsync(IsolatedTestSchema schema, SessionStatus status)
    {
        await using var db = Db(schema);
        var id = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession
        {
            Id = id, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Status = status, Cwd = "/work/c394",
            Cols = 120, Rows = 30, CreatedAt = At, StartedAt = At, LastSeenAt = At,
            EndedAt = status is SessionStatus.Stopped or SessionStatus.Failed ? At : null,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>One transcript row; copies share every content column and differ in id, sequence and when they were stored.</summary>
    private static async Task<Guid> RowAsync(IsolatedTestSchema schema, Guid session, long sequence, string kind, string text,
        string? uuid = null, string? model = null)
    {
        await using var db = Db(schema);
        var id = Guid.NewGuid();
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = id, AgentSessionId = session, Sequence = sequence, Kind = kind, Uuid = uuid, Text = text, Model = model,
            Timestamp = At, CreatedAt = At.AddMinutes(sequence),
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task RuntimeActionAsync(IsolatedTestSchema schema, Guid session, Guid entry)
    {
        await using var db = Db(schema);
        db.SessionRuntimeActions.Add(new SessionRuntimeAction
        {
            Id = Guid.NewGuid(), AgentSessionId = session, TranscriptEntryId = entry, Sequence = 8, ProducerSequence = 8,
            CreatedAt = At, DueAt = At,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<List<Guid>> RowIdsAsync(IsolatedTestSchema schema, Guid session)
    {
        await using var db = Db(schema);
        return await db.TranscriptEntries.Where(t => t.AgentSessionId == session).Select(t => t.Id).ToListAsync();
    }

    /// <summary>
    /// Records each session the pass searches for copies, and fails the search of <c>failOn</c>; every other call goes to the
    /// real store.
    /// </summary>
    public class FindCounter : DispatchProxy
    {
        private IDataRetentionStore _inner = null!;
        private List<Guid> _finds = null!;
        private Guid? _failOn;

        public static IDataRetentionStore Wrap(IDataRetentionStore inner, List<Guid> finds, Guid? failOn = null)
        {
            var proxy = Create<IDataRetentionStore, FindCounter>();
            var counter = (FindCounter)(object)proxy;
            counter._inner = inner;
            counter._finds = finds;
            counter._failOn = failOn;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IDataRetentionStore.ReadDuplicateQueueRowsAsync))
            {
                _finds.Add((Guid)args![0]!);
                if ((Guid)args[0]! == _failOn)
                    return Task.FromException<DuplicateQueueRows>(new TimeoutException("c394 test: the search timed out"));
            }
            try
            {
                return method.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
                throw;
            }
        }
    }

    private sealed class CountingLoader : ISessionStateLoader
    {
        private readonly Dictionary<Guid, int> _loads = [];

        public int Loads(Guid session)
        {
            lock (_loads) return _loads.GetValueOrDefault(session);
        }

        public Task<IReadOnlyDictionary<Guid, SessionStateSnapshot>> LoadAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
        {
            lock (_loads)
                foreach (var id in sessionIds)
                    _loads[id] = _loads.GetValueOrDefault(id) + 1;
            return Task.FromResult<IReadOnlyDictionary<Guid, SessionStateSnapshot>>(sessionIds.ToDictionary(id => id,
                id => new SessionStateSnapshot(id) { Readiness = SessionStateReadiness.Ready, AcceptedGeneration = At }));
        }

        public Task<IReadOnlyList<Guid>> LoadPinnedIdsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>([]);
    }
}
