using System.Diagnostics;
using System.Security.Cryptography;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-0824 S1. A scratch origin, runner clone and allowed root for the workspace slot pool.
/// Copied from <c>RunnerWorkspaceBindingTests.Scratch</c> (private there). Origin has <c>main</c>
/// (the published branch) and three task branches; C deletes project Q (stale-output residue).
/// </summary>
internal sealed class C0824SlotScratch : IDisposable
{
    public const string BranchA = "feat/card-task-aaaaaaaa";
    public const string BranchB = "feat/card-task-bbbbbbbb";
    public const string BranchC = "feat/card-task-cccccccc";
    public static readonly Guid TaskA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    public static readonly Guid TaskB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    public static readonly Guid TaskC = Guid.Parse("cccccccc-0000-4000-8000-000000000003");
    public static readonly DateTimeOffset T0 = new(2026, 11, 2, 10, 0, 0, TimeSpan.Zero);
    public static readonly DateTime OldMtime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string Ignore = """
        bin/
        obj/
        node_modules/
        client/dist/
        .antiphon/
        bin-*/
        .playwright/
        TestResults/
        *.log
        *.trx
        nested/
        scratch-ro/
        """;

    private readonly string _owned;

    private C0824SlotScratch(string root, string owned)
    {
        _owned = owned;
        Root = root;
        Origin = Path.Combine(root, "origin");
        Clone = Path.Combine(root, "repo");
        Work = Path.Combine(root, "work").Replace('\\', '/');
    }

    public string Root { get; }
    public string Origin { get; }
    public string Clone { get; }
    public string Work { get; }
    public string Worktrees => Work + "/worktrees";
    public string Base { get; private set; } = "";
    public string ShaA { get; private set; } = "";
    public string ShaB { get; private set; } = "";
    public string ShaC { get; private set; } = "";
    public FakeTimeProvider Clock { get; } = new(T0);
    public List<string[]> Argv { get; } = [];
    public string? GitTrace { get; set; }
    public List<GitFault> Faults { get; } = [];
    public FakeDisk Disk { get; } = new();
    public FakeProcesses Processes { get; } = new();
    public FakeFileSystem FileSystem { get; } = new();

    /// <param name="parentSegment">CARD-2420: put the whole scratch, and so every slot root, under a directory with
    /// this exact name, such as <c>bin</c>. Dispose removes that directory too.</param>
    public static C0824SlotScratch Create(string? parentSegment = null)
    {
        var owned = Path.Combine(Path.GetTempPath(), "c0824-ws-" + Guid.NewGuid().ToString("N"));
        var scratch = new C0824SlotScratch(parentSegment is null ? owned : Path.Combine(owned, parentSegment, "scratch"), owned);
        scratch.Build();
        return scratch;
    }

    /// <summary>
    /// The origin and clone are the same for every test, so they are built with git once per test process and
    /// cloned with <see cref="GitTreeTemplate"/> (file copies, no git processes).
    /// <c>ANTIPHON_TEST_GIT_TEMPLATE=off</c> builds each one with git again.
    /// </summary>
    private void Build()
    {
        Directory.CreateDirectory(Work);
        IReadOnlyDictionary<string, string> values;
        if (GitTreeTemplate.Enabled)
        {
            var template = GitTreeTemplate.BuildOnceAsync("c0824-slot-scratch", [],
                (root, _) => Task.FromResult(BuildRepositories(root))).GetAwaiter().GetResult();
            template.CloneTo(Root);
            values = template.Values;
        }
        else
        {
            values = BuildRepositories(Root);
        }

        Base = values["base"];
        ShaA = values["a"];
        ShaB = values["b"];
        ShaC = values["c"];
    }

