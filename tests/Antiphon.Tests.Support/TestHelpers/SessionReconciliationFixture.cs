using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

/// <summary>A session reconciliation pass over a context and a runner whose session list the test states.</summary>
internal static class SessionReconciliationFixture
{
    internal static SessionReconciliationService BuildService(
        AppDbContext db,
        ISessionRunnerClient runnerClient,
        MockEventBus eventBus,
        IAlertService? alerts = null,
        SessionReAdoptionState? reAdoptions = null,
        bool reAdoptEnabled = true,
        IPtyHostCensusProbe? census = null,
        PtyHostCensusAlertState? censusAlerts = null,
        bool censusAlertEnabled = true,
        HerdrPendingAlertState? pendingAlerts = null,
        TimeProvider? time = null,
        int herdrPendingAlertMinutes = 5,
        ILaunchOwnership? ownership = null,
        bool launchResumeEnabled = true,
        int maxReAdoptions = 3,
        ILogger<SessionReconciliationService>? logger = null,
        SessionGenerationCompatState? generationCompat = null,
        ISessionRunnerDirectory? directory = null,
        DispatchBriefRecoveryAdmission? admission = null) =>
        new(
            new SessionReconciliationStore(db), new EfUnitOfWork(db), new EfRowLocks(db),
            HerdrLane.ForContext(new HerdrLaneStore(db), pendingAlerts),
            runnerClient,
            eventBus,
            alerts ?? new NoOpAlertService(),
            new RunnerReachabilityState(),
            reAdoptions ?? new SessionReAdoptionState(),
            generationCompat ?? new SessionGenerationCompatState(),
            // Default OFF for every pre-existing case: the census is global by nature and these
            // tests share a database, so a suite that had not thought about it must not start
            // raising census alerts as a side effect of other tests' rows.
            census ?? new StatedCensusProbe(PtyHostCensus.Unavailable),
            censusAlerts ?? new PtyHostCensusAlertState(),
            Options.Create(new SessionReconciliationSettings
            {
                Enabled = true,
                StartingGraceMs = 90_000,
                AgentGraceMs = 120_000,
                ReAdoptEnabled = reAdoptEnabled,
                CensusAlertEnabled = censusAlertEnabled && census is not null,
                HerdrPendingAlertMinutes = herdrPendingAlertMinutes,
                LaunchResumeEnabled = launchResumeEnabled,
                MaxReAdoptionsPerSession = maxReAdoptions,
            }),
            time ?? TimeProvider.System,
            logger ?? NullLogger<SessionReconciliationService>.Instance,
            ownership,
            directory,
            admission: admission);

    private sealed class NoOpAlertService : IAlertService
    {
        public Task RaiseAsync(AlertRaise alert, CancellationToken ct) => Task.CompletedTask;
    }

    internal sealed class StatedCensusProbe(PtyHostCensus census) : IPtyHostCensusProbe
    {
        public PtyHostCensus Take() => census;
    }

    internal sealed class FakeRunnerClient : ISessionRunnerClient
    {
        public IReadOnlyList<SessionRunnerSessionDto> Sessions { get; set; } = [];
        public Exception? ListError { get; set; }

        /// <summary>The per-session liveness probe: what it answers, and which sessions asked.</summary>
        public Exception? BufferError { get; set; }
        public List<Guid> Probed { get; } = [];
        public List<Guid> Killed { get; } = [];
        public List<(Guid SessionId, DateTime Expected)> KillGenerationCalls { get; } = [];

        /// <summary>
        /// CARD-2144. Unset advertises <c>sessionGenerationV1</c>. Null is the interface default
        /// (no evidence). A list is returned as that feature set.
        /// </summary>
        public IReadOnlyList<string>? Features
        {
            get => _features;
            set
            {
                _featuresAssigned = true;
                _features = value;
            }
        }

        /// <summary>When set, <see cref="KillGenerationAsync"/> returns this instead of inferring from the list.</summary>
        public RunnerKillGenerationResult? KillGenerationResult { get; set; }

        private bool _featuresAssigned;
        private IReadOnlyList<string>? _features;
        public Func<CancellationToken, Task>? OnList { get; set; }
        public Func<Guid, CancellationToken, Task>? OnProbe { get; set; }

        public async Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct)
        {
            if (OnList is not null)
                await OnList(ct);
            if (ListError is not null)
                throw ListError;
            return Sessions;
        }

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            throw new NotSupportedException();

        public Func<Guid, SessionRunnerSessionDto>? GetOverride { get; set; }

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
        {
            if (GetOverride is { } get)
                return Task.FromResult(get(sessionId));
            var match = Sessions.FirstOrDefault(s => s.SessionId == sessionId)
                ?? throw new KeyNotFoundException($"session {sessionId} not in fake runner");
            return Task.FromResult(match);
        }

        public async Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct)
        {
            if (OnProbe is not null)
                await OnProbe(sessionId, ct);
            Probed.Add(sessionId);
            if (BufferError is not null)
                throw BufferError;
            return new SessionRunnerBufferDto(sessionId, "> ", 10);
        }

        public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct)
        {
            if (!_featuresAssigned)
                return Task.FromResult<RunnerCapabilitiesDto?>(Capabilities(
                    [RunnerCapabilityFeatures.SessionGenerationV1]));
            if (_features is null)
                return Task.FromResult<RunnerCapabilitiesDto?>(null);
            return Task.FromResult<RunnerCapabilitiesDto?>(Capabilities(_features));
        }

        /// <summary>Thrown from <see cref="KillGenerationAsync"/> after the call is recorded. A deadline is an <see cref="OperationCanceledException"/>.</summary>
        public Func<Guid, Exception?>? KillFault { get; set; }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(
            Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct)
        {
            KillGenerationCalls.Add((sessionId, expectedAcceptedStartedAt));
            if (KillFault?.Invoke(sessionId) is { } fault)
                throw fault;
            if (KillGenerationResult is { } forced)
                return Task.FromResult(forced);

            var listed = Sessions.FirstOrDefault(s => s.SessionId == sessionId)?.AcceptedStartedAt;
            if (SessionGeneration.Equal(listed, expectedAcceptedStartedAt))
            {
                return Task.FromResult(new RunnerKillGenerationResult(
                    sessionId, true, KillGenerationOutcomes.Killed, expectedAcceptedStartedAt));
            }

            return Task.FromResult(new RunnerKillGenerationResult(
                sessionId, false, KillGenerationOutcomes.Mismatch, listed));
        }

        private static RunnerCapabilitiesDto Capabilities(IReadOnlyList<string> features) =>
            new("ModernConPty", "modern", "test", false, Features: features);

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
        {
            Killed.Add(sessionId);
            return Task.FromResult(
                Sessions.First(s => s.SessionId == sessionId) with { Status = "Exited", ExitCode = 0 });
        }

        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }
}
