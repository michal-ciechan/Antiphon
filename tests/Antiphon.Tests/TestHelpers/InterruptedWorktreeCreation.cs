using System.Text.Json.Nodes;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-1448: turn a completed <c>WorktreeManager</c> creation into what an interrupted
/// <c>git worktree add</c> leaves behind: the admin <c>locked</c> file, a partial checkout
/// (only <c>.git</c> left), and the schema-2 intent with <c>CreationComplete=false</c>.
/// </summary>
internal static class InterruptedWorktreeCreation
{
    public static string Simulate(string worktreeRoot, string worktreePath, string lockReason = "initializing",
        bool markIncomplete = true)
    {
        var admin = AdminDirectory(worktreePath);
        File.WriteAllText(Path.Combine(admin, "locked"), lockReason);

        foreach (var entry in Directory.EnumerateFileSystemEntries(worktreePath))
        {
            if (Path.GetFileName(entry) == ".git") continue;
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }

        if (markIncomplete) MarkIncomplete(worktreeRoot, worktreePath);
        return admin;
    }

    /// <summary>
    /// CARD-1502: the process died after <c>git worktree add</c> returned but before the final save:
    /// the checkout and its registration are complete and unlocked, only the intent stays incomplete.
    /// </summary>
    public static string DiedBeforeFinalSave(string worktreeRoot, string worktreePath)
    {
        MarkIncomplete(worktreeRoot, worktreePath);
        return AdminDirectory(worktreePath);
    }

    /// <summary>
    /// CARD-0695: the process died after <c>git worktree add -b</c> made the branch and before it registered the
    /// worktree. git 2.54 leaves exactly this when its <c>git branch</c> child is killed: the branch, no registration
    /// and no directory, beside the incomplete intent.
    /// </summary>
    public static void DiedBeforeRegistration(string worktreeRoot, string worktreePath)
    {
        MarkIncomplete(worktreeRoot, worktreePath);
        LoseRegistrationAndDirectory(worktreePath);
    }

    /// <summary>The registration and the directory are both gone; the creation record and the branch remain.</summary>
    public static void LoseRegistrationAndDirectory(string worktreePath)
    {
        Directory.Delete(AdminDirectory(worktreePath), recursive: true);
        Directory.Delete(worktreePath, recursive: true);
    }

    public static string AdminDirectory(string worktreePath)
    {
        var gitFile = File.ReadAllText(Path.Combine(worktreePath, ".git")).Trim();
        const string prefix = "gitdir:";
        if (!gitFile.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Not a linked worktree: {worktreePath}");
        return Path.GetFullPath(Path.Combine(worktreePath, gitFile[prefix.Length..].Trim()));
    }

    private static void MarkIncomplete(string worktreeRoot, string worktreePath) =>
        EditRecord(worktreeRoot, worktreePath, node =>
        {
            node["creationComplete"] = false;
            node.Remove("gitDirectory");
        });

    /// <summary>Rewrites the one creation record of <paramref name="worktreePath"/>.</summary>
    public static void EditRecord(string worktreeRoot, string worktreePath, Action<JsonObject> edit)
    {
        var rewritten = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(worktreeRoot, ".antiphon", "worktrees"), "*.json"))
        {
            var node = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            if (Path.GetFullPath((string)node["path"]!) != Path.GetFullPath(worktreePath)) continue;
            edit(node);
            File.WriteAllText(file, node.ToJsonString());
            rewritten++;
        }
        if (rewritten != 1)
            throw new InvalidOperationException($"Expected one creation record for {worktreePath}, found {rewritten}.");
    }
}
