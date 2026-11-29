using System.Diagnostics;
using Antiphon.GitInProcess;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// The runner's single-ref pushes made by libgit2 (<see cref="InProcessGitReads.TryPush"/>) against git's own push of
/// the same command from a twin clone into a twin bare origin: the remote refs each leaves, the local refs (a push to
/// a URL updates no tracking ref; one to origin does), the porcelain status line's meaning, and the objects the remote
/// then holds. Over a new branch, a fast-forward and an equal tip. A non-fast-forward, and anything the remote or a
/// hook would decide, is handed back (null) before anything is sent. Real temp repositories, git on PATH.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class LibGit2PushVsGitTests
{
    private static readonly string NullFile = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    private static IReadOnlyDictionary<string, string?> Child()
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var env = new Dictionary<string, string?>(comparer);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            env[(string)e.Key] = (string?)e.Value;
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_CONFIG_GLOBAL"] = NullFile;
        env["GIT_TERMINAL_PROMPT"] = "0";
        env["GIT_OPTIONAL_LOCKS"] = "0";
        // The runner tests' isolation: a count of zero injects nothing, and is taken.
        env["GIT_CONFIG_COUNT"] = "0";
        return env;
    }

    private static async Task<(int Exit, string Output, string Error)> RunAsync(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var (key, value) in Child()) start.Environment[key] = value;
        foreach (var (key, value) in new[] { ("GIT_AUTHOR_NAME", "t"), ("GIT_AUTHOR_EMAIL", "t@example.invalid"),
                     ("GIT_COMMITTER_NAME", "t"), ("GIT_COMMITTER_EMAIL", "t@example.invalid") })
            start.Environment[key] = value;
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await output, await error);
    }

    private static async Task<string> GitAsync(string cwd, params string[] args)
    {
        var (exit, output, error) = await RunAsync(cwd, args);
        exit.ShouldBe(0, $"git {string.Join(' ', args)}{Environment.NewLine}{error}");
        return output;
    }

    private sealed class World : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("push-diff-").FullName;
        public string Seed => Path.Combine(Root, "seed");
        public string MyOrigin => Path.Combine(Root, "my-origin.git");
        public string TheirOrigin => Path.Combine(Root, "their-origin.git");
        public string Mine => Path.Combine(Root, "mine");
        public string Theirs => Path.Combine(Root, "theirs");
        public string MyUrl => MyOrigin.Replace('\\', '/');
        public string TheirUrl => TheirOrigin.Replace('\\', '/');
        public void Dispose() { try { ReadOnlyDirectory.Delete(Root); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    /// <summary>Two identical bare origins and a clone of each, with the same commits (same ids) on a local branch.</summary>
    private static async Task<World> WorldAsync()
    {
        var w = new World();
        Directory.CreateDirectory(w.Seed);
        await GitAsync(w.Seed, "init", "-q", "-b", "master");
        await CommitAsync(w.Seed, "seed");
        await GitAsync(w.Root, "clone", "-q", "--bare", w.Seed, w.MyOrigin);
        await GitAsync(w.Root, "clone", "-q", "--bare", w.Seed, w.TheirOrigin);
        await GitAsync(w.Root, "clone", "-q", w.MyUrl, w.Mine);
        await GitAsync(w.Root, "clone", "-q", w.TheirUrl, w.Theirs);
        return w;
    }

    private static async Task CommitAsync(string cwd, string name)
    {
        await File.WriteAllTextAsync(Path.Combine(cwd, name + ".txt"), name + "\n");
        await GitAsync(cwd, "add", "-A");
        // A fixed date: both clones make the same commit, so the ids agree.
        var (exit, _, error) = await RunAsyncWithDate(cwd, "commit", "-q", "-m", name);
        exit.ShouldBe(0, error);
    }

    private static Task<(int, string, string)> RunAsyncWithDate(string cwd, params string[] args)
    {
        return RunWithEnvAsync(cwd, new() { ["GIT_AUTHOR_DATE"] = "2026-01-01T00:00:00Z", ["GIT_COMMITTER_DATE"] = "2026-01-01T00:00:00Z" }, args);
    }

    private static async Task<(int, string, string)> RunWithEnvAsync(string cwd, Dictionary<string, string> extra, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var (key, value) in Child()) start.Environment[key] = value;
        foreach (var (key, value) in new[] { ("GIT_AUTHOR_NAME", "t"), ("GIT_AUTHOR_EMAIL", "t@example.invalid"),
                     ("GIT_COMMITTER_NAME", "t"), ("GIT_COMMITTER_EMAIL", "t@example.invalid") })
            start.Environment[key] = value;
        foreach (var (key, value) in extra) start.Environment[key] = value;
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await output, await error);
    }

    private static async Task BothAsync(World w, Func<string, Task> step)
    {
        await step(w.Mine);
        await step(w.Theirs);
    }

    private static Task<string> RefsAsync(string cwd) => GitAsync(cwd, "for-each-ref", "--format=%(refname) %(objectname)");

    /// <summary>The porcelain status line's flag, refs and (for an update) old and new ids resolved in <paramref name="cwd"/>.</summary>
    private static async Task<string> StatusAsync(string cwd, string porcelain)
    {
        var lines = porcelain.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldStartWith("To ");
        lines[^1].ShouldBe("Done");
        lines.Length.ShouldBe(3, porcelain);
        var fields = lines[1].Split('\t');
        if (fields[0] != " ") return fields[0] + " " + fields[1] + " " + fields[2];
        var ids = fields[2].Split("..");
        var old = (await GitAsync(cwd, "rev-parse", ids[0])).Trim();
        var updated = (await GitAsync(cwd, "rev-parse", ids[1])).Trim();
        return "  " + fields[1] + " " + old + ".." + updated;
    }

    /// <summary>libgit2 pushes from Mine to its origin, git from Theirs to its; everything observable agrees.</summary>
    private static async Task PushBothAsync(World w, bool park, string branch)
    {
        var tip = (await GitAsync(w.Mine, "rev-parse", "refs/heads/" + branch)).Trim();
        (await GitAsync(w.Theirs, "rev-parse", "refs/heads/" + branch)).Trim().ShouldBe(tip);
        string[] Args(string url) => park
            ? ["push", "--porcelain", "--no-follow-tags", "--recurse-submodules=no", "--", url, tip + ":refs/heads/" + branch]
            : ["push", "origin", "refs/heads/" + branch + ":refs/heads/" + branch];
        var shape = string.Join(' ', Args("<url>"));
        var answered = InProcessGitReads.TryPush(w.Mine, Args(w.MyUrl), Child(), CancellationToken.None);
        answered.ShouldNotBeNull("must be pushed in process: " + shape + ": " + InProcessGitReads.LastFetchDecline);
        var (exit, output, error) = await RunAsync(w.Theirs, Args(w.TheirUrl));
        answered.Value.ExitCode.ShouldBe(exit, shape + Environment.NewLine + error);
        if (park)
            (await StatusAsync(w.Mine, answered.Value.Output)).Replace(w.MyUrl, "<url>")
                .ShouldBe((await StatusAsync(w.Theirs, output)).Replace(w.TheirUrl, "<url>"), shape);
        else answered.Value.Output.ShouldBe("", shape);
        (await RefsAsync(w.MyOrigin)).ShouldBe(await RefsAsync(w.TheirOrigin), shape);
        // Local refs agree, except origin's tracking ref after a push to its URL: git 2.56 treats that URL as origin
        // and updates it, git 2.43 (and the in-process push) do not. No caller reads it before fetching again.
        var tracked = "refs/remotes/origin/" + branch + " ";
        string Local(string refs) => string.Join('\n', refs.Split('\n').Where(l => !(park && l.StartsWith(tracked, StringComparison.Ordinal))));
        Local(await RefsAsync(w.Mine)).ShouldBe(Local(await RefsAsync(w.Theirs)), shape);
        (await RunAsync(w.MyOrigin, "fsck", "--connectivity-only", "--no-dangling")).Exit.ShouldBe(0, shape);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Push_matches_git_for_a_new_branch_a_fast_forward_and_an_equal_tip(bool park)
    {
        using var w = await WorldAsync();
        await BothAsync(w, async c => { await GitAsync(c, "checkout", "-q", "-b", "feat"); await CommitAsync(c, "feat-1"); });
        await PushBothAsync(w, park, "feat");
        await BothAsync(w, c => CommitAsync(c, "feat-2"));
        await PushBothAsync(w, park, "feat");
        await PushBothAsync(w, park, "feat");
        if (!park)
        {
            // Up to date with a stale tracking ref: git's push to origin refreshes it anyway.
            await BothAsync(w, c => GitAsync(c, "update-ref", "refs/remotes/origin/feat", "feat~1"));
            await PushBothAsync(w, park, "feat");
        }
    }

    /// <summary>
    /// The swap the in-process push makes its destination update with (git's ref-locking protocol): it moves a ref
    /// only from the tip it was told, creates one only while absent, reads packed refs, and fails while a git writer
    /// holds the lock, changing nothing in each refusal. (LibGit2Sharp's own UpdateTarget overwrites a moved ref.)
    /// </summary>
    [Test]
    public async Task The_destination_swap_refuses_a_ref_that_moved()
    {
        using var w = await WorldAsync();
        var master = (await GitAsync(w.MyOrigin, "rev-parse", "master")).Trim();
        await GitAsync(w.Mine, "checkout", "-q", "-b", "feat");
        await CommitAsync(w.Mine, "feat-1");
        await CommitAsync(w.Mine, "feat-2");
        await GitAsync(w.Mine, "push", "-q", "origin", "feat~1:refs/heads/moving", "feat:refs/heads/other");
        var one = (await GitAsync(w.Mine, "rev-parse", "feat~1")).Trim();
        var two = (await GitAsync(w.Mine, "rev-parse", "feat")).Trim();
        async Task<string> At(string name) => (await GitAsync(w.MyOrigin, "rev-parse", name)).Trim();

        // Moved since it was read: refused.
        await GitAsync(w.MyOrigin, "update-ref", "refs/heads/moving", two);
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/moving", one, master).ShouldBeFalse();
        (await At("refs/heads/moving")).ShouldBe(two);
        // Exists where absent was expected: refused.
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/other", null, one).ShouldBeFalse();
        (await At("refs/heads/other")).ShouldBe(two);
        // A git writer holds the lock: refused, and its lock left alone.
        var lockFile = Path.Combine(w.MyOrigin, "refs", "heads", "moving.lock");
        await File.WriteAllTextAsync(lockFile, "");
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/moving", two, one).ShouldBeFalse();
        File.Exists(lockFile).ShouldBeTrue();
        File.Delete(lockFile);
        // The expected tip, loose or packed: swapped, and git reads the new value.
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/moving", two, one).ShouldBeTrue();
        (await At("refs/heads/moving")).ShouldBe(one);
        await GitAsync(w.MyOrigin, "pack-refs", "--all");
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/other", one, master).ShouldBeFalse();
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/other", two, one).ShouldBeTrue();
        (await At("refs/heads/other")).ShouldBe(one);
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/new/nested", null, two).ShouldBeTrue();
        (await At("refs/heads/new/nested")).ShouldBe(two);
        // A new name clashing by directory prefix with a ref, loose or packed (git refuses it): refused.
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/other/x", null, two).ShouldBeFalse(); // packed refs/heads/other
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/new", null, two).ShouldBeFalse();     // loose refs/heads/new/nested
        File.Exists(Path.Combine(w.MyOrigin, "refs", "heads", "other", "x")).ShouldBeFalse();
        // A refused new nested name leaves no directory behind.
        var heldDir = Path.Combine(w.MyOrigin, "refs", "heads", "held");
        Directory.CreateDirectory(heldDir);
        await File.WriteAllTextAsync(Path.Combine(heldDir, "x.lock"), "");
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/held/x", null, two).ShouldBeFalse();
        File.Delete(Path.Combine(heldDir, "x.lock"));
        Directory.Delete(heldDir);
        InProcessGitReads.SwapRef(w.MyOrigin, "refs/heads/fresh/deep/x", one, two).ShouldBeFalse();
        Directory.Exists(Path.Combine(w.MyOrigin, "refs", "heads", "fresh")).ShouldBeFalse();
        (await RunAsync(w.MyOrigin, "fsck", "--connectivity-only")).Exit.ShouldBe(0);
    }

    [Test]
    public async Task A_non_fast_forward_and_what_the_remote_or_a_hook_decides_are_left_to_git()
    {
        using var w = await WorldAsync();
        await GitAsync(w.Mine, "checkout", "-q", "-b", "feat");
        await CommitAsync(w.Mine, "feat-1");
        var tip = (await GitAsync(w.Mine, "rev-parse", "HEAD")).Trim();
        string[] park = ["push", "--porcelain", "--no-follow-tags", "--recurse-submodules=no", "--", w.MyUrl, tip + ":refs/heads/feat"];
        var child = Child();
        void Declined(string why, string reason, string[]? args = null)
        {
            InProcessGitReads.TryPush(w.Mine, args ?? park, child, CancellationToken.None).ShouldBeNull(why);
            InProcessGitReads.LastFetchDecline.ShouldBe(reason, why);
        }

        // Not the shapes taken.
        foreach (var args in new[]
                 {
                     new[] { "push", "--porcelain", "--no-follow-tags", "--recurse-submodules=no", "--", w.MyUrl, "+" + tip + ":refs/heads/feat" },
                     new[] { "push", "--porcelain", "--no-follow-tags", "--recurse-submodules=no", "--", w.MyUrl, "HEAD:refs/heads/feat" },
                     new[] { "push", "--porcelain", "--no-follow-tags", "--recurse-submodules=no", "--", w.MyUrl, tip + ":refs/tags/x" },
                     new[] { "push", "origin", "refs/heads/feat:refs/heads/other" },
                     new[] { "push", "--force", "origin", "refs/heads/feat:refs/heads/feat" },
                     new[] { "push", "origin", "feat" },
                 })
        {
            InProcessGitReads.IsSingleRefPush(args).ShouldBeFalse(string.Join(' ', args));
            InProcessGitReads.TryPush(w.Mine, args, child, CancellationToken.None).ShouldBeNull(string.Join(' ', args));
        }

        // Another URL than origin's, or a network one.
        Declined("other url", "push url", ["push", "--porcelain", "--no-follow-tags", "--recurse-submodules=no", "--", w.TheirUrl, tip + ":refs/heads/feat"]);
        // Hooks: a local pre-push, a remote one.
        var prePush = Path.Combine(w.Mine, ".git", "hooks", "pre-push");
        await File.WriteAllTextAsync(prePush, "#!/bin/sh\nexit 0\n");
        Declined("pre-push", "local hook");
        File.Delete(prePush);
        var preReceive = Path.Combine(w.MyOrigin, "hooks", "pre-receive");
        await File.WriteAllTextAsync(preReceive, "#!/bin/sh\nexit 1\n");
        Declined("pre-receive", "remote hook");
        File.Delete(preReceive);
        // Remote config receive-pack applies.
        foreach (var key in new[] { "receive.denyNonFastForwards", "transfer.fsckObjects" })
        {
            using (var origin = new LibGit2Sharp.Repository(w.MyOrigin)) origin.Config.Set(key, "true", LibGit2Sharp.ConfigurationLevel.Local);
            Declined(key, "remote config");
            using (var origin = new LibGit2Sharp.Repository(w.MyOrigin)) origin.Config.Unset(key, LibGit2Sharp.ConfigurationLevel.Local);
        }
        // A reflog the remote keeps for the ref (receive-pack would append to it).
        var reflog = Path.Combine(w.MyOrigin, "logs", "refs", "heads", "feat");
        Directory.CreateDirectory(Path.GetDirectoryName(reflog)!);
        await File.WriteAllTextAsync(reflog, "");
        Declined("remote reflog file", "remote reflog");
        File.Delete(reflog);
        using (var origin = new LibGit2Sharp.Repository(w.MyOrigin)) origin.Config.Set("core.logAllRefUpdates", "always", LibGit2Sharp.ConfigurationLevel.Local);
        Declined("remote reflog config", "remote reflog");
        using (var origin = new LibGit2Sharp.Repository(w.MyOrigin)) origin.Config.Unset("core.logAllRefUpdates", LibGit2Sharp.ConfigurationLevel.Local);
        // A fetch refspec other than the default: libgit2's push would update other tracking refs.
        using (var repo = new LibGit2Sharp.Repository(w.Mine))
        {
            repo.Config.UnsetAll("remote.origin.fetch", LibGit2Sharp.ConfigurationLevel.Local);
            repo.Config.Set("remote.origin.fetch", "+refs/*:refs/remotes/origin/*", LibGit2Sharp.ConfigurationLevel.Local);
        }
        Declined("fetch refspec", "origin config");
        using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Set("remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*", LibGit2Sharp.ConfigurationLevel.Local);
        // Local push config.
        foreach (var (key, value) in new[] { ("push.followTags", "true"), ("remote.origin.pushurl", w.TheirUrl), ("remote.origin.push", "refs/heads/*:refs/heads/*") })
        {
            using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Set(key, value, LibGit2Sharp.ConfigurationLevel.Local);
            InProcessGitReads.TryPush(w.Mine, park, child, CancellationToken.None).ShouldBeNull(key);
            using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Unset(key, LibGit2Sharp.ConfigurationLevel.Local);
        }

        // A non-fast-forward: the remote has moved on to a commit this clone lacks, then one it has but is not under.
        await GitAsync(w.Theirs, "checkout", "-q", "-b", "feat");
        await CommitAsync(w.Theirs, "elsewhere");
        await GitAsync(w.Theirs, "push", "-q", "origin", "feat");
        await GitAsync(w.Theirs, "push", "-q", w.MyUrl, "feat");
        var remoteBefore = await RefsAsync(w.MyOrigin);
        Declined("remote moved on", "not a fast-forward");
        await GitAsync(w.Mine, "fetch", "-q", "origin");
        Declined("remote diverged", "not a fast-forward");
        (await RefsAsync(w.MyOrigin)).ShouldBe(remoteBefore);
        // git refuses it too.
        (await RunAsync(w.Mine, park)).Exit.ShouldBe(1);

        // A non-bare remote is git's (libgit2's local push writes only into a bare one).
        var nonBare = Path.Combine(w.Root, "non-bare");
        await GitAsync(w.Root, "clone", "-q", w.Seed, nonBare);
        using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Set("remote.origin.url", nonBare.Replace('\\', '/'), LibGit2Sharp.ConfigurationLevel.Local);
        Declined("non-bare", "non-bare remote", ["push", "--porcelain", "--no-follow-tags", "--recurse-submodules=no", "--", nonBare.Replace('\\', '/'), tip + ":refs/heads/feat2"]);
        using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Set("remote.origin.url", "https://example.invalid/x.git", LibGit2Sharp.ConfigurationLevel.Local);
        Declined("network", "network remote", ["push", "--porcelain", "--no-follow-tags", "--recurse-submodules=no", "--", "https://example.invalid/x.git", tip + ":refs/heads/feat2"]);
    }
}
