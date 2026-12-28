using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests.TestHelpers;

/// <summary>A runner directory that knows only the local runner.</summary>
internal sealed class LocalRunnerDirectory(ISessionRunnerClient local) : ISessionRunnerDirectory
{
    public ISessionRunnerClient Local => local;
    public ISessionRunnerClient Resolve(string? runnerId) => local;
    public IReadOnlyList<string> KnownRunnerIds => [];
    public Guid? GetLiveStoreId(string? runnerId) => null;
    public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult<SessionRunnerOwner?>(null);
    public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
    public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
        Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("unused"));
}
