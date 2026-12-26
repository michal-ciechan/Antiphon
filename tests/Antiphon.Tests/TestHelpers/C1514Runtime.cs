using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers;

/// <summary>A runner runtime without sessions, for the phone-home dispatcher cases that only need its other operations.</summary>
internal sealed class C1514Runtime : IPhoneHomeRuntimeSurface
{
    public RunnerCapabilitiesDto Capabilities() => new("InboxConhost", "inbox", "owned", false, Features: [], Platform: OperatingSystem.IsWindows() ? "windows" : "linux");
    public string Health() => "Healthy"; public IReadOnlyList<RunnerSessionDto> List() => [];
    public int OwnedSessionCount => 0;
    public Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new InvalidOperationException("unrelated_session_call");
    public Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct) => throw new InvalidOperationException("unrelated_launch");
    public RunnerBufferDto GetBuffer(Guid sessionId) => throw new InvalidOperationException();
    public Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw new InvalidOperationException();
    public RunnerTranscriptDto GetTranscript(Guid sessionId) => throw new InvalidOperationException();
    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw new InvalidOperationException();
    public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) => throw new InvalidOperationException();
    public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => throw new InvalidOperationException();
    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => throw new InvalidOperationException();
    public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) => throw new InvalidOperationException();
}
