using System.Diagnostics;
using System.Text;

namespace Antiphon.RepoCommands;

/// <summary>GitHub #257: one command to run: the repo, the commit it is read and run at, its name, and who runs it.</summary>
/// <param name="Where"><c>server</c> or the runner's id, as the fire row shows it.</param>
/// <param name="Checkout">This machine's checkout of <see cref="Repo"/>; the command runs in a scratch worktree made from it at <see cref="Sha"/>.</param>
/// <param name="Tags">What this machine advertises (a runner's capability features); a command's <c>needs</c> must be among them.</param>
public sealed record RepoCommandJob(string Repo, string Sha, string Name, string Where, string Checkout, string ScratchRoot,
    IReadOnlyList<string> Tags, IReadOnlyDictionary<string, string>? Context = null);

/// <summary>
/// GitHub #257: runs a repo command the same way on the server and on a runner. It reads the definition from its own checkout at
/// the commit (fetching it when missing), never from the caller: the request names a command, it carries no command text. A command
/// for another operating system, or one that needs a tag this machine does not advertise, is refused before anything runs. The
/// command runs in a scratch worktree at that commit, removed afterwards, with <c>ANTIPHON_COMMAND_REPO</c>, <c>_SHA</c>, <c>_NAME</c>
/// and <c>_WHERE</c> set. A run whose worktree had to be left says so in its log.
/// </summary>
public static class RepoCommandExecutor
{
    public static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

    public static Task<RepoCommandRun> RunAsync(RepoCommandJob job, CancellationToken ct) => RunAsync(job, null, ct);

    /// <param name="makeScratch">Makes the empty folder for the worktree and returns its removal: null when the folder is gone, else its
    /// path and why it was left. Null leaves both to git.</param>
    public static async Task<RepoCommandRun> RunAsync(RepoCommandJob job, Func<string, Func<string?>>? makeScratch, CancellationToken ct)
    {
        RepoCommandRun NotRun(string why) => RepoCommandRun.NotRun(job.Repo, job.Sha, job.Name, job.Where, why);

        if (!IsSha(job.Sha))
            return NotRun($"'{job.Sha}' is not a commit SHA.");
        if (!Directory.Exists(job.Checkout))
            return NotRun($"The checkout {job.Checkout} does not exist.");

        if (!await HasCommitAsync(job.Checkout, job.Sha, ct))
        {
            var fetch = await GitAsync(job.Checkout, ["fetch", "--quiet", "origin", job.Sha], ct);
            if (!await HasCommitAsync(job.Checkout, job.Sha, ct))
            {
                await GitAsync(job.Checkout, ["fetch", "--quiet", "origin"], ct);
                if (!await HasCommitAsync(job.Checkout, job.Sha, ct))
                    return NotRun($"The checkout {job.Checkout} does not have commit {RepoCommandRun.Short(job.Sha)}, and fetching it failed: {Cap(fetch.Error, 300)}");
            }
        }

        var file = await GitAsync(job.Checkout, ["show", $"{job.Sha}:{RepoCommandsFile.FilePath}"], ct);
        if (file.Code != 0)
            return NotRun($"{RepoCommandsFile.FilePath} does not exist at {RepoCommandRun.Short(job.Sha)}.");
        var commands = RepoCommandsFile.Parse(file.Output.Replace("\r\n", "\n", StringComparison.Ordinal));
        if (commands.Find(job.Name, out var why) is not { } definition)
            return NotRun(why!);
        if (Refusal(definition, RepoCommandPlatform.Current, job.Tags) is { } refusal)
            return NotRun(refusal) with { Display = definition.Display };

        // The server and runner supply existing checkouts. Read only local config so our
        // per-call -c cannot mask a missing setting for Git run by the command itself.
        var longPaths = await GitAsync(job.Checkout, ["config", "--local", "--bool", "--get", "core.longpaths"], ct);
        if (longPaths.Code == 1 || (longPaths.Code == 0 && longPaths.Output.Trim() == "false"))
            longPaths = await GitAsync(job.Checkout, ["config", "--local", "core.longpaths", "true"], ct);
        if (longPaths.Code != 0)
            return NotRun($"Could not enable core.longpaths in {job.Checkout}: {Cap(longPaths.Error, 300)}") with { Display = definition.Display };

        Directory.CreateDirectory(job.ScratchRoot);
        var worktree = Path.Combine(job.ScratchRoot, $"cmd-{job.Name}-{RepoCommandRun.Short(job.Sha)}-{Guid.NewGuid().ToString("N")[..8]}");
        var removeScratch = makeScratch?.Invoke(worktree);
        RepoCommandRun run;
        string? left;
        try
        {
            run = await RunInWorktreeAsync();
        }
        finally
        {
            left = await RemoveWorktreeAsync(job.Checkout, worktree, removeScratch);
        }

        return left is null ? run : run with { LogTail = $"{run.LogTail}\n[antiphon] The command's checkout {left}".TrimStart('\n') };

        async Task<RepoCommandRun> RunInWorktreeAsync()
        {
            var add = await GitAsync(job.Checkout, ["worktree", "add", "--detach", "--quiet", worktree, job.Sha], ct);
            if (add.Code != 0)
                return NotRun($"Could not make a worktree at {RepoCommandRun.Short(job.Sha)}: {Cap(add.Error, 300)}") with { Display = definition.Display };
            string program;
            try
            {
                program = RepoCommandPlatform.ResolveProgram(worktree, definition.Run[0]);
            }
            catch (InvalidOperationException ex)
            {
                return NotRun(ex.Message) with { Display = definition.Display };
            }

            var environment = new Dictionary<string, string>(definition.Env, StringComparer.Ordinal)
            {
                ["ANTIPHON_COMMAND_REPO"] = job.Repo,
                ["ANTIPHON_COMMAND_SHA"] = job.Sha,
                ["ANTIPHON_COMMAND_NAME"] = job.Name,
                ["ANTIPHON_COMMAND_WHERE"] = job.Where,
            };
            foreach (var (name, value) in job.Context ?? new Dictionary<string, string>())
            {
                if (name.StartsWith("ANTIPHON_COMMAND_", StringComparison.Ordinal))
                    environment[name] = value;
            }

            var argv = new List<string>(definition.Run) { [0] = program };
            var result = await RepoCommandProcess.RunAsync(argv, worktree, environment, definition.Timeout, ct);
            if (result.StartError is { } startError)
                return NotRun(startError) with { DurationMs = result.DurationMs, Display = definition.Display };
            return new RepoCommandRun(job.Repo, job.Sha, job.Name, job.Where, result.ExitCode, result.TimedOut, null, result.DurationMs,
                result.LogTail, result.LastStdoutLine, result.TimedOut ? null : RepoCommandReport.TryParse(result.LastStdoutLine), definition.Display);
        }
    }

