using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ExpectationWatchdogSchedulingUnitTests
{
    [Test]
    public async Task C650_Unanswered_episode_pages_without_repeat_typing()
    {
        var world = new SchedulingWorld();
        (await world.ScanAsync()).NudgesCommitted.ShouldBe(1);
        world.Clock.Advance(TimeSpan.FromMinutes(31));
        (await world.ScanAsync()).NudgesCommitted.ShouldBe(0);
        world.Nudges.Snapshot().Single().AnsweredAt.ShouldBeNull();
    }

    [Test]
    public async Task C650_Acknowledged_unresolved_episode_repeats_after_answer_window()
    {
        var world = new SchedulingWorld();
        var now = world.Clock.GetUtcNow().UtcDateTime;
        (await world.ScanAsync()).NudgesCommitted.ShouldBe(1);
        world.Nudges.UpdateWhere(_ => true, n => n.AnsweredAt = now.AddMinutes(1));
        world.Clock.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(59));
        (await world.ScanAsync()).NudgesCommitted.ShouldBe(0);
        world.Clock.Advance(TimeSpan.FromSeconds(1));
        (await world.ScanAsync()).NudgesCommitted.ShouldBe(1);
        world.Nudges.Snapshot().Count.ShouldBe(2);
    }

    // Single-writer fixture for a permanently due subject. The real ledger's locks,
    // audit writes and episode resolution are covered by PostgreSQL scenarios.
    private sealed class SchedulingWorld : IExpectationWatchdogStore, IExpectationWatchdogLedger
    {
        private const string Digest = "seeded-digest";
        private static readonly DateTime Now = new(2026, 9, 28, 0, 0, 0, DateTimeKind.Utc);
        private readonly ExpectationDirectiveSettings _directive = new()
        {
            Id = "tonight", BoardId = Guid.NewGuid(), AgentId = Guid.NewGuid(), AuditCardId = Guid.NewGuid(), Enabled = true,
        };
        private readonly InMemoryRows<ExpectationWatchState> _states;
        private readonly ExpectationWatchdogService _service;
        private WatchdogOpenEpisode? _episode;

        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(Now, TimeSpan.Zero));
        public InMemoryRows<ExpectationNudge> Nudges { get; }

        public SchedulingWorld()
        {
            var database = new InMemoryDatabase();
            _states = database.Table(new InMemoryRows<ExpectationWatchState>(state => state.DirectiveId), state => state.DirectiveId);
            _states.Insert(new ExpectationWatchState { DirectiveId = _directive.Id });
            Nudges = database.Table(new InMemoryRows<ExpectationNudge>(n => n.Id), n => n.Id);
            var task = new ExpectationInFlightTask
            {
                TaskId = Guid.NewGuid(), DispatchedAt = Now.AddMinutes(-20), LastActivityAt = Now.AddMinutes(-20),
                SessionState = ExpectationSessionState.Missing,
            };
            _service = new ExpectationWatchdogService(this, database.OpenUnitOfWork(), new InMemorySetBasedWriter(database),
                (_, _, asOf, _, _) => Task.FromResult(new ExpectationSnapshot { AsOf = asOf, InFlight = [task] }),
                this, Clock);
        }

        public Task<ExpectationScanResult> ScanAsync() => _service.ScanAsync(_directive, ExpectationProbeInput.None, default);

        public Task<string> ResolveConfigDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing,
            CancellationToken ct) => Task.FromResult(Digest);

        public Task<DateTime?> ReadLastScanAsync(string directiveId, CancellationToken ct) =>
            Task.FromResult(_states.FirstOrDefault(state => state.DirectiveId == directiveId)?.LastSuccessfulScanAt);

        public Task<List<WatchdogOpenEpisode>> ReadOpenEpisodesAsync(string directiveId, string digest,
            List<string> subjects, CancellationToken ct) =>
            Task.FromResult<List<WatchdogOpenEpisode>>(_episode is { } episode && subjects.Contains(episode.SubjectKey)
                ? [episode] : []);

        public Task<List<WatchdogNudgeHistory>> ReadHistoryAsync(string directiveId, DateTime since, CancellationToken ct) =>
            Task.FromResult(Nudges.Snapshot().Where(n => n.DirectiveId == directiveId && n.CreatedAt >= since)
                .Select(n => new WatchdogNudgeHistory(n.EpisodeIdsJson, n.CreatedAt, n.AnsweredAt)).ToList());

        public Task<List<WatchdogRecentNudge>> ReadRecentNudgesAsync(string directiveId, CancellationToken ct) =>
            Task.FromResult(Nudges.Snapshot().Where(n => n.DirectiveId == directiveId)
                .OrderByDescending(n => n.Ordinal).Take(2).Select(n => new WatchdogRecentNudge(n.Id, n.CreatedAt)).ToList());

        public Task<Guid> OpenEpisodeAsync(ExpectationEpisodeOpen request, CancellationToken ct)
        {
            _episode ??= new WatchdogOpenEpisode(Guid.NewGuid(), request.SubjectKey, request.ObservedAt!.Value);
            return Task.FromResult(_episode.Id);
        }

        public Task<ExpectationNudgeCommit?> CommitAggregateNudgeAsync(ExpectationAggregateNudgeRequest request, CancellationToken ct)
        {
            var ordinal = Nudges.Snapshot().Count + 1;
            Nudges.Insert(new ExpectationNudge
            {
                Id = request.NudgeId, DirectiveId = request.DirectiveId, Ordinal = ordinal,
                CreatedAt = request.ObservedAt, EpisodeIdsJson = JsonSerializer.Serialize(request.EpisodeIds),
            });
            return Task.FromResult<ExpectationNudgeCommit?>(new(request.NudgeId, ordinal, "", Guid.Empty, [], request.EpisodeIds.Single()));
        }

        public Task RecordObservationAsync(string directiveId, string configDigest, DateTime observedAt, bool successful,
            string? error, CancellationToken ct)
        {
            if (successful)
                _states.UpdateWhere(state => state.DirectiveId == directiveId, state => state.LastSuccessfulScanAt = observedAt);
            return Task.CompletedTask;
        }

        public Task<int> ResolveClearedAsync(string directiveId, string configDigest, IReadOnlyCollection<string> observedSubjects,
            IReadOnlyCollection<string> unknownSubjects, bool preserveAll, DateTime? previousSuccessfulScanAt,
            DateTime observedAt, IReadOnlyCollection<string> unobservedSubjects, CancellationToken ct)
        {
            observedSubjects.ShouldContain(_episode!.SubjectKey);
            return Task.FromResult(0);
        }

        public Task<List<Guid>> ReadTaskSessionIdsAsync(List<Guid> taskIds, CancellationToken ct) => Task.FromResult<List<Guid>>([]);
        public Task<List<Guid>> ReadLiveOwnerSessionIdsAsync(Guid agentId, CancellationToken ct) => Task.FromResult<List<Guid>>([]);

        public Task<Dictionary<string, DateTime?>> ReadScanCursorsAsync(List<string> ids, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string?> ReadSessionPointerAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();

        public Task AddNudgeAuditAsync(Guid nudgeId, string text, string author, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ResolveDigestMismatchesAsync(string directiveId, string configDigest, DateTime observedAt, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
