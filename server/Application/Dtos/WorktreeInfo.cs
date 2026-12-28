namespace Antiphon.Server.Application.Dtos;

public sealed record WorktreeInfo(
    string CardId,
    string RepoPath,
    string Path,
    string Branch,
    string BaseRef,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastTouchedAt)
{
    /// <summary>
    /// CARD-1448: the saved creation intent is schema 2 and never reached CreationComplete
    /// (an interrupted <c>git worktree add</c>). Such a checkout is never adopted.
    /// </summary>
    public bool CreationIncomplete { get; init; }

    /// <summary>
    /// CARD-0695: this checkout continues a branch an earlier attempt of the same creation made, so its HEAD may be
    /// past the commit the branch started at. Set only by the creation that attached it.
    /// </summary>
    public bool Reattached { get; init; }

    /// <summary>The commit the branch was started at, with <see cref="Reattached"/>; otherwise null or equal to HEAD.</summary>
    public string? InitialSha { get; init; }

    // A fresh creation can be abandoned by its caller while it still owns the
    // creation lease. Never serialized, reconstructed from a listing or given to a reattachment.
    internal Func<Task>? RollbackCreationAsync { get; init; }
}
