using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IStandingSessionOwnershipStore"/>. The evidence is recorded
/// already reduced to what the EF joins return (non-pool owners only), so it suits decision tests.
/// </summary>
internal sealed class InMemoryStandingSessionOwnershipStore : IStandingSessionOwnershipStore
{
    public Dictionary<string, List<StandingSessionPointer>> Pointers { get; } = [];
    public Dictionary<Guid, List<Guid>> ExecutionOwners { get; } = [];
    public Dictionary<Guid, List<Guid>> IncidentOwners { get; } = [];

    public Task<List<StandingSessionPointer>> ListPointersAsync(string sessionId, CancellationToken ct) =>
        Task.FromResult(Pointers.GetValueOrDefault(sessionId)?.ToList() ?? []);

    public Task<List<Guid>> ListExecutionOwnersAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(ExecutionOwners.GetValueOrDefault(sessionId)?.Distinct().ToList() ?? []);

    public Task<List<Guid>> ListLifecycleIncidentOwnersAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(IncidentOwners.GetValueOrDefault(sessionId)?.Distinct().ToList() ?? []);
}
