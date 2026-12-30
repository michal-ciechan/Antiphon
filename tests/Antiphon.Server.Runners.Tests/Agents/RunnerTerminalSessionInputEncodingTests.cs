using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// Pins the runner-path prompt delivery encoding (live miss 2026-08-08): RunnerTerminalSession
/// carried interactive/card boot prompts to the session runner RAW, so a CRLF prompt's carriage
/// returns hit the TUI unnormalized and the whole prompt stranded unsubmitted in the composer —
/// the agent "never came back" after its supervised restart. SendLineAsync must write the
/// PtyInputEncoding form (LF-normalized, bracket-wrapped when multi-line) followed by the
/// submitting CR as a SEPARATE write.
/// </summary>
[Category("Unit")]
public class RunnerTerminalSessionInputEncodingTests
{
    [Test]
    public async Task SendLineAsync_writes_encoded_body_then_separate_cr()
    {
        var client = new RecordingRunnerClient();
        var session = new RunnerTerminalSession(client);
        await session.StartAsync(NewSpec(), CancellationToken.None);

        await session.SendLineAsync(
            "Work on card CARD-0001: the title\r\n\r\nDescription:\r\ndo the thing", CancellationToken.None);

        client.Inputs.Count.ShouldBe(2);
        client.Inputs[0].ShouldBe(
            "\x1b[200~Work on card CARD-0001: the title\n\nDescription:\ndo the thing\x1b[201~");
        client.Inputs[1].ShouldBe("\r");
    }

    [Test]
    public async Task AttachAsync_copies_StartedAt_and_Pid_and_polls_Exited()
    {
        var startedAt = DateTime.UtcNow.AddMinutes(-3);
        var client = new RecordingRunnerClient
        {
            GetStatus = "Running",
            GetPid = 4242,
            GetStartedAt = startedAt,
        };
        var sessionId = Guid.NewGuid();
        var session = new RunnerTerminalSession(client);

        await session.AttachAsync(sessionId, CancellationToken.None);

        session.SessionId.ShouldBe(sessionId);
        session.Pid.ShouldBe(4242);
        session.StartedAt.ShouldBe(startedAt);
        session.Exited.IsCompleted.ShouldBeFalse();

        client.GetStatus = "Exited";
        client.GetExitCode = 0;
        var exit = await session.Exited.WaitAsync(TimeSpan.FromSeconds(30));
        exit.ShouldBe(0);
    }

    [Test]
    public async Task AttachAsync_throws_when_the_runner_session_is_not_Running()
    {
        var client = new RecordingRunnerClient { GetStatus = "Exited" };
        var session = new RunnerTerminalSession(client);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => session.AttachAsync(Guid.NewGuid(), CancellationToken.None));
        ex.Message.ShouldContain("Exited");
    }

    [Test]
    public async Task AttachAsync_throws_when_the_session_is_unknown()
    {
        var client = new RecordingRunnerClient { GetThrows = new KeyNotFoundException("missing") };
        var session = new RunnerTerminalSession(client);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => session.AttachAsync(Guid.NewGuid(), CancellationToken.None));
        ex.Message.ShouldContain("does not know");
    }

    [Test]
    public async Task SendLineAsync_leaves_single_line_prompts_unwrapped()
    {
        var client = new RecordingRunnerClient();
        var session = new RunnerTerminalSession(client);
        await session.StartAsync(NewSpec(), CancellationToken.None);

        await session.SendLineAsync("/rename Antiphon", CancellationToken.None);

        client.Inputs.ShouldBe(["/rename Antiphon", "\r"]);
    }

    /// <summary>CARD-2785: after the body a refusal no longer says that the agent has no prompt.</summary>
    [Test]
    [MatrixDataSource]
    public async Task C2785_Only_a_refusal_after_the_body_is_uncertain(
        [Matrix(AgentKind.ClaudeCode, AgentKind.Grok, AgentKind.OpenCode, AgentKind.Raw)] AgentKind kind, [Matrix(1, 2)] int refusedWrite)
    {
        var client = new RecordingRunnerClient
        {
            InputFailure = n => n != refusedWrite ? null : kind == AgentKind.ClaudeCode
                ? new ProviderDialogInputRefusedException(ConditionalInputOutcomes.ObservationUnknown)
                : new ServiceUnavailableException("Nothing was sent.", "herdr_unreachable"),
        };
        var registry = Options.Create(new AgentRegistrySettings());
        var blind = Options.Create(new SupervisionSettings { DeliveryVerification = new() { Enabled = false } });
        IAgentProtocolAdapter adapter = kind switch
        {
            AgentKind.ClaudeCode => new RunnerClaudeAdapter(client, registry, blind),
            AgentKind.Grok => new RunnerGrokAdapter(client, registry, blind),
            AgentKind.OpenCode => new RunnerOpenCodeAdapter(client, registry),
            _ => new RunnerRawAdapter(client),
        };
        await adapter.StartAsync(NewSpec() with { Kind = kind, AcceptedStartedAt = client.Accepted }, CancellationToken.None);

        var thrown = await Should.ThrowAsync<Exception>(() => adapter.SendPromptAsync("work", CancellationToken.None));

        client.Inputs.Count.ShouldBe(refusedWrite - 1);
        (thrown is InputDeliveryUncertainException).ShouldBe(refusedWrite == 2, thrown.ToString());
    }

    private static AgentLaunchSpec NewSpec() => new(
        DefinitionName: "claude",
        Kind: AgentKind.ClaudeCode,
        Exe: "claude.exe",
        Args: [],
        Env: new Dictionary<string, string>(),
        Cwd: Path.GetTempPath(),
        Cols: 120,
        Rows: 30,
        SessionId: Guid.NewGuid());

    private sealed class RecordingRunnerClient : ISessionRunnerClient
    {
        private static readonly Guid Epoch = Guid.NewGuid();
        public DateTime Accepted { get; } = new(2026, 12, 27, 8, 0, 0, DateTimeKind.Utc);
        public List<string> Inputs { get; } = [];
        public string GetStatus { get; set; } = "Running";
        public int? GetPid { get; set; } = 1234;
        public DateTime GetStartedAt { get; set; } = DateTime.UtcNow;
        public int? GetExitCode { get; set; }
        public Exception? GetThrows { get; set; }
        public Func<int, Exception?>? InputFailure { get; init; }

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, 1234, DateTime.UtcNow, "Running", null, AgentExitReason.Unknown, 0));

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            GetThrows is not null
                ? Task.FromException<SessionRunnerSessionDto>(GetThrows)
                : Task.FromResult(new SessionRunnerSessionDto(
                    sessionId, GetPid, GetStartedAt, GetStatus, GetExitCode, AgentExitReason.Unknown, 0));

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerBufferDto(sessionId, "", 0));

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSnapshotDto(sessionId, "", "", 0, DateTime.UtcNow, Accepted,
                new ProviderDialogObservation(sessionId, Epoch, Accepted, 0, 0, ProviderDialogState.Clear, InputHistoryKnown: true)));

        public async Task<RunnerConditionalInputResult> SendConditionalInputAsync(
            Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct)
        {
            await SendInputAsync(sessionId, request.Input, ct);
            return new(sessionId, ConditionalInputOutcomes.Written);
        }

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerTranscriptDto(sessionId, [], 0));

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
        {
            if (InputFailure?.Invoke(Inputs.Count + 1) is { } failure)
                return Task.FromException(failure);
            Inputs.Add(input);
            return Task.CompletedTask;
        }

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, 0));

        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
}
}
