using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

// The unit cases use one writer. The integration class owns isolation, reload and constraints.
internal sealed class InMemoryAgentPinnedInstructionStore(InMemoryUnitOfWork unitOfWork) : IAgentPinnedInstructionStore
{
    private readonly SequentialTrackedRows<Agent> _agents = new(unitOfWork, row => row.Id);
    private readonly SequentialTrackedRows<AgentPinnedInstruction> _pins = new(unitOfWork, row => row.Id);
    private readonly SequentialTrackedRows<AgentPinnedInstructionState> _states = new(unitOfWork, row => row.AgentId);
    private readonly SequentialTrackedRows<AgentPinProjection> _projections = new(unitOfWork, row => row.Id);
    private readonly SequentialTrackedRows<AgentPinReconciliation> _reconciliations = new(unitOfWork, row => row.AgentId);
    private readonly SequentialTrackedRows<AgentPinCleanupRecord> _cleanup = new(unitOfWork, row => row.Id);
    private readonly SequentialTrackedRows<AgentPinOperation> _operations = new(unitOfWork, row => row.Id);
    private readonly InMemoryRows<AgentSession> _sessions = new(row => row.Id);

    public InMemoryRows<Agent> Agents => _agents.Rows;
    public InMemoryRows<AgentPinnedInstruction> Pins => _pins.Rows;
    public InMemoryRows<AgentPinnedInstructionState> States => _states.Rows;

    public Task<Agent> GetAgentAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(_agents.Track(Agents.Snapshot().Single(row => row.Id == agentId)));

    public Task<Agent> ReadAgentAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(Agents.Snapshot().Single(row => row.Id == agentId));

    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(_agents.Find(row => row.Id == agentId));

    public Task<List<AgentPinnedInstruction>> ActivePinsAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(OrderedPins(agentId).Where(row => row.RevokedAt is null).Select(_pins.Track).ToList());

    public Task<List<AgentPinnedInstruction>> OtherActivePinsAsync(Guid agentId, Guid pinId, CancellationToken ct) =>
        Task.FromResult(OrderedPins(agentId).Where(row => row.RevokedAt is null && row.Id != pinId)
            .Select(_pins.Track).ToList());

    public Task<AgentPinnedInstruction?> FindPinAsync(Guid agentId, Guid pinId, CancellationToken ct) =>
        Task.FromResult(_pins.Find(row => row.AgentId == agentId && row.Id == pinId));

    public Task<AgentPinnedInstruction?> LatestRevokedSourceAsync(
        Guid agentId, string sourceNamespace, string? sourceKey, CancellationToken ct) =>
        Task.FromResult(Pins.Snapshot().Where(row => row.AgentId == agentId && row.SourceNamespace == sourceNamespace
                && row.SourceKey == sourceKey && row.RevokedAt is not null)
            .OrderByDescending(row => row.RevokedAt).Select(_pins.Track).FirstOrDefault());

    public Task<AgentPinnedInstructionState?> ReadStateAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(States.FirstOrDefault(row => row.AgentId == agentId));

    public Task<AgentPinnedInstructionState?> FindStateAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(_states.Find(row => row.AgentId == agentId));

    public Task<AgentPinProjection?> FindProjectionAsync(Guid projectionId, CancellationToken ct) =>
        Task.FromResult(_projections.Find(row => row.Id == projectionId));

    public Task<List<AgentPinProjection>> FindProjectionsAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(_projections.Rows.Snapshot().Where(row => row.AgentId == agentId)
            .Select(_projections.Track).ToList());

    public Task<AgentPinOperation?> FindOperationAsync(Guid agentId, Guid requestId, CancellationToken ct) =>
        Task.FromResult(_operations.Rows.FirstOrDefault(row => row.AgentId == agentId && row.RequestId == requestId));

    public Task<AgentPinReconciliation?> ReadReconciliationAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(_reconciliations.Rows.FirstOrDefault(row => row.AgentId == agentId));

    public Task<List<AgentPinProjection>> ReadProjectionsAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(_projections.Rows.Snapshot().Where(row => row.AgentId == agentId)
            .OrderBy(row => row.CreatedAt).ToList());

    public Task<int> PendingCleanupCountAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(_cleanup.Rows.Snapshot().Count(row =>
            row.OriginalAgentId == agentId && row.Status == PinCleanupStatus.Pending));

    public Task<AgentSession?> ReadSessionAsync(Guid sid, CancellationToken ct) =>
        Task.FromResult(_sessions.FirstOrDefault(row => row.Id == sid));

    public Task<AgentPinnedInstructionState?> LockStateAsync(Guid agentId, CancellationToken ct) =>
        FindStateAsync(agentId, ct);

    public Task<AgentPinReconciliation?> FindReconciliationAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(_reconciliations.Find(row => row.AgentId == agentId));

    public Task<AgentPinProjection?> FindLocationAsync(Guid agentId, string host, string cwd, CancellationToken ct) =>
        Task.FromResult(_projections.Find(row =>
            row.AgentId == agentId && row.CanonicalHost == host && row.CanonicalCwd == cwd));

    public Task<int?> MaxLocationGenerationAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(_projections.Rows.Snapshot().Where(row => row.AgentId == agentId)
            .Max(row => (int?)row.LocationGeneration));

    public Task<List<AgentPinnedInstruction>> ReadPinsAsync(Guid agentId, bool includeRevoked, CancellationToken ct) =>
        Task.FromResult(OrderedPins(agentId).Where(row => includeRevoked || row.RevokedAt is null).ToList());

    public Task ReloadStateAsync(AgentPinnedInstructionState state, CancellationToken ct) => Task.CompletedTask;

    private IOrderedEnumerable<AgentPinnedInstruction> OrderedPins(Guid agentId) =>
        Pins.Snapshot().Where(row => row.AgentId == agentId).OrderBy(row => row.CreatedAt).ThenBy(row => row.Id);

    public void Add(AgentPinnedInstruction row) => _pins.Add(row);
    public void Add(AgentPinnedInstructionState row) => _states.Add(row);
    public void Add(AgentPinProjection row) => _projections.Add(row);
    public void Add(AgentPinReconciliation row) => _reconciliations.Add(row);
    public void Add(AgentPinCleanupRecord row) => _cleanup.Add(row);
    public void Add(AgentPinOperation row) => _operations.Add(row);
}
