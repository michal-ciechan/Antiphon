using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

public interface IVerificationCleanupStore
{
    Task<AgentTask> ReloadTaskAsync(Guid taskId, CancellationToken ct);
    Task<List<Guid>> ListExecutionIdsAsync(Guid taskId, CancellationToken ct);
    Task<VerificationExecution?> FindExecutionAsync(Guid taskId, Guid executionId, CancellationToken ct);
    Task<VerificationExecution> ReloadExecutionAsync(Guid executionId, CancellationToken ct);
}

public interface IVerificationCustodyReleaseRecorder
{
    Task RecordAsync(string? runnerId, VerificationExecutionBinding binding, DateTime now, CancellationToken ct);
}
