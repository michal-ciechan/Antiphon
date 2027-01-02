using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.Application;

internal static class AttentionServiceFixture
{
    internal static AttentionService BuildService(
        ISessionRunnerClient runner,
        int staleAfterDays = 7,
        IWorkspaceProgressProbe? workspaceProgress = null,
        TimeProvider? timeProvider = null,
        AppDbContext? db = null,
        ILogger<AttentionService>? logger = null,
        DelegationSettings? delegation = null,
        IServiceScopeFactory? scopes = null)
    {
        var context = db ?? new AppDbContext(TestDbFixture.CreateDbContextOptions());
        return new(new AttentionStore(context), runner, Options.Create(new SupervisionSettings()),
                Options.Create(delegation ?? new DelegationSettings()), timeProvider ?? TimeProvider.System,
                logger ?? NullLogger<AttentionService>.Instance,
                workspaceProgress: workspaceProgress,
                cardTransitions: Options.Create(new CardWorkTransitionSettings { StaleAfterDays = staleAfterDays }),
                scopes: scopes);
    }

    internal sealed class FakeRunnerClient : ISessionRunnerClient, IDesktopSessionObservations
    {
        public IReadOnlyList<SessionRunnerSessionDto> Sessions { get; init; } = [];
        public DateTimeOffset ObservedAt { get; init; } = DateTimeOffset.UtcNow;
        public Action? OnObserved { get; init; }
        public DesktopSessionObservation ObservedSessions
        {
            get
            {
                OnObserved?.Invoke();
                return ListError is null ? new(ObservedAt, Sessions) : new(null, null);
            }
        }
        public Exception? ListError { get; init; }
        /// <summary>Runs after the runner has made its list and before the caller gets it.</summary>
        public Func<Task>? Listed { get; init; }
        public int KillCalls { get; private set; }
        public int GenerationStopCalls { get; private set; }
        public int InputCalls { get; private set; }
        public int StartCalls { get; private set; }

        public async Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct)
        {
            if (ListError is not null) throw ListError;
            if (Listed is not null) await Listed();
            return Sessions;
        }

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
        {
            StartCalls++;
            throw new NotSupportedException();
        }

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
        {
            InputCalls++;
            throw new NotSupportedException();
        }

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
        {
            KillCalls++;
            throw new NotSupportedException();
        }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct)
        {
            GenerationStopCalls++;
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));

        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
