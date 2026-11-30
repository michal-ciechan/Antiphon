using System.Diagnostics;
using System.Reflection;
using Antiphon.SessionRunner;
using Antiphon.Tests.TestHelpers;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.SessionRunner.Tests;

internal sealed class CompletedCardRunnerFixture : IAsyncDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "c1032-fence-" + Guid.NewGuid().ToString("N"));
    public string Checkout => Path.Combine(Root, "work", "worktrees", "task-deadbeef");
    public string State => Path.Combine(Root, "state", "retirements");
    public string Repository => Path.Combine(Root, "repository");
    public string Origin => Path.Combine(Root, "origin");
    public string RunnerId { get; }
    public string StoreId { get; } = Guid.NewGuid().ToString("D");
    public SessionRunnerSettings Settings { get; }
    public SessionRunnerRuntime Runtime { get; private set; }
    public dynamic Gate { get; private set; } = null!;
    public int Effects { get; private set; }
    public Func<Task>? EffectBarrier { get; set; }
    public string Sha { get; }
    public CompletedCardWorkspaceBinding Binding { get; }
    public PhoneHomeWorkspaceMirrorRequest MirrorRequest { get; }
    public int GitStarts { get; private set; }
    public Action<ProcessStartInfo>? BeforeGitStart { get; set; }
    private readonly List<SessionRunnerRuntime> _runtimes = [];
    private readonly List<Process> _children = [];

    public CompletedCardRunnerFixture(string runnerId = "fixture-runner")
    {
        RunnerId = runnerId;
        // The origin and its clone are built with git once per test process, then cloned with file copies
        // (ANTIPHON_TEST_GIT_TEMPLATE=off builds each with git again). The mirror below is the code under test.
        if (GitTreeTemplate.Enabled)
        {
            var template = GitTreeTemplate.BuildOnceAsync("c1032-fence-repositories", [],
                (built, _) => Task.FromResult(new Dictionary<string, string> { ["sha"] = BuildRepositories(built) }))
                .GetAwaiter().GetResult();
            template.CloneTo(Root);
            Sha = template.Values["sha"];
        }
        else
        {
            Sha = BuildRepositories(Root);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Checkout)!);
        Directory.CreateDirectory(Path.Combine(Root, "outside"));
        Directory.CreateDirectory(Path.Combine(Root, "reports"));
        File.WriteAllText(Path.Combine(Root, "outside", "sentinel"), "preserve");
        MirrorRequest = new("feat/card-task-deadbeef", Sha, "task-deadbeef", Binding:
            new(Guid.Parse("deadbeef-0000-4000-8000-000000000001"), 1, Guid.NewGuid(), runnerId, StoreId));
        var creator = Workspace(gated: false);
        var mirror = creator.MirrorAsync(MirrorRequest, CancellationToken.None).GetAwaiter().GetResult();
        Binding = mirror.Binding!;
        creator.OpenBindingStore().Read(Binding.PreparationId).Kind.ShouldBe(BindingReadKind.Complete);
        Settings = new() { SessionLogPath = Path.Combine(Root, "logs") };
        Runtime = NewRuntime();
    }

    private static string BuildRepositories(string root)
    {
        var origin = Path.Combine(root, "origin");
        Directory.CreateDirectory(origin);
        Git(origin, "init", "--initial-branch=main");
        Git(origin, "config", "user.name", "c1032");
        Git(origin, "config", "user.email", "c1032@localhost");
        File.WriteAllText(Path.Combine(origin, "source"), "source");
        Git(origin, "add", "source");
        Git(origin, "commit", "-m", "fixture");
        var sha = Git(origin, "rev-parse", "HEAD").Trim();
        Git(origin, "branch", "feat/card-task-deadbeef");
        Git(root, "clone", origin, Path.Combine(root, "repository"));
        return sha;
    }

    internal static void OverwriteGitFile(string path, byte[] bytes)
    {
        // Git marks its Windows worktree gitfile Hidden. Open the existing file without
        // FileMode.Create, which Windows refuses for that attribute. Preserve the attribute.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.SetLength(0);
        stream.Write(bytes);
    }

    // Reflection lets the committed tests execute on the pre-slice assembly: absence of the
    // concrete production fence is an assertion failure, rather than a compilation failure.
    public void InstallGate(bool restart = false)
    {
        var assembly = typeof(SessionRunnerRuntime).Assembly;
        var journalType = assembly.GetType("Antiphon.SessionRunner.RunnerWorkspaceRemovalJournal");
        journalType.ShouldNotBeNull("S3 requires a durable runner retirement journal");
        var gateType = assembly.GetType("Antiphon.SessionRunner.RunnerWorkspaceUseGate");
        gateType.ShouldNotBeNull("S3 requires shared workspace admission");
        var journal = Activator.CreateInstance(journalType!, State, StoreId)!;
        Gate = Activator.CreateInstance(gateType!, journal)!;
        if (restart) Runtime = NewRuntime();
        Bind(Runtime);
    }

    public void Bind(object service) => service.GetType().GetProperty("WorkspaceUseGate",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
        .SetValue(service, (object)Gate);

    public SessionRunnerRuntime NewRuntime(HerdrClient? herdr = null)
    {
        var runtime = new SessionRunnerRuntime(Options.Create(Settings), NullLogger<SessionRunnerRuntime>.Instance, herdr);
        runtime.CreationEffectForTest = async (_, _) =>
        {
            Effects++;
            if (EffectBarrier is { } barrier) await barrier();
            throw new FenceEffectException();
        };
        _runtimes.Add(runtime);
        return runtime;
    }

    public RunnerLaunchRequest Launch(Guid id, string? path = null) => new(id,
        HerdrTestProcess.ShellPath, HerdrTestProcess.InteractiveArgs, new Dictionary<string, string>(),
        path ?? Checkout, 80, 24);

    public CompletedCardWorkspaceCommand Command() => new(1, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), "CardDone",
        Binding,
        new(Sha, "fixture", "refs/heads/main", Sha, "Contained", "fixture-proof", Sha, null),
        "report", "artifacts", "policy", [], []);

    public Task<bool> Retire(CompletedCardWorkspaceCommand? command = null, Func<Task>? effect = null) =>
        (Task<bool>)Gate.TryRetireAsync(command ?? Command(), effect ?? (() => Task.CompletedTask), CancellationToken.None);

    public Process Child()
    {
        var child = HerdrTestProcess.StartDummy();
        _children.Add(child);
        return child;
    }

    public void SeedManifest(Process child, Guid id) => new Antiphon.PtyHost.Protocol.PtyHostManifest
    {
        SessionId = id, HostPid = child.Id, HostStartTimeUtc = child.StartTime.ToUniversalTime(),
        CreatedAtUtc = DateTime.UtcNow, Cwd = Checkout, PipeName = "c1032-no-host-pipe",
    }.SaveAtomic(Antiphon.PtyHost.Protocol.PtyHostManifest.PathFor(Settings.PtyHostManifestDir, id));

    public HerdrPaneSidecar SeedSidecar(Process child, Guid id, string pane = "fixture:p1")
    {
        var sidecar = new HerdrPaneSidecar
        {
            SessionId = id, WorkspaceKey = "fixture", WorkspaceId = "fixture", TabId = "fixture:t1",
            PaneId = pane, ChildPid = child.Id, ChildStartedAtUtc = child.StartTime.ToUniversalTime(),
            LaunchedAtUtc = child.StartTime.ToUniversalTime(), Cwd = Checkout, Origin = HerdrPaneOrigins.Attached,
        };
        sidecar.SaveAtomic(HerdrPaneSidecar.PathFor(Settings.SessionLogPath, id));
        return sidecar;
    }

    public RunnerWorkspaceService Workspace(bool gated = true, string publishedBranch = "master")
    {
        var config = Path.Combine(Root, "empty.gitconfig");
        File.WriteAllText(config, "");
        var service = new RunnerWorkspaceService(Repository, Path.Combine(Root, "work"), Origin,
            new Starter(this, config).Start, publishedBranch: publishedBranch);
        service.BindRecipient(RunnerId, Guid.Parse(StoreId));
        if (gated) Bind(service);
        return service;
    }


    /// <summary>A git start's program, directory, argv and environment: what a test hook could rewrite.</summary>
    /// <remarks>Here, not in HookedGitStarter, because Antiphon.Tests compiles this file without that one.</remarks>
    internal static string Shape(ProcessStartInfo psi) => psi.FileName + "\0" + psi.UseShellExecute + "\0" + psi.WorkingDirectory
        + "\0" + string.Join('\0', psi.ArgumentList)
        + "\0\0" + string.Join('\0', psi.Environment.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Key + "=" + e.Value));

    // GitStarts counts every git command the service issues, whether a child or libgit2 answered it. BeforeGitStart
    // sees every command once, before it is answered either way: a read it leaves alone may still be answered in
    // process (one it redirects, such as GIT_REPLACE_REF_BASE, is git's), and what it throws is thrown where a git
    // start would have thrown it.
    private sealed class Starter(CompletedCardRunnerFixture fixture, string emptyConfig) : RunnerWorkspaceService.IInProcessGitStarter
    {
        private sealed class Hooked { public System.Runtime.ExceptionServices.ExceptionDispatchInfo? Error; }
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProcessStartInfo, Hooked> _hooked = new();

        private void Isolate(ProcessStartInfo psi)
        {
            psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            // An inspection child already names the null device (an empty file is the same config); any other value,
            // such as a runner container's exported identity file, is replaced.
            if (!psi.Environment.TryGetValue("GIT_CONFIG_GLOBAL", out var global) || global is not ("NUL" or "/dev/null"))
                psi.Environment["GIT_CONFIG_GLOBAL"] = emptyConfig;
        }

        public bool MayAnswerInProcess(ProcessStartInfo psi)
        {
            if (fixture.BeforeGitStart is { } hook)
            {
                var hooked = new Hooked();
                _hooked.AddOrUpdate(psi, hooked);
                fixture.GitStarts++;
                var before = Shape(psi);
                try { hook(psi); }
                catch (Exception ex)
                {
                    hooked.Error = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                    return false;
                }
                // A hook that rewrote the command or its environment: git runs what it made.
                if (Shape(psi) != before) return false;
            }
            Isolate(psi);
            return true;
        }

        public void AnsweredInProcess(ProcessStartInfo psi)
        {
            if (!_hooked.TryGetValue(psi, out _)) fixture.GitStarts++;
        }

        public Process? Start(ProcessStartInfo psi)
        {
            if (_hooked.TryGetValue(psi, out var hooked))
                hooked.Error?.Throw();
            else
            {
                fixture.GitStarts++;
                fixture.BeforeGitStart?.Invoke(psi);
            }
            Isolate(psi);
            return Process.Start(psi);
        }
    }

    /// <summary>
    /// What <c>git config user.name/user.email</c> run in <paramref name="checkout"/> writes (the repository's shared
    /// config, which a linked worktree reads), through LibGit2Sharp: no git process.
    /// </summary>
    public static void SetIdentity(string checkout, bool email = true)
    {
        // libgit2's local level for a linked worktree is not the shared config git reads: open the common directory.
        string common;
        using (var worktree = new LibGit2Sharp.Repository(checkout))
        {
            var gitDir = worktree.Info.Path;
            var commonFile = Path.Combine(gitDir, "commondir");
            common = File.Exists(commonFile) ? Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(commonFile).Trim())) : gitDir;
        }
        using var repo = new LibGit2Sharp.Repository(common);
        repo.Config.Set("user.name", "c1032", LibGit2Sharp.ConfigurationLevel.Local);
        if (email)
            repo.Config.Set("user.email", "c1032@localhost", LibGit2Sharp.ConfigurationLevel.Local);
    }

    /// <summary>What <c>git rev-parse HEAD</c> in <paramref name="checkout"/> prints (trimmed), read with LibGit2Sharp.</summary>
    public static string Head(string checkout)
    {
        using var repo = new LibGit2Sharp.Repository(checkout);
        return repo.Head.Tip.Sha;
    }
    public static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false };
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException(error);
        return output;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var runtime in _runtimes) await runtime.DisposeAsync();
        foreach (var child in _children)
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            child.Dispose();
        }
        ReadOnlyDirectory.Delete(Root);
    }
}

internal sealed class FenceEffectException : Exception;