    private static Dictionary<string, string> BuildRepositories(string root)
    {
        var origin = Path.Combine(root, "origin");
        var clone = Path.Combine(root, "repo");
        // Through LibGit2Sharp (ScratchGit): no git process. The runner's own git is the code under test.
        Directory.CreateDirectory(origin);
        ScratchGit.InitOnMain(origin, "c0824");
        File.WriteAllText(Path.Combine(origin, "README.md"), "c0824");
        File.WriteAllText(Path.Combine(origin, ".gitignore"), Ignore.Replace("\r\n", "\n") + "\n");
        Directory.CreateDirectory(Path.Combine(origin, "src", "P"));
        Directory.CreateDirectory(Path.Combine(origin, "src", "Q"));
        File.WriteAllText(Path.Combine(origin, "src", "P", "P.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(origin, "src", "Q", "Q.csproj"), "<Project />");
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["base"] = ScratchGit.CommitPath(origin, "*", "base", "c0824") };
        values["a"] = Branch(origin, BranchA, "a.txt", "task a");
        values["b"] = Branch(origin, BranchB, "b.txt", "task b");
        ScratchGit.CreateBranch(origin, BranchC, values["base"]);
        ScratchGit.CheckoutBranch(origin, BranchC);
        values["c"] = ScratchGit.RemovePathAndCommit(origin, "src/Q/Q.csproj", "delete project Q", "c0824");
        ScratchGit.CheckoutBranch(origin, "main");
        ScratchGit.CloneWithIdentity(origin, clone, "c0824");
        return values;
    }

    private static string Branch(string origin, string branch, string file, string text)
    {
        ScratchGit.CreateBranch(origin, branch, ScratchGit.RefSha(origin, "refs/heads/main"));
        ScratchGit.CheckoutBranch(origin, branch);
        File.WriteAllText(Path.Combine(origin, file), text);
        var sha = ScratchGit.CommitPath(origin, file, branch, "c0824");
        ScratchGit.CheckoutBranch(origin, "main");
        return sha;
    }

    public static PhoneHomeWorkspaceSlotSettings Settings(Action<PhoneHomeWorkspaceSlotSettings>? edit = null)
    {
        var settings = new PhoneHomeWorkspaceSlotSettings { Enabled = true, Headroom = 2, MaxOverflowSlots = 2 };
        edit?.Invoke(settings);
        return settings;
    }

    public RunnerWorkspaceService Service()
    {
        var emptyConfig = Path.Combine(Root, "empty.gitconfig");
        if (!File.Exists(emptyConfig))
            File.WriteAllText(emptyConfig, "");
        var service = new RunnerWorkspaceService(Clone, Work, Origin, new Starter(this, emptyConfig).Start,
            publishedBranch: "main");
        service.BindRecipient("runner-a", Guid.Parse("11111111-1111-1111-1111-111111111111"));
        return service;
    }

    /// <summary>
    /// The service's git starter: every command is recorded in <see cref="Argv"/> and may meet a scripted
    /// <see cref="Faults"/> entry. A read with no fault waiting for it may be answered in process, as in production,
    /// and is still recorded.
    /// </summary>
    private sealed class Starter(C0824SlotScratch scratch, string emptyConfig) : RunnerWorkspaceService.IInProcessGitStarter
    {
        private void Isolate(ProcessStartInfo psi)
        {
            psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            psi.Environment["GIT_CONFIG_GLOBAL"] = emptyConfig;
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        }

        private void Record(ProcessStartInfo psi)
        {
            lock (scratch.Argv)
                scratch.Argv.Add([psi.WorkingDirectory.Replace('\\', '/'), .. psi.ArgumentList]);
        }

        public bool MayAnswerInProcess(ProcessStartInfo psi)
        {
            var args = psi.ArgumentList.ToArray();
            lock (scratch.Faults)
                if (scratch.Faults.Any(item => item.Remaining > 0 && item.Match(psi.WorkingDirectory.Replace('\\', '/'), args)))
                    return false;
            Isolate(psi);
            return true;
        }

        public void AnsweredInProcess(ProcessStartInfo psi) => Record(psi);

        public Process? Start(ProcessStartInfo psi)
        {
            Isolate(psi);
            if (scratch.GitTrace is { } trace)
                psi.Environment["GIT_TRACE2_EVENT"] = trace;
            var args = psi.ArgumentList.ToArray();
            Record(psi);
            GitFault? fault;
            lock (scratch.Faults)
            {
                fault = scratch.Faults.FirstOrDefault(item => item.Remaining > 0 && item.Match(psi.WorkingDirectory.Replace('\\', '/'), args));
                if (fault is not null)
                    fault.Remaining--;
            }

            if (fault is not null)
            {
                fault.Hits++;
                if (fault.ExitCode == GitFault.NoProcess)
                    return null;
                var shell = new ProcessStartInfo
                {
                    FileName = TestShell.ShellPath,
                    WorkingDirectory = scratch.Root,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                if (OperatingSystem.IsWindows())
                {
                    // Expand the diagnostic as data after the command has been parsed.
                    shell.Environment["ANTIPHON_GIT_FAULT"] = fault.Stderr;
                    shell.Arguments = $"/d /q /v:on /c 1>&2 echo(!ANTIPHON_GIT_FAULT!& exit /b {fault.ExitCode}";
                    return Process.Start(shell);
                }
                shell.ArgumentList.Add("-c");
                shell.ArgumentList.Add("printf '%s' \"$1\" >&2; exit \"$2\"");
                shell.ArgumentList.Add("fault");
                shell.ArgumentList.Add(fault.Stderr);
                shell.ArgumentList.Add(fault.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return Process.Start(shell);
            }

            return Process.Start(psi);
        }
    }

    public RunnerWorkspaceSlotPool Pool(PhoneHomeWorkspaceSlotSettings? settings = null, int capacity = 2,
        RunnerWorkspaceService? service = null, IWorkspaceSlotProcessProbe? processes = null,
        Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        var owner = service ?? Service();
        var pool = new RunnerWorkspaceSlotPool(owner, settings ?? Settings(), capacity, Clock, FileSystem, processes ?? Processes, Disk, logger: logger);
        owner.SlotPool = pool;
        return pool;
    }

    public static WorkspaceSlotLeaseRequest Request(Guid task, string branch, string sha, bool cold = false, Guid? preparation = null) =>
        new(task, preparation ?? Guid.NewGuid(), branch, sha, cold);

    public WorkspaceSlotLeaseRequest RequestA(bool cold = false) => Request(TaskA, BranchA, ShaA, cold);
    public WorkspaceSlotLeaseRequest RequestB(bool cold = false) => Request(TaskB, BranchB, ShaB, cold);
    public WorkspaceSlotLeaseRequest RequestC(bool cold = false) => Request(TaskC, BranchC, ShaC, cold);

    public static Task<PhoneHomeWorkspaceSlotReleaseResponse> Release(RunnerWorkspaceSlotPool pool, WorkspaceSlotLease lease, Guid task) =>
        pool.ReleaseAsync(new PhoneHomeWorkspaceSlotReleaseRequest(lease.SlotId, lease.Generation, task), CancellationToken.None);

    public string Slot(string leaf) => Worktrees + "/" + leaf;

    /// <summary>An extra task (id f00000NN, branch feat/card-task-f00000NN) at the base commit.</summary>
    public WorkspaceSlotLeaseRequest Extra(int n)
    {
        var shortId = "f" + n.ToString("x7", System.Globalization.CultureInfo.InvariantCulture);
        var branch = "feat/card-task-" + shortId;
        if (!ScratchGit.HasRef(Origin, "refs/heads/" + branch))
            ScratchGit.CreateBranch(Origin, branch, Base);
        return Request(Guid.Parse(shortId + "-0000-4000-8000-" + n.ToString("x12", System.Globalization.CultureInfo.InvariantCulture)), branch, Base);
    }

    /// <summary>Leases n extra tasks in order and returns the leases.</summary>
    public async Task<List<WorkspaceSlotLease>> LeaseExtras(RunnerWorkspaceSlotPool pool, int count, int first = 1)
    {
        var leases = new List<WorkspaceSlotLease>();
        for (var i = first; i < first + count; i++)
            leases.Add(await pool.LeaseAsync(Extra(i), CancellationToken.None));
        return leases;
    }

    public static Guid ExtraTask(int n) =>
        Guid.Parse("f" + n.ToString("x7", System.Globalization.CultureInfo.InvariantCulture) + "-0000-4000-8000-" + n.ToString("x12", System.Globalization.CultureInfo.InvariantCulture));

    public static void Plant(string directory, string relative, string text = "x", DateTime? mtime = null)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (mtime is { } stamp)
            File.SetLastWriteTimeUtc(path, stamp);
    }

    /// <summary>Sorted relative path to sha256 and mtime, excluding the <c>.git</c> file.</summary>
    public static SortedDictionary<string, string> Tree(string directory)
    {
        var tree = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(directory))
            return tree;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (relative == ".git" || relative.StartsWith(".git/", StringComparison.Ordinal) || relative.Contains("/.git/", StringComparison.Ordinal))
                continue;
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            tree[relative] = hash + "@" + File.GetLastWriteTimeUtc(file).Ticks;
        }

        return tree;
    }

