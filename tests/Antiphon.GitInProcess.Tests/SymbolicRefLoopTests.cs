extern alias server;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Antiphon.GitInProcess;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// Symbolic refs that point at each other. LibGit2Sharp follows them without a limit, and the stack overflow ends the
/// process, so every read here runs in a child process: this executable again, which answers and exits before the test
/// platform starts. A read that lost its check fails the test with the child's last command, not the test host.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class SymbolicRefLoopTests
{
    private const string ChildVariable = "ANTIPHON_TEST_SYMREF_CHILD";
    private const string Judged = "a symbolic ref git must judge";
    private static readonly string Zero = new('0', 40);

    private sealed record Request(string Directory, string[] Arguments);
    private sealed record Reply(int? ExitCode, string Output);

    [ModuleInitializer]
    internal static void AnswerAsChild()
    {
        if (Environment.GetEnvironmentVariable(ChildVariable) is not { Length: > 0 } file) return;
        // The assembly hook that keeps the machine's own git config out has not run: the child leaves before the platform starts.
        LibGit2ConfigIsolation.IsolateLibGit2Config();
        foreach (var request in JsonSerializer.Deserialize<Request[]>(File.ReadAllText(file))!)
        {
            Console.Out.WriteLine("> " + string.Join(' ', request.Arguments));
            Console.Out.Flush();
            Console.Out.WriteLine("< " + JsonSerializer.Serialize(Answer(request)));
        }
        Console.Out.Flush();
        Environment.Exit(0);
    }

    private static Reply Answer(Request request)
    {
        var (directory, a) = (request.Directory, request.Arguments);
        var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        Reply Write((int ExitCode, string Output)? made, Func<string?>? decline = null) =>
            made is { } done ? new(done.ExitCode, done.Output) : new(null, decline?.Invoke() ?? "");
        switch (a[0])
        {
            case "update-ref" when a[1] == "-d": return Write(InProcessGitReads.TryDeleteRef(directory, a));
            case "update-ref":
                return InProcessGitWrites.TryWrite(directory, a, environment) is { } pinned ? new(pinned.ExitCode, pinned.Output) : new(null, "");
            case "fetch": return Write(InProcessGitReads.TryFetch(directory, a, environment, CancellationToken.None), () => InProcessGitReads.LastFetchDecline);
            case "push": return Write(InProcessGitReads.TryPush(directory, a, environment, CancellationToken.None), () => InProcessGitReads.LastFetchDecline);
            case "worktree" when a[1] == "add":
                return Write(InProcessGitReads.TryAddWorktree(directory, a, environment, CancellationToken.None), () => InProcessGitReads.LastFetchDecline);
            case "identity":
                try { return new(0, WorkTreeIdentity.Read(directory).Commit); }
                catch (Exception ex) when (ex is WorkTreeIdentityDeclinedException or WorkTreeIdentityException) { return new(null, ex.GetType().Name + " " + ex.Message); }
            case "containment": return new(null, InProcessGitInspection.Containment(directory, a[1], a[2])?.ToString() ?? "");
            case "status":
                return InProcessGitStatus.TryAnswer(directory, a, environment) is { } status ? new(status.ExitCode, status.Output) : new(null, "");
            default: return InProcessGitReads.TryAnswer(directory, a) is { } read ? new(read.ExitCode, read.Output) : new(null, "");
        }
    }

    private static async Task<Reply[]> InChildAsync(string root, params Request[] requests)
    {
        var file = Path.Combine(root, "requests-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(requests));
        // The test executable; run as `dotnet <dll>` where it was started so.
        var host = Environment.ProcessPath!;
        var start = new ProcessStartInfo(host) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(SymbolicRefLoopTests).Assembly.Location);
        start.Environment[ChildVariable] = file;
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        // A crash is an expected way for this to fail: no dump of it.
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        using var child = Process.Start(start)!;
        var error = child.StandardError.ReadToEndAsync();
        var lines = (await child.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
        await child.WaitForExitAsync();
        child.ExitCode.ShouldBe(0, "the child ended in: " + lines.LastOrDefault(l => l.StartsWith("> ", StringComparison.Ordinal))
            + Environment.NewLine + new string((await error).Take(400).ToArray()));
        var replies = lines.Where(l => l.StartsWith("< ", StringComparison.Ordinal)).Select(l => JsonSerializer.Deserialize<Reply>(l[2..])!).ToArray();
        replies.Length.ShouldBe(requests.Length);
        return replies;
    }

    private static async Task<(int Exit, string Output)> GitAsync(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        await error;
        return (p.ExitCode, output);
    }

    private static void Point(string gitDirectory, string name, string target)
    {
        var path = Path.Combine(gitDirectory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "ref: " + target + "\n");
    }

    /// <summary>Each read of <paramref name="cwd"/> in the child: git's own answer, or left to git.</summary>
    private static async Task<Reply[]> SameAsGitOrLeftToGitAsync(string root, string cwd, params string[][] reads)
    {
        var replies = await InChildAsync(root, reads.Select(r => new Request(cwd, r)).ToArray());
        foreach (var (read, reply) in reads.Zip(replies))
            if (reply.ExitCode is { } exit)
                (exit, reply.Output).ShouldBe(await GitAsync(cwd, read), string.Join(' ', read));
        return replies;
    }

    private static string[][] Reads(string name, string sha) =>
    [
        ["rev-parse", "--verify", name + "^{commit}"], ["rev-parse", "--verify", "--quiet", name + "^{commit}"], ["rev-parse", name + "^{commit}"],
        ["rev-parse", name], ["rev-parse", "--verify", name], ["rev-parse", "--verify", "--quiet", name],
        ["show-ref", "--verify", "--quiet", name], ["show-ref", "--verify", "--hash", name], ["show-ref", "--verify", name], ["show-ref", "--exists", name],
        ["symbolic-ref", "-q", name], ["reflog", "show", "--format=%H", name], ["rev-list", "--count", sha + ".." + name],
        ["for-each-ref", "--format=%(refname) %(objectname)", name], ["for-each-ref", "--format=%(refname) %(objectname) %(symref)", name],
        ["for-each-ref", "--format=%(objectname) %(refname)", "--merged=" + sha, name],
        ["for-each-ref", "--count=1", "--contains", sha, "--format=%(refname)", name],
        // Last: not of this ref, but of everything under origin.
        ["rev-list", "--max-count=1", sha, "--not", "--remotes=origin"],
    ];

    private static string[][] WholeRepositoryReads(string sha, string remote) =>
    [
        ["rev-parse", "HEAD"], ["rev-parse", "--verify", "--quiet", "HEAD"], ["rev-parse", "--verify", "HEAD^{commit}"], ["rev-parse", "FETCH_HEAD"],
        ["symbolic-ref", "-q", "HEAD"], ["symbolic-ref", "-q", "--short", "HEAD"], ["reflog", "show", "--format=%H", "HEAD"],
        ["rev-list", "--count", sha + "..HEAD"], ["diff-index", "--cached", "--name-only", "-z", "--no-ext-diff", "--no-textconv", "HEAD", "--"],
        ["worktree", "list", "--porcelain", "-z"], ["merge-base", "--is-ancestor", sha, sha], ["cat-file", "-e", sha], ["rev-parse", "loop-a^{commit}"],
        ["for-each-ref", "--format=%(refname) %(objectname)"], ["for-each-ref", "--format=%(refname) %(objectname)", "refs/heads/"],
        ["ls-remote", "--refs", remote, "loop-a"], ["ls-remote", "--refs", remote, "refs/heads/master"],
        ["status", "--porcelain", "--untracked-files=no"],
    ];

    [Test]
    [Timeout(120_000)]
    public async Task A_symbolic_ref_loop_is_left_to_git_by_every_read(CancellationToken cancellationToken)
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var git = Path.Combine(fixture.Repository, ".git");
        await File.WriteAllTextAsync(Path.Combine(git, "FETCH_HEAD"), fixture.SeedSha + "\t\tbranch 'x' of y\n", cancellationToken);
        foreach (var directory in new[] { git, fixture.Remote })
        {
            Point(directory, "refs/heads/loop-a", "refs/heads/loop-b");
            Point(directory, "refs/heads/loop-b", "refs/heads/loop-a");
            Point(directory, "refs/heads/self", "refs/heads/self");
            Point(directory, "refs/remotes/origin/loop-a", "refs/heads/loop-a");
        }
        string[] names = ["refs/heads/loop-a", "refs/heads/self", "refs/remotes/origin/loop-a"];
        var whole = WholeRepositoryReads(fixture.SeedSha, fixture.Remote);
        foreach (var cwd in new[] { fixture.Repository, fixture.Source })
        {
            foreach (var reply in await SameAsGitOrLeftToGitAsync(fixture.Root, cwd, names.SelectMany(n => Reads(n, fixture.SeedSha)).ToArray()))
                reply.ExitCode.ShouldBeNull("a loop is git's");
            await SameAsGitOrLeftToGitAsync(fixture.Root, cwd, whole);
            // A loop elsewhere takes no answer away.
            var beside = await SameAsGitOrLeftToGitAsync(fixture.Root, cwd,
                ["for-each-ref", "--format=%(refname) %(objectname)", fixture.TargetRef], ["rev-parse", "HEAD"], ["show-ref", "--verify", "--hash", fixture.TargetRef]);
            beside.ShouldAllBe(r => r.ExitCode == 0);
        }

        // The names git also reads HEAD, FETCH_HEAD and an object id as.
        foreach (var name in new[] { "refs/heads/HEAD", "refs/tags/FETCH_HEAD", "refs/heads/" + fixture.SeedSha }) Point(git, name, name);
        await SameAsGitOrLeftToGitAsync(fixture.Root, fixture.Repository, whole);
        foreach (var name in new[] { "refs/heads/HEAD", "refs/tags/FETCH_HEAD", "refs/heads/" + fixture.SeedSha }) File.Delete(Path.Combine(git, name));

        // HEAD itself.
        Point(git, "HEAD", "refs/heads/loop-a");
        await SameAsGitOrLeftToGitAsync(fixture.Root, fixture.Repository, whole);
        var identity = await InChildAsync(fixture.Root, new Request(fixture.Repository, ["identity"]),
            new Request(fixture.Repository, ["containment", "HEAD", "refs/heads/loop-a"]));
        identity[0].Output.ShouldStartWith(nameof(WorkTreeIdentityDeclinedException));
        identity[1].Output.ShouldBeEmpty();
    }

    [Test]
    [Timeout(120_000)]
    public async Task A_symbolic_ref_loop_is_left_to_git_by_every_write(CancellationToken cancellationToken)
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var git = Path.Combine(fixture.Repository, ".git");
        var pin = $"refs/antiphon/land/{Guid.NewGuid():N}/{Guid.NewGuid():N}/source";
        foreach (var name in new[] { "refs/heads/loop", "refs/remotes/origin/loop", "refs/remotes/origin/sent", pin }) Point(git, name, name);
        await fixture.RequiredAsync(fixture.Repository, "update-ref", "refs/heads/sent", fixture.SeedSha);
        foreach (var name in new[] { "refs/heads/looped", "refs/heads/there" }) Point(fixture.Remote, name, name);
        await fixture.RequiredAsync(fixture.Repository, "update-ref", "refs/heads/there", fixture.SeedSha);
        // Its receive-pack setting would decline the push before the remote's refs are read.
        await fixture.RequiredAsync(fixture.Remote, "config", "--unset", "receive.autogc");
        string[][] writes =
        [
            ["fetch", "origin", "loop"], ["fetch", "origin", "looped"], ["push", "origin", "refs/heads/sent:refs/heads/sent"],
            ["push", "origin", "refs/heads/loop:refs/heads/loop"], ["push", "origin", "refs/heads/there:refs/heads/there"],
            ["worktree", "add", "-B", "loop", Path.Combine(fixture.Root, "trees", "new"), fixture.SeedSha],
            ["update-ref", "-d", "refs/heads/loop"], ["update-ref", pin, fixture.SeedSha, Zero],
        ];
        var replies = await InChildAsync(fixture.Root, writes.Select(w => new Request(fixture.Repository, w)).ToArray());
        foreach (var (write, reply) in writes.Zip(replies))
        {
            reply.ExitCode.ShouldBeNull(string.Join(' ', write));
            // Declined for the loop, not for something met before it.
            if (write[0] != "update-ref") reply.Output.ShouldContain(Judged, Case.Sensitive, string.Join(' ', write));
        }
        Directory.Exists(Path.Combine(fixture.Root, "trees", "new")).ShouldBeFalse();
        foreach (var name in new[] { "refs/heads/loop", "refs/remotes/origin/loop", "refs/remotes/origin/sent", pin })
            (await File.ReadAllTextAsync(Path.Combine(git, name), cancellationToken)).ShouldBe("ref: " + name + "\n");
    }

    // git follows four symbolic refs and calls a ref behind a fifth broken.
    [Test]
    [Timeout(120_000)]
    public async Task A_chain_is_followed_as_far_as_git_follows_it(CancellationToken cancellationToken)
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var git = Path.Combine(fixture.Repository, ".git");
        Point(git, "refs/heads/chain-1", fixture.TargetRef);
        for (var i = 2; i <= 6; i++) Point(git, "refs/heads/chain-" + i, "refs/heads/chain-" + (i - 1));
        for (var i = 1; i <= 6; i++)
        {
            var name = "refs/heads/chain-" + i;
            (await GitAsync(fixture.Repository, "rev-parse", "--verify", "--quiet", name + "^{commit}")).Exit.ShouldBe(i <= 4 ? 0 : 1, name);
            var replies = await SameAsGitOrLeftToGitAsync(fixture.Root, fixture.Repository, Reads(name, fixture.SeedSha));
            if (i <= 4) replies[0].ShouldBe(new Reply(0, fixture.SeedSha + "\n"), name);
            else replies.SkipLast(1).ShouldAllBe(r => r.ExitCode == null, name);
        }
        // HEAD counts as one of them.
        string[][] head = [["rev-parse", "HEAD"], ["rev-parse", "--verify", "HEAD^{commit}"], ["rev-parse", "--verify", "--quiet", "HEAD"],
            ["rev-list", "--count", fixture.SeedSha + "..HEAD"]];
        for (var i = 1; i <= 5; i++)
        {
            Point(git, "HEAD", "refs/heads/chain-" + i);
            var replies = await SameAsGitOrLeftToGitAsync(fixture.Root, fixture.Repository, head);
            replies.ShouldAllBe(r => r.ExitCode == (i <= 3 ? 0 : null), "HEAD to chain-" + i);
        }
        Point(git, "HEAD", fixture.TargetRef);
        // Names that are not refs are never opened as files.
        foreach (var target in new[] { "../../../outside", "/etc/hosts", "//host/share/x", "refs/heads/a b", "" })
        {
            Point(git, "refs/heads/odd", target);
            await SameAsGitOrLeftToGitAsync(fixture.Root, fixture.Repository, Reads("refs/heads/odd", fixture.SeedSha));
        }
    }

    // A loose ref that may not be read has a newer value than the packed one, or may be a loop: never the packed value.
    [Test]
    [Timeout(120_000)]
    public async Task A_loose_ref_that_cannot_be_read_is_left_to_git(CancellationToken cancellationToken)
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var folder = Path.Combine(fixture.Repository, ".git", "refs", "heads", "shut");
        string[] names = ["refs/heads/shut/moved", "refs/heads/shut/loop"];
        foreach (var name in names) await fixture.RequiredAsync(fixture.Repository, "update-ref", name, fixture.SeedSha);
        await fixture.RequiredAsync(fixture.Repository, "pack-refs", "--all", "--prune");
        await fixture.RequiredAsync(fixture.Source, "commit", "--allow-empty", "-m", "ahead");
        var ahead = (await GitAsync(fixture.Source, "rev-parse", "HEAD")).Output.Trim();
        await fixture.RequiredAsync(fixture.Repository, "update-ref", names[0], ahead);
        Point(Path.Combine(fixture.Repository, ".git"), names[1], names[1]);
        // The reads of the name itself (the last one is of origin's refs).
        var requests = names.SelectMany(n => Reads(n, fixture.SeedSha).SkipLast(1)).Select(r => new Request(fixture.Repository, r)).ToArray();
        if (OperatingSystem.IsWindows())
        {
            await using var moved = new FileStream(Path.Combine(folder, "moved"), FileMode.Open, FileAccess.Read, FileShare.None);
            await using var loop = new FileStream(Path.Combine(folder, "loop"), FileMode.Open, FileAccess.Read, FileShare.None);
            (await InChildAsync(fixture.Root, requests)).ShouldAllBe(r => r.ExitCode == null);
            return;
        }
        if (Environment.UserName == "root") return;
        var mode = File.GetUnixFileMode(folder);
        try
        {
            // The files (File.Exists: yes), then their folder (no).
            foreach (var name in new[] { "moved", "loop" }) File.SetUnixFileMode(Path.Combine(folder, name), UnixFileMode.None);
            (await InChildAsync(fixture.Root, requests)).ShouldAllBe(r => r.ExitCode == null);
            File.SetUnixFileMode(folder, UnixFileMode.None);
            File.Exists(Path.Combine(folder, "moved")).ShouldBeFalse();
            (await InChildAsync(fixture.Root, requests)).ShouldAllBe(r => r.ExitCode == null);
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
    }

    /// <summary>LibGit2Sharp's own by-name and whole-repository ref reads have no limit: <c>Ref</c> and <c>HeadOf</c> are the
    /// only ways to them.</summary>
    [Test]
    public void Refs_are_read_only_through_the_checked_reads()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Antiphon.sln"))) root = Path.GetDirectoryName(root)!;
        var unchecked_ = new System.Text.RegularExpressions.Regex(
            @"\.Refs\s*(\[|\)|\.(Head|Any|Where|Select|First|Count|ToList|ToArray|FromGlob|Remove\("")\b)|\b(repo|repository|remote|worktree|again)\.(Head|Branches|Tags)\b");
        var found = Directory.EnumerateFiles(Path.Combine(root, "src", "Antiphon.GitInProcess"), "*.cs")
            .Append(Path.Combine(root, "server", "Infrastructure", "Git", "InProcessGitWrites.cs"))
            .SelectMany(f => File.ReadLines(f).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal) && unchecked_.IsMatch(l))
                .Select(l => Path.GetFileName(f) + ": " + l.Trim())).ToArray();
        found.Length.ShouldBe(2, string.Join(Environment.NewLine, found));
        found.ShouldAllBe(l => l.StartsWith("InProcessGitReads.SymbolicRefs.cs: "));
    }
}
