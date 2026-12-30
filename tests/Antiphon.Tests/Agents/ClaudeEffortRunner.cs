using Antiphon.Agents.Pty;
using Antiphon.Agents.Pty.Tests;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace Antiphon.Tests.Agents;

/// <summary>A scripted runner that shows the Claude effort dialog, with its settings, launch spec and log.</summary>
internal static class ClaudeEffortRunner
{
    internal static AgentRegistrySettings Settings(int probe = 12000) => new()
    {
        ClaudeReadyQuietPeriodMs = 100, ClaudeReadyMaxWaitMs = 7000, ClaudeReadyMinTotalWaitMs = 0,
        ClaudeEffortPromptSettleMs = 7000, ClaudeInputProbeTimeoutMs = probe,
        ClaudeInputProbePollIntervalMs = 25, ClaudeInputProbeRetypeIntervalMs = 1000, ClaudeInputProbeClearTimeoutMs = 500
    };

    internal static AgentLaunchSpec Spec() => new("claude", AgentKind.ClaudeCode, "claude.exe",
        ["--model", "fable", "--effort", "xhigh"], new Dictionary<string,string>(), @"C:\test-owned", 120, 30, SessionId: Guid.NewGuid(), AcceptedStartedAt: DateTime.UnixEpoch);

    internal sealed class StartupLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public List<(string Message, Dictionary<string, object?> Fields)> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            Messages.Add(message);
            if (level == LogLevel.Error)
                Errors.Add((message, ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(kv => kv.Key, kv => kv.Value)));
        }
    }

    internal sealed class Client(EffortTestScreen screen) : ISessionRunnerClient
    {
        private readonly DateTime _startedAt = DateTime.UtcNow;
        private readonly ScriptedClaudeInputGuard _guard = new();
        private long _sequence;
        private bool _exited;
        public int KillCalls { get; private set; }
        public List<(Guid SessionId, DateTime Generation)> GenerationKills { get; } = [];
        public bool KillTokenWasCanceled { get; private set; }
        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
        { _guard.Bind(spec.AcceptedStartedAt); return GetAsync(sessionId, ct); }
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(new SessionRunnerSessionDto(sessionId, 4321,
            _startedAt, _exited ? "Exited" : "Running", _exited ? 0 : null, AgentExitReason.Unknown, _sequence, AcceptedStartedAt: _guard.AcceptedStartedAt));
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(new SessionRunnerBufferDto(sessionId, screen.Raw, _sequence));
        public async Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct)
        {
            var rendered = await screen.SnapshotAsync(ct);
            if (!screen.Dialog && screen.Override is null)
                rendered = ScriptedClaudeInputGuard.Composer(screen.Composer);
            return new(sessionId, screen.Raw, rendered, _sequence, _startedAt,
                _guard.AcceptedStartedAt, _guard.Observe(sessionId, _sequence, rendered));
        }
        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId,
            RunnerConditionalInputRequest request, CancellationToken ct) =>
            _guard.WriteAsync(sessionId, request, _sequence,
                screen.Dialog || screen.Override is not null ? screen.Screen : ScriptedClaudeInputGuard.Composer(screen.Composer),
                (input, token) => SendInputAsync(sessionId, input, token), ct);
        public async Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) { _sequence++; await screen.WriteAsync(input, ct); }
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerTranscriptDto(sessionId, [], 0));

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
        { KillCalls++; KillTokenWasCanceled = ct.IsCancellationRequested; _exited = true; return GetAsync(sessionId, ct); }

        // Like the runner: only the generation this client started is stopped.
        public Task<RunnerKillGenerationResult> KillGenerationAsync(
            Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct)
        {
            GenerationKills.Add((sessionId, expectedAcceptedStartedAt));
            KillTokenWasCanceled = ct.IsCancellationRequested;
            if (!SessionGeneration.Equal(_guard.AcceptedStartedAt, expectedAcceptedStartedAt))
                return Task.FromResult(new RunnerKillGenerationResult(
                    sessionId, false, KillGenerationOutcomes.Mismatch, _guard.AcceptedStartedAt));
            _exited = true;
            return Task.FromResult(new RunnerKillGenerationResult(sessionId, true, KillGenerationOutcomes.Killed,
                _guard.AcceptedStartedAt, nameof(AgentExitReason.KilledByRequest)));
        }

        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }

    internal static void DeleteScratch(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(full).StartsWith("c449-")) throw new InvalidOperationException("Unexpected test scratch path");
        Directory.Delete(full, true);
    }
}
