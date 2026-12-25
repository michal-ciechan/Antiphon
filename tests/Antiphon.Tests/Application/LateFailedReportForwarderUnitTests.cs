using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="LateFailedReportForwarder"/> over an in-memory <see cref="ILateFailedReportStore"/> and the in-memory
/// supervision and report-turn stores (CARD-1729 Phase 9): which notices are scanned, the frontier, the post-exit drain
/// clock and the final close, with no report in the transcript. TaskSupervisionReceiptTests keeps the forwarding cases on
/// PostgreSQL; Phase9LateFailedReportStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class LateFailedReportForwarderUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    [Arguments("purpose")]
    [Arguments("forwarded")]
    [Arguments("closed")]
    [Arguments("superseded")]
    public async Task A_notice_that_is_not_an_open_current_failure_reads_nothing(string why)
    {
        var world = new World();
        switch (why)
        {
            case "purpose": world.Failure.Purpose = TaskSupervisionNoticePurpose.LateFailedParent; break;
            case "forwarded": world.Failure.ReportForwardedAt = Now; break;
            case "closed": world.Failure.ReportWatchClosedAt = Now; break;
            case "superseded": world.Subject.Attempt = 2; break;
        }

        await world.DiscoverAsync(Now);

        world.Store.Reads.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task A_live_session_with_no_new_rows_stops_after_the_frontier_read()
    {
        var world = new World();
        world.Failure.ScanFrontier = 10;
        world.Store.Latest = 10;

        await world.DiscoverAsync(Now);

        world.Store.Reads.ShouldBe(["ended", "max"]);
        world.Failure.ScanFrontier.ShouldBe(10);
        world.Failure.ReportTranscriptStableSince.ShouldBeNull();
        world.Work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task An_ended_session_starts_the_drain_clock_and_closes_after_fifteen_quiet_minutes()
    {
        var world = new World();
        world.Store.EndedAt = Now;
        world.Store.Latest = 5;

        await world.DiscoverAsync(Now);
        world.Failure.ReportTranscriptStableSince.ShouldBe(Now);
        world.Failure.ScanFrontier.ShouldBe(5);
        world.Failure.ReportWatchClosedAt.ShouldBeNull();

        await world.DiscoverAsync(Now.AddMinutes(10));
        world.Failure.ReportTranscriptStableSince.ShouldBe(Now, "the tail did not grow");
        world.Failure.ReportWatchClosedAt.ShouldBeNull();

        world.Store.Latest = 6;
        await world.DiscoverAsync(Now.AddMinutes(16));
        world.Failure.ReportTranscriptStableSince.ShouldBe(Now.AddMinutes(16), "a grown tail restarts the clock");
        world.Failure.ReportWatchClosedAt.ShouldBeNull();

        await world.DiscoverAsync(Now.AddMinutes(31));
        world.Failure.ReportWatchClosedAt.ShouldBe(Now.AddMinutes(31));
        world.Failure.ReportWatchCloseReason.ShouldBe("final_transcript_scanned");
        world.Failure.State.ShouldBe(TaskSupervisionNoticeState.NotApplicable);
        world.Store.Added.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0, "the recovery that called the discovery saves the tracked notice");
    }

    private sealed class World
    {
        private static readonly Guid SessionId = Guid.NewGuid();

        public FakeStore Store { get; } = new();
        public InMemoryTaskSupervisionNoticeStore Notices { get; } = new();
        public InMemoryTaskReportTurnStore Turns { get; } = new();
        public CountingWork Work { get; } = new();
        public AgentTask Subject { get; }
        public TaskSupervisionNotice Failure { get; }

        public World()
        {
            Subject = new AgentTask
            {
                Id = Guid.NewGuid(), Attempt = 1, Status = AgentTaskStatus.Failed, AgentSessionId = SessionId,
                DispatchedAt = Now.AddHours(-1), CreatedAt = Now.AddHours(-1),
            };
            Notices.Sessions.Add(new AgentSession { Id = SessionId, StartedAt = Now.AddHours(-1) });
            Failure = new TaskSupervisionNotice
            {
                Id = Guid.NewGuid(), TaskId = Subject.Id, Attempt = 1, Purpose = TaskSupervisionNoticePurpose.FailureDelegate,
                SessionId = SessionId, SessionStartedAt = Now.AddHours(-1), DispatchedAt = Subject.DispatchedAt,
                State = TaskSupervisionNoticeState.Pending,
            };
        }

        public Task DiscoverAsync(DateTime now) =>
            new LateFailedReportForwarder(Store, Notices, Turns, Work).DiscoverAsync(Subject, Failure, now, default);
    }

    private sealed class FakeStore : ILateFailedReportStore
    {
        public DateTime? EndedAt { get; set; }
        public long? Latest { get; set; }
        public List<string> Reads { get; } = [];
        public List<TaskSupervisionNotice> Added { get; } = [];

        public Task<DateTime?> FindEndedAtAsync(Guid? sessionId, DateTime? startedAt, CancellationToken ct)
        {
            Reads.Add("ended");
            return System.Threading.Tasks.Task.FromResult(EndedAt);
        }

        public Task<long?> MaxSessionSequenceAsync(Guid? sessionId, CancellationToken ct)
        {
            Reads.Add("max");
            return System.Threading.Tasks.Task.FromResult(Latest);
        }

        public Task<long?> MaxParentSequenceAsync(Guid parentSessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> LateParentNoticeExistsAsync(Guid taskId, int attempt, Guid sourceEventId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<List<Guid>> ListNewerTaskIdsAsync(AgentTask task, DateTime? dispatchedAt, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Guid?> FindBoardIdAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> FindApiCallIdAsync(Guid? sessionId, long sequence, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<TranscriptEntry>> ListReportRowsAsync(Guid? sessionId, long promptSequence, string? apiCallId,
            long end, long? before, CancellationToken ct) => throw new NotSupportedException();

        public void AddNotice(TaskSupervisionNotice notice) => Added.Add(notice);
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return System.Threading.Tasks.Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();
    }
}