    public static string GitDir(string worktree) => ScratchGit.GitDir(worktree);

    public void Dispose()
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_owned, "*", SearchOption.AllDirectories))
                File.SetAttributes(directory, FileAttributes.Directory);
            foreach (var file in Directory.EnumerateFiles(_owned, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_owned, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static string Git(string workingDirectory, params string[] args)
    {
        var (exit, stdout, stderr) = GitExit(workingDirectory, args);
        if (exit != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        return stdout;
    }

    public static (int Exit, string Stdout, string Stderr) GitExit(string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr);
    }
}

/// <summary>A scripted git failure. The platform shell prints the diagnostic to stderr and exits.</summary>
internal sealed class GitFault(Func<string, string[], bool> match, string stderr, int remaining = 1, int exitCode = 1)
{
    public Func<string, string[], bool> Match { get; } = match;
    public string Stderr { get; } = stderr;
    public int ExitCode { get; } = exitCode;
    public int Remaining { get; set; } = remaining;
    public int Hits { get; set; }

    /// <summary>An exit code that makes the starter create no process, as a Git that cannot start.</summary>
    public const int NoProcess = -1;

    public static GitFault In(string cwd, string verb, string stderr, int remaining = 1, int exitCode = 1) =>
        new((dir, args) => dir == cwd && Verb(args) == verb, stderr, remaining, exitCode);

    /// <summary>The git subcommand, after the slot <c>-c core.longpaths=true</c> prefix when present.</summary>
    private static string? Verb(string[] args) =>
        args.Length >= 3 && args[0] == "-c" && args[1] == "core.longpaths=true" ? args[2] : args.Length > 0 ? args[0] : null;
}

internal sealed class FakeDisk : IWorkspaceSlotDiskProbe
{
    public const long GiB = 1024L * 1024 * 1024;
    public long Free { get; set; } = 500 * GiB;
    public long Total { get; set; } = 1000 * GiB;
    public Dictionary<string, long> Bytes { get; } = new(StringComparer.Ordinal);
    public long DefaultBytes { get; set; } = GiB;
    public List<string> Measured { get; } = [];
    public PhysicalWorkspaceSlotDiskProbe? Physical { get; set; }

    public (long FreeBytes, long TotalBytes) Volume(string path) => (Free, Total);

    public WorkspaceSlotMeasurement Measure(string path, WorkspaceSlotWalk budget, bool collectOutput = false)
    {
        Measured.Add(path);
        var measured = Physical?.Measure(path, budget, collectOutput) ?? new WorkspaceSlotMeasurement(DefaultBytes);
        return measured.Bytes.HasValue && Bytes.TryGetValue(path.Replace('\\', '/').TrimEnd('/'), out var bytes)
            ? measured with { Bytes = bytes } : measured;
    }
}

internal sealed class FakeProcesses : IWorkspaceSlotProcessProbe
{
    public Func<string, IReadOnlyList<WorkspaceSlotHolder>> Holders { get; set; } = _ => [];
    public int Calls { get; private set; }

    IReadOnlyList<WorkspaceSlotHolder> IWorkspaceSlotProcessProbe.Holders(string path)
    {
        Calls++;
        return Holders(path);
    }
}

internal sealed class FakeFileSystem : IWorkspaceSlotFileSystem
{
    private readonly PhysicalWorkspaceSlotFileSystem _inner = new();
    public Func<string, Exception?> CopyFault { get; set; } = _ => null;

    public void CreateDirectory(string path) => _inner.CreateDirectory(path);

    public void CopyVerified(string source, string destination)
    {
        if (CopyFault(source.Replace('\\', '/')) is { } fault)
            throw fault;
        _inner.CopyVerified(source, destination);
    }
}
