namespace Antiphon.Checkpoints;

/// <summary>Git arguments for a checkpoint-owned detached worktree.</summary>
public static class GitWorktree
{
    public static DriverRequest Add(string worktree, string path, string sha) =>
        new("git", ["worktree", "add", "--detach", path, sha], worktree);

    public static DriverRequest Remove(string worktree, string path) =>
        new("git", ["worktree", "remove", "--force", path], worktree);
}
