using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.Application;

internal sealed class ReceiptForwardingRunnerClient(ISessionRunnerClient inner) : ISessionRunnerClient
{
    public List<string> Writes { get; } = [];
    public List<string> Payloads { get; } = [];
    public bool BlockWrites { get; set; }
    public string? CutAtEnter { get; set; }
    public bool CutBeforeWrite { get; set; }
    public bool WithholdBodiesAfterEsc { get; set; }
    private bool _escaped;
    public TaskCompletionSource WriteReached { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _writeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void ReleaseWrites() { _writeGate.TrySetResult(); _writeGate = new(TaskCreationOptions.RunContinuationsAsynchronously); }
    public void BeginBlockingWrites()
    {
        WriteReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        BlockWrites = true;
    }
    public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => inner.ListAsync(ct);
    public Task<SessionRunnerSessionDto> StartAsync(Guid id, AgentLaunchSpec spec, CancellationToken ct) => inner.StartAsync(id, spec, ct);
    public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) => inner.GetCapabilitiesAsync(ct);
    public Task<SessionRunnerSessionDto> GetAsync(Guid id, CancellationToken ct) => inner.GetAsync(id, ct);
    public Task<SessionRunnerBufferDto> GetBufferAsync(Guid id, CancellationToken ct) => inner.GetBufferAsync(id, ct);
    public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid id, CancellationToken ct) => inner.GetSnapshotAsync(id, ct);
    public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid id, CancellationToken ct) => inner.GetTranscriptAsync(id, ct);
    public Task SendInputAsync(Guid id, string input, CancellationToken ct) =>
        WriteAsync(input, () => inner.SendInputAsync(id, input, ct), ct);
    public async Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid id, RunnerConditionalInputRequest request, CancellationToken ct)
    {
        RunnerConditionalInputResult? result = null;
        await WriteAsync(request.Input, async () => result = await inner.SendConditionalInputAsync(id, request, ct), ct);
        return result!;
    }
    private async Task WriteAsync(string input, Func<Task> write, CancellationToken ct)
    {
        if (BlockWrites)
        {
            WriteReached.TrySetResult();
            await _writeGate.Task.WaitAsync(ct);
        }
        if (CutBeforeWrite) throw new InvalidOperationException("injected cut before any bytes");
        if (WithholdBodiesAfterEsc && _escaped && input is not "\u001b" and not "\r") return;
        if (input == "\u001b") _escaped = true;
        if (CutAtEnter == "before" && input == "\r") throw new InvalidOperationException("injected cut before Enter");
        Writes.Add(input);
        Payloads.Add(input);
        await write();
        if (CutAtEnter == "after" && input == "\r") throw new InvalidOperationException("injected cut after Enter");
    }
    public Task ClearLiveBufferAsync(Guid id, CancellationToken ct) => inner.ClearLiveBufferAsync(id, ct);
    public Task ResizeAsync(Guid id, int c, int r, CancellationToken ct) => inner.ResizeAsync(id, c, r, ct);
    public Task<SessionRunnerSessionDto> KillAsync(Guid id, CancellationToken ct) => inner.KillAsync(id, ct);
    public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => inner.StreamEventsAsync(ct);

    public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
        Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

    public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

    public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerTranscriptRangePage?>(null);

    public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
        Task.FromResult(new HerdrPlacementCheckResult("create"));
}