    /// <summary>Why a command may not run on a machine with this operating system and these tags; null when it may.</summary>
    public static string? Refusal(RepoCommandDefinition definition, string? machineOs, IEnumerable<string>? tags)
    {
        if (!RepoCommandPlatform.Matches(definition.Os, machineOs))
            return $"'{definition.Name}' runs on {definition.Os}; this machine is {machineOs ?? "an unknown operating system"}. Nothing ran.";
        var missing = RepoCommandPlatform.MissingNeeds(definition.Needs, tags);
        return missing.Count > 0
            ? $"'{definition.Name}' needs {string.Join(", ", missing)}, which this machine does not advertise. Nothing ran."
            : null;
    }

    private static async Task<string?> RemoveWorktreeAsync(string checkout, string worktree, Func<string?>? removeScratch)
    {
        try
        {
            // CARD-2842: git too empties what is mounted in the worktree before it finds the folder busy.
            if ((removeScratch is null ? MountIn(worktree) : removeScratch()) is { } left)
                return left;
            var removed = await GitAsync(checkout, ["worktree", "remove", "--force", worktree], CancellationToken.None);
            if (removed.Code != 0 && Directory.Exists(worktree))
            {
                Directory.Delete(worktree, recursive: true);
                await GitAsync(checkout, ["worktree", "prune"], CancellationToken.None);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{worktree} was left: {ex.Message}";
        }
    }

    // macOS names a mount below its temporary folder by the path without the link, /private/var/... for /var/...
    private static string? MountIn(string worktree) => OperatingSystem.IsWindows() ? null
        : DriveInfo.GetDrives().Select(drive => drive.Name).FirstOrDefault(name => $"{name}/".StartsWith($"{worktree}/", StringComparison.Ordinal)
            || $"{name}/".StartsWith($"/private{worktree}/", StringComparison.Ordinal)) is { } mount
            ? $"{worktree} was left: no_follow_mount: {mount}" : null;

    internal static bool IsSha(string sha) => sha.Length is >= 7 and <= 64 && sha.All(Uri.IsHexDigit);

    private static async Task<bool> HasCommitAsync(string checkout, string sha, CancellationToken ct) =>
        (await GitAsync(checkout, ["cat-file", "-e", $"{sha}^{{commit}}"], ct)).Code == 0;

    internal sealed record GitResult(int Code, string Output, string Error);

    internal static ProcessStartInfo GitStartInfo(string checkout, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = checkout,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.longpaths=true");
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(checkout);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        return start;
    }

    internal static async Task<GitResult> GitAsync(string checkout, IReadOnlyList<string> args, CancellationToken ct)
    {
        var start = GitStartInfo(checkout, args);
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start");
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(GitTimeout);
            try
            {
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new GitResult(-1, "", $"git {args[0]} did not finish in {GitTimeout.TotalMinutes:0} minutes.");
            }

            return new GitResult(process.ExitCode, await output, (await error).Trim());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new GitResult(-1, "", $"git could not start: {ex.Message}");
        }
    }

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max] + "...";
}
