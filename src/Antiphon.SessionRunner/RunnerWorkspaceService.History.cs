using System.Text.RegularExpressions;

namespace Antiphon.SessionRunner;

public sealed partial class RunnerWorkspaceService
{
    [GeneratedRegex(@"^(?:error: Could not read (?<id>[0-9a-f]{40})|fatal: (?:bad object |unable to parse commit )(?<id>[0-9a-f]{40})|fatal: bad revision '(?<id>[0-9a-f]{40})\^\{commit\}')\r?$",
        RegexOptions.Multiline | RegexOptions.NonBacktracking)]
    private static partial Regex MissingCommit();

    // CARD-2917. A lazy promisor fetch can import the entire history. Walk offline,
    // recover at most one missing commit and repeat the same proof, including stdin.
    // Only a completed walk can authorize a release or report unpublished commits.
    internal async Task<(string? Output, string? Missing)> AuditHistoryAsync(
        string repository, string path, string[] args, string? standardInput, CancellationToken ct)
    {
        using var git = Activity?.EnterGit();
        var environment = new Dictionary<string, string>(GitEnvironmentForTest ?? new Dictionary<string, string>())
        {
            ["LC_ALL"] = "C",
            ["GIT_NO_LAZY_FETCH"] = "1"
        };
        string? failure = null;
        for (var attempt = 0; ; attempt++)
        {
            GitCallForTest?.Invoke(args);
            var walk = await RunGitCoreAsync(path, _startProcess, _timeout, ct, args, inspection: false,
                extraEnvironment: environment, standardInput: standardInput);
            var match = MissingCommit().Match(walk.Stderr);
            if (!match.Success) return walk.ExitCode == 0 ? (walk.Stdout, null) : (null, failure);

            var id = match.Groups["id"].Value;
            failure = "object missing: " + id;
            Serilog.Log.Warning("Runner history audit: object missing {CommitId}", id);
            if (attempt != 0) return (null, failure);
            try
            {
                var gitDir = Path.Combine(repository, ".git");
                if (!RunnerRepositoryMaintenance.HasPromisorPacks(gitDir)) return (null, failure);
                var check = await RunGitCoreAsync(path, _startProcess, _timeout, ct,
                    ["--no-replace-objects", "cat-file", "--batch-check"], inspection: false,
                    extraEnvironment: environment, standardInput: id + "\n");
                if (check.ExitCode != 0 || check.Stdout.Trim() != id + " missing"
                    || !await FetchCommitAsync(gitDir, id, environment, ct))
                    return (null, failure);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PhoneHomeAdmissionException)
            {
                return (null, failure);
            }
        }
    }

    private async Task<bool> FetchCommitAsync(string gitDir, string id, Dictionary<string, string> environment, CancellationToken ct)
    {
        // --depth=1 in the real repository would truncate ancestry. Keep refs,
        // shallow and config private and put only the tree-less pack in the shared ODB.
        var temp = Directory.CreateTempSubdirectory("runner-commit-");
        try
        {
            if ((await GitAsync(temp.FullName, ct, "init", "--bare", "--template=")).ExitCode != 0) return false;
            var fetch = await RunGitCoreAsync(temp.FullName, _startProcess, _timeout, ct,
                ["-c", "include.path=" + Path.Combine(gitDir, "config"), "-c", "core.bare=true",
                 "-c", "fetch.writeCommitGraph=false", "fetch", "--no-tags", "--no-write-fetch-head",
                 "--no-recurse-submodules", "--depth=1", "--filter=tree:0", "origin", id],
                inspection: false, extraEnvironment: new Dictionary<string, string>(environment)
                {
                    ["GIT_OBJECT_DIRECTORY"] = Path.Combine(gitDir, "objects")
                });
            return fetch.ExitCode == 0;
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
