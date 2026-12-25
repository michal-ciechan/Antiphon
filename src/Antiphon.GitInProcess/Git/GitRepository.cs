using Antiphon.GitInProcess;

namespace Antiphon.GitApi;

/// <summary>
/// <see cref="IGitRepository"/> answered by libgit2 in process wherever it can answer correctly, and by git through the
/// runner (<see cref="GitCommandRepository"/>) wherever it cannot. A runner hands one out only when its git children
/// read the same repository libgit2 opens. Questions that are one command go through the runner, which answers the
/// command shapes it can in process itself (InProcessGitReads); this class answers the questions that take several
/// commands.
/// </summary>
public sealed class GitRepository(IGitCommandRunner git, string path, Action? inProcessHit = null)
    : GitCommandRepository(git, path)
{
    public override Task<GitContainment> ContainsUnmergedAsync(string target, string source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        GitContainment? answer = InProcessGitInspection.Containment(Path, target, source, ct) switch
        {
            PatchContainment.Contained => GitContainment.Contained,
            PatchContainment.NotContained => GitContainment.NotContained,
            PatchContainment.HasMerge => GitContainment.Unknown,
            _ => null,
        };
        if (answer is not { } known) return base.ContainsUnmergedAsync(target, source, ct);
        inProcessHit?.Invoke();
        return Task.FromResult(known);
    }

    public override Task<bool> OperationInProgressAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (InProcessGitInspection.OperationInProgress(Path) is not { } busy) return base.OperationInProgressAsync(ct);
        inProcessHit?.Invoke();
        return Task.FromResult(busy);
    }
}
