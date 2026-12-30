using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers;

/// <summary>The one runner of the disk alert tests. A poll returns the sample that the test set.</summary>
internal sealed class DiskAlertPollRunner : ISessionRunnerDirectory, IRunnerHostPollClient
{
    public const string Id = "disk-alert-runner";
    public RunnerHostStatsDto? Sample { get; set; }
    public IReadOnlyList<string> KnownRunnerIds => [Id];
    public IRunnerHostPollClient? TryResolveForPolling(string? runnerId) => runnerId == Id ? this : null;
    public Task<RunnerDescriptor?> DescribeForPollingAsync(string? runnerId, CancellationToken ct) =>
        Task.FromResult<RunnerDescriptor?>(new(Id, Id, null, Sample?.At, Available: true,
            DispatchEligible: true, Stale: false, Capacity: 1, Capabilities: null));
    public Task<RunnerHostPollResult<RunnerHostStatsDto>> PollHostStatsAsync(CancellationToken ct) =>
        Task.FromResult(new RunnerHostPollResult<RunnerHostStatsDto>(RunnerHostPollStatus.Received, Sample));

    public ISessionRunnerClient Local => throw new NotSupportedException();
    public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
    public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
    public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
    public Task<RunnerHostPollResult<HostLoadHistoryPage>> PollHostHistoryAsync(string? after, CancellationToken ct) =>
        throw new NotSupportedException();
}
