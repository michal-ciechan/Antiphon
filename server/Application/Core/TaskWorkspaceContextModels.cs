using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Recorded coordinates, not execution or deletion authority. Consumers validate the live repository common
/// directory and remote execution binding before crossing their respective I/O boundaries.
/// </summary>
public sealed record TaskWorkspaceContext(DesktopWorkspaceKind Kind, Guid? BindingId, string IdentityPath,
    string GitWorkingDirectory, string? CommonDirectory, string? ExecutionDirectory, string FullRef, string? BaseSha)
{
    public TaskRefWorkspacePreparationState? PreparationState { get; init; }
    public long? BindingRevision { get; init; }
}

public interface ITaskWorkspaceContextReader
{
    Task<TaskWorkspaceContext> ResolveAsync(AgentTask task, CancellationToken ct);
    Task<TaskWorkspaceContext> RequireRemoteExecutionAsync(AgentTask task, CancellationToken ct);
}

public interface ICurrentTaskWorkspaceReader
{
    Task<TaskWorkspaceContext> ResolveCurrentAsync(AgentTask task, CancellationToken ct);
}
