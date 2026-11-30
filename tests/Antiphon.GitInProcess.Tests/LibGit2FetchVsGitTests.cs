using System.Diagnostics;
using Antiphon.GitInProcess;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// The runner's single-branch fetches made by libgit2 (<see cref="InProcessGitReads.TryFetch"/>) against git's own
/// fetch of the same command into a twin clone: the refs each leaves (tracking ref, followed tags, nothing else),
/// FETCH_HEAD's first line, and the objects the fetched tip needs. Over a new branch, a fast-forward, a forced
/// (non-fast-forward) move, an unchanged tip and a tag. Shapes libgit2 cannot prove it fetches the same way are
/// handed back (null). Real temp repositories, git on PATH.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class LibGit2FetchVsGitTests
{
    private static readonly string NullFile = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    /// <summary>The isolated child both sides run as: no system file, the null device for global config.</summary>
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
        public string Root { get; } = Directory.CreateTempSubdirectory("fetch-diff-").FullName;
        public string Origin => Path.Combine(Root, "origin");
        public string Mine => Path.Combine(Root, "mine");
        public string Theirs => Path.Combine(Root, "theirs");
        public void Dispose() { try { ReadOnlyDirectory.Delete(Root); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private static async Task<World> WorldAsync()
    {
        var w = new World();
        Directory.CreateDirectory(w.Origin);
        await GitAsync(w.Origin, "init", "-q", "-b", "master");
        await CommitAsync(w.Origin, "seed");
        await GitAsync(w.Origin, "tag", "-a", "-m", "v1", "v1");
        await GitAsync(w.Root, "clone", "-q", w.Origin, w.Mine);
        await GitAsync(w.Root, "clone", "-q", w.Origin, w.Theirs);
        return w;
    }

    private static async Task CommitAsync(string cwd, string name)
    {
        await File.WriteAllTextAsync(Path.Combine(cwd, name + ".txt"), name + "\n");
        await GitAsync(cwd, "add", "-A");
        await GitAsync(cwd, "commit", "-q", "-m", name);
    }

    private static async Task<string> RefsAsync(string cwd) =>
        await GitAsync(cwd, "for-each-ref", "--format=%(refname) %(objectname)");

    /// <summary>libgit2 fetches into Mine, git into Theirs; refs, FETCH_HEAD's first line and the tip's objects agree.</summary>
    private static async Task FetchBothAsync(World w, params string[] args)
    {
        var shape = string.Join(' ', args);
        var tagsBefore = Tags(await RefsAsync(w.Mine));
        var answered = InProcessGitReads.TryFetch(w.Mine, args, Child(), CancellationToken.None);
        answered.ShouldNotBeNull("must be fetched in process: " + shape + ": " + InProcessGitReads.LastFetchDecline);
        answered.Value.ExitCode.ShouldBe(0, shape);
        answered.Value.Output.ShouldBe("", shape);
        var (exit, _, error) = await RunAsync(w.Theirs, args);
        exit.ShouldBe(0, shape + Environment.NewLine + error);
        var (mineRefs, theirRefs) = (await RefsAsync(w.Mine), await RefsAsync(w.Theirs));
        var why = shape + Environment.NewLine + "libgit2:" + Environment.NewLine + mineRefs + "git:" + Environment.NewLine + theirRefs;
        // Every branch and tracking ref as git leaves them; tags exactly as before (none followed, by design), and
        // each is one git has too.
        NonTags(mineRefs).ShouldBe(NonTags(theirRefs), why);
        Tags(mineRefs).ShouldBe(tagsBefore, why);
        Tags(mineRefs).Except(Tags(theirRefs)).ShouldBeEmpty(why);
        FirstLine(w.Mine).ShouldBe(FirstLine(w.Theirs).Replace(w.Theirs, w.Mine), shape);
        // The tracking ref's reflog says what git's says (storing head, fast-forward, forced-update).
        var spec = args[^1];
        var tracked = "refs/remotes/origin/" + (spec.StartsWith('+') ? spec[(spec.LastIndexOf('/') + 1)..] : spec);
        (await GitAsync(w.Mine, "reflog", "show", "--format=%gs", tracked)).ShouldBe(
            await GitAsync(w.Theirs, "reflog", "show", "--format=%gs", tracked), shape);
        var tip = (await GitAsync(w.Theirs, "rev-parse", "FETCH_HEAD")).Trim();
        (await GitAsync(w.Mine, "rev-parse", "FETCH_HEAD")).Trim().ShouldBe(tip, shape);
        // Every object the fetched refs reach is present (the connectivity check git's own fetch makes).
        (await RunAsync(w.Mine, "fsck", "--connectivity-only", "--no-dangling")).Exit.ShouldBe(0, shape);
    }

    private static string[] Lines(string refs) => refs.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    private static string[] Tags(string refs) => Lines(refs).Where(l => l.StartsWith("refs/tags/", StringComparison.Ordinal)).ToArray();
    private static string[] NonTags(string refs) => Lines(refs).Where(l => !l.StartsWith("refs/tags/", StringComparison.Ordinal)).ToArray();

    private static string FirstLine(string repo) =>
        File.ReadAllText(Path.Combine(repo, ".git", "FETCH_HEAD")).Split('\n')[0];

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Single_branch_fetch_matches_git_over_new_moved_forced_and_unchanged_tips(bool explicitRefspec)
    {
        using var w = await WorldAsync();
        string[] Fetch(string branch) => explicitRefspec
            ? ["fetch", "origin", "+refs/heads/" + branch + ":refs/remotes/origin/" + branch]
            : ["fetch", "origin", branch];

        // A branch the clones have never seen, with a tag on its new history (auto-followed) and one elsewhere (not).
        await GitAsync(w.Origin, "checkout", "-q", "-b", "feat");
        await CommitAsync(w.Origin, "feat-1");
        await GitAsync(w.Origin, "tag", "-a", "-m", "on-feat", "on-feat");
        await GitAsync(w.Origin, "checkout", "-q", "master");
        await CommitAsync(w.Origin, "master-2");
        await GitAsync(w.Origin, "tag", "lightweight-elsewhere");
        await FetchBothAsync(w, Fetch("feat"));

        // Fast-forward.
        await GitAsync(w.Origin, "checkout", "-q", "feat");
        await CommitAsync(w.Origin, "feat-2");
        await FetchBothAsync(w, Fetch("feat"));

        // Forced (non-fast-forward) move.
        await GitAsync(w.Origin, "reset", "-q", "--hard", "HEAD~2");
        await CommitAsync(w.Origin, "feat-rewritten");
        await FetchBothAsync(w, Fetch("feat"));

        // Unchanged tip: FETCH_HEAD still names it.
        await FetchBothAsync(w, Fetch("feat"));

        // The published branch, one the clones already track.
        await FetchBothAsync(w, Fetch("master"));
    }

    /// <summary>
    /// Network remotes (ssh, https, git) are git's: libgit2's network transports cannot be timed out or killed the way
    /// a git child is. A file:// URL is local and fetched in process.
    /// </summary>
    [Test]
    public async Task Network_remotes_are_left_to_git_and_file_urls_are_fetched()
    {
        using var w = await WorldAsync();
        await GitAsync(w.Origin, "checkout", "-q", "-b", "feat");
        await CommitAsync(w.Origin, "feat-1");
        string[] fetch = ["fetch", "origin", "feat"];
        var before = await RefsAsync(w.Mine);
        foreach (var url in new[] { "ssh://git@example.invalid/x.git", "git@example.invalid:x.git", "https://example.invalid/x.git",
                     "git://example.invalid/x.git",
                     // Shares and hosts: a path on another machine can stall where nothing calls back.
                     @"\\example.invalid\share\x.git", "//example.invalid/share/x.git", "file://example.invalid/share/x.git",
                     // A percent escape git and libgit2 could resolve differently.
                     "file:///" + w.Origin.Replace('\\', '/').TrimStart('/') + "%20" })
        {
            using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Set("remote.origin.url", url, LibGit2Sharp.ConfigurationLevel.Local);
            InProcessGitReads.TryFetch(w.Mine, fetch, Child(), CancellationToken.None).ShouldBeNull(url);
            InProcessGitReads.LastFetchDecline.ShouldBe("network remote", url);
        }
        (await RefsAsync(w.Mine)).ShouldBe(before);
        var fileUrl = "file://" + (OperatingSystem.IsWindows() ? "/" : "") + w.Origin.Replace('\\', '/');
        foreach (var clone in new[] { w.Mine, w.Theirs })
            using (var repo = new LibGit2Sharp.Repository(clone)) repo.Config.Set("remote.origin.url", fileUrl, LibGit2Sharp.ConfigurationLevel.Local);
        await FetchBothAsync(w, fetch);
    }

    /// <summary>
    /// git's remote lookup of a bare name tries refs/&lt;name&gt; and refs/tags/&lt;name&gt; before refs/heads/&lt;name&gt;:
    /// a remote with a tag of the branch's name makes git fetch the tag. That fetch is git's, and the FETCH_HEAD
    /// libgit2 wrote is put back as it was.
    /// </summary>
    [Test]
    public async Task A_bare_name_git_would_resolve_to_another_remote_ref_is_left_to_git()
    {
        using var w = await WorldAsync();
        await GitAsync(w.Origin, "checkout", "-q", "-b", "release");
        await CommitAsync(w.Origin, "release-1");
        await GitAsync(w.Origin, "checkout", "-q", "master");
        var fetchHead = Path.Combine(w.Mine, ".git", "FETCH_HEAD");
        InProcessGitReads.TryFetch(w.Mine, ["fetch", "origin", "release"], Child(), CancellationToken.None).ShouldNotBeNull(InProcessGitReads.LastFetchDecline);
        var before = await File.ReadAllTextAsync(fetchHead);
        // The branch moves on and a tag of its name appears.
        await GitAsync(w.Origin, "checkout", "-q", "release");
        await CommitAsync(w.Origin, "release-2");
        await GitAsync(w.Origin, "checkout", "-q", "master");
        await GitAsync(w.Origin, "tag", "release", "master");
        var refsBefore = await RefsAsync(w.Mine);
        InProcessGitReads.TryFetch(w.Mine, ["fetch", "origin", "release"], Child(), CancellationToken.None).ShouldBeNull();
        InProcessGitReads.LastFetchDecline.ShouldBe("another remote ref of that name");
        (await File.ReadAllTextAsync(fetchHead)).ShouldBe(before);
        // No ref moved either: git, resolving the name to the tag, does not touch refs/remotes/origin/release.
        (await RefsAsync(w.Mine)).ShouldBe(refsBefore);
        // git indeed fetches the tag, not the branch.
        await GitAsync(w.Theirs, "fetch", "origin", "release");
        (await GitAsync(w.Theirs, "rev-parse", "FETCH_HEAD")).Trim().ShouldBe((await GitAsync(w.Origin, "rev-parse", "master")).Trim());
        // The explicit form names the branch itself: taken.
        InProcessGitReads.TryFetch(w.Mine, ["fetch", "origin", "+refs/heads/release:refs/remotes/origin/release"], Child(),
            CancellationToken.None).ShouldNotBeNull(InProcessGitReads.LastFetchDecline);
    }

    [Test]
    public async Task A_branch_the_remote_lacks_is_left_to_git()
    {
        using var w = await WorldAsync();
        var before = await RefsAsync(w.Mine);
        InProcessGitReads.TryFetch(w.Mine, ["fetch", "origin", "no-such-branch"], Child(), CancellationToken.None).ShouldBeNull();
        (await RefsAsync(w.Mine)).ShouldBe(before);
        (await RunAsync(w.Mine, "fetch", "origin", "no-such-branch")).Exit.ShouldNotBe(0);
    }

    [Test]
    public async Task Shapes_config_hooks_and_environments_git_would_read_differently_are_left_to_git()
    {
        using var w = await WorldAsync();
        await GitAsync(w.Origin, "checkout", "-q", "-b", "feat");
        await CommitAsync(w.Origin, "feat-1");
        var child = Child();
        string[][] notTaken =
        [
            ["fetch", "origin", "refs/heads/feat:refs/remotes/origin/feat"], // not forced
            ["fetch", "origin", "+refs/heads/feat:refs/remotes/origin/other"],
            ["fetch", "origin", "feat:feat"],
            ["fetch", "origin", "refs/heads/feat"],
            ["fetch", "origin", "HEAD"],
            ["fetch", "origin", "fe*"],
            ["fetch", "--prune", "origin", "feat"],
            ["fetch", "upstream", "feat"],
            ["fetch", "origin", "feat", "master"],
        ];
        foreach (var args in notTaken)
        {
            InProcessGitReads.IsSingleBranchFetch(args).ShouldBeFalse(string.Join(' ', args));
            InProcessGitReads.TryFetch(w.Mine, args, child, CancellationToken.None).ShouldBeNull(string.Join(' ', args));
        }
        InProcessGitReads.IsSingleBranchFetch(["-c", "core.longpaths=true", "fetch", "origin", "feat"]).ShouldBeTrue();

        string[] fetch = ["fetch", "origin", "feat"];
        // An environment the git child would see differently: an ssh command, injected config, a proxy.
        foreach (var (name, value) in new[] { ("GIT_SSH_COMMAND", "ssh -v"), ("GIT_CONFIG_COUNT", "1"), ("HTTPS_PROXY", "http://127.0.0.1:9") })
        {
            var altered = new Dictionary<string, string?>(child) { [name] = value };
            InProcessGitReads.TryFetch(w.Mine, fetch, altered, CancellationToken.None).ShouldBeNull(name);
        }
        void Declined(string why, string reason)
        {
            InProcessGitReads.TryFetch(w.Mine, fetch, child, CancellationToken.None).ShouldBeNull(why);
            InProcessGitReads.LastFetchDecline.ShouldBe(reason, why);
        }
        // Repository config git would act on differently (set through libgit2: no git child per key).
        const string Local = "origin config", Any = "config entry";
        foreach (var (key, value, reason) in new[] { ("url./nowhere/.insteadOf", w.Origin, Local), ("fetch.prune", "true", Any),
                     ("remote.origin.tagOpt", "--no-tags", Local), ("remote.origin.prune", "true", Local),
                     ("http.proxy", "http://127.0.0.1:9", Any),
                     ("remote.origin.promisor", "true", Local), ("core.hooksPath", "hooks2", Any) })
        {
            using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Set(key, value, LibGit2Sharp.ConfigurationLevel.Local);
            Declined(key, reason);
            using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Unset(key, LibGit2Sharp.ConfigurationLevel.Local);
        }
        const string DefaultRefspec = "+refs/heads/*:refs/remotes/origin/*";
        using (var repo = new LibGit2Sharp.Repository(w.Mine)) repo.Config.Add("remote.origin.fetch", "+refs/tags/*:refs/tags/*", LibGit2Sharp.ConfigurationLevel.Local);
        Declined("second fetch refspec", Local);
        // The bare-branch form's tracking-ref update follows the configured refspec: git would refuse a
        // non-fast-forward under an unforced one, and update no tracking ref without one. The explicit form forces it.
        string[] explicitFetch = ["fetch", "origin", "+refs/heads/feat:refs/remotes/origin/feat"];
        foreach (var refspec in new[] { "refs/heads/*:refs/remotes/origin/*", null })
        {
            using (var repo = new LibGit2Sharp.Repository(w.Mine))
            {
                repo.Config.UnsetAll("remote.origin.fetch", LibGit2Sharp.ConfigurationLevel.Local);
                if (refspec is not null) repo.Config.Set("remote.origin.fetch", refspec, LibGit2Sharp.ConfigurationLevel.Local);
            }
            Declined("refspec " + (refspec ?? "none"), "fetch refspec");
            InProcessGitReads.TryFetch(w.Mine, explicitFetch, child, CancellationToken.None).ShouldNotBeNull(InProcessGitReads.LastFetchDecline);
        }
        using (var repo = new LibGit2Sharp.Repository(w.Mine))
        {
            repo.Config.UnsetAll("remote.origin.fetch", LibGit2Sharp.ConfigurationLevel.Local);
            repo.Config.Set("remote.origin.fetch", DefaultRefspec, LibGit2Sharp.ConfigurationLevel.Local);
        }
        // A reference-transaction hook git would run.
        var hook = Path.Combine(w.Mine, ".git", "hooks", "reference-transaction");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\nexit 0\n");
        Declined("hook", "hook, submodule or promisor pack");
        File.Delete(hook);
        // A shallow clone.
        string head;
        using (var repo = new LibGit2Sharp.Repository(w.Mine)) head = repo.Head.Tip.Sha;
        await File.WriteAllTextAsync(Path.Combine(w.Mine, ".git", "shallow"), head + "\n");
        Declined("shallow", "unusual repository");
        File.Delete(Path.Combine(w.Mine, ".git", "shallow"));
        // A child's own global file (the server2 runner names its identity file so), which libgit2 never reads: an
        // identity, a push-only rewrite and an ssh command are inert for a fetch from a local path; a fetch rewrite is not.
        var global = Path.Combine(w.Root, "identity.gitconfig");
        await File.WriteAllTextAsync(global, "[user]\n\tname = t\n\temail = t@example.invalid\n" +
            "[url \"git@example.invalid:x.git\"]\n\tpushInsteadOf = https://example.invalid/x.git\n[core]\n\tsshCommand = ssh -F /etc/x\n");
        var withGlobal = new Dictionary<string, string?>(child) { ["GIT_CONFIG_GLOBAL"] = global };
        InProcessGitReads.TryFetch(w.Mine, fetch, withGlobal, CancellationToken.None).ShouldNotBeNull(InProcessGitReads.LastFetchDecline);
        await File.AppendAllTextAsync(global, "[url \"" + w.Origin.Replace('\\', '/') + "\"]\n\tinsteadOf = elsewhere\n");
        InProcessGitReads.TryFetch(w.Mine, fetch, withGlobal, CancellationToken.None).ShouldBeNull();
        InProcessGitReads.LastFetchDecline.ShouldBe("child config file");
        InProcessGitReads.TryFetch(w.Mine, fetch, new Dictionary<string, string?>(child) { ["GIT_CONFIG_GLOBAL"] = "relative.gitconfig" },
            CancellationToken.None).ShouldBeNull();
        // The remote's upload-pack would hide refs the direct read sees.
        foreach (var key in new[] { "transfer.hideRefs", "uploadpack.hideRefs" })
        {
            using (var origin = new LibGit2Sharp.Repository(w.Origin)) origin.Config.Set(key, "refs/heads/feat", LibGit2Sharp.ConfigurationLevel.Local);
            Declined(key, "remote upload-pack config");
            using (var origin = new LibGit2Sharp.Repository(w.Origin)) origin.Config.Unset(key, LibGit2Sharp.ConfigurationLevel.Local);
        }
        // With all of that undone, it is taken.
        InProcessGitReads.TryFetch(w.Mine, fetch, child, CancellationToken.None).ShouldNotBeNull(InProcessGitReads.LastFetchDecline);
    }

    [Test]
    public async Task A_cancelled_fetch_throws_and_leaves_no_tracking_ref()
    {
        using var w = await WorldAsync();
        await GitAsync(w.Origin, "checkout", "-q", "-b", "feat");
        await CommitAsync(w.Origin, "feat-1");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        Should.Throw<OperationCanceledException>(() =>
            InProcessGitReads.TryFetch(w.Mine, ["fetch", "origin", "feat"], Child(), cancelled.Token));
        (await RefsAsync(w.Mine)).ShouldNotContain("refs/remotes/origin/feat");
    }
}
