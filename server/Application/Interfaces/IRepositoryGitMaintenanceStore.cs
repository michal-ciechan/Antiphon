using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-2711. The reads behind the nightly git maintenance.</summary>
public interface IRepositoryGitMaintenanceStore
{
    /// <summary>Every unarchived project's non-blank <c>LocalRepositoryPath</c>.</summary>
    Task<IReadOnlyList<string>> ListProjectRepositoriesAsync(CancellationToken ct);

    /// <summary>The Running land requests, each with its landing operation when one exists.</summary>
    Task<IReadOnlyList<(AgentTaskLandRequest Request, AgentTaskLanding? Landing)>> ListRunningLandsAsync(CancellationToken ct);
}

/// <summary>One finished git child: its exit code, or <see cref="TimedOut"/> when the limit killed it.</summary>
public sealed record GitMaintenanceProcessResult(int ExitCode, bool TimedOut)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

/// <summary>
/// CARD-2711. Starts one git child at below-normal priority, with automatic gc and maintenance
/// off for it and its children, and kills its tree at <paramref name="limit"/>.
/// </summary>
public interface IGitMaintenanceProcess
{
    Task<GitMaintenanceProcessResult> RunAsync(string repository, IReadOnlyList<string> arguments, TimeSpan limit,
        CancellationToken ct);
}
