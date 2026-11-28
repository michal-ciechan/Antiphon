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

    private C0824SlotScratch(string root)
    {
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
    public List<GitFault> Faults { get; } = [];
    public FakeDisk Disk { get; } = new();
    public FakeProcesses Processes { get; } = new();
    public FakeFileSystem FileSystem { get; } = new();

    public static C0824SlotScratch Create()
    {
        var scratch = new C0824SlotScratch(Path.Combine(Path.GetTempPath(), "c0824-ws-" + Guid.NewGuid().ToString("N")));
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
        Directory.CreateDirectory(origin);
        Git(origin, "init", "--initial-branch=main");
        Git(origin, "config", "user.email", "c0824@localhost");
        Git(origin, "config", "user.name", "c0824");
        File.WriteAllText(Path.Combine(origin, "README.md"), "c0824");
        File.WriteAllText(Path.Combine(origin, ".gitignore"), Ignore.Replace("\r\n", "\n") + "\n");
        Directory.CreateDirectory(Path.Combine(origin, "src", "P"));
        Directory.CreateDirectory(Path.Combine(origin, "src", "Q"));
        File.WriteAllText(Path.Combine(origin, "src", "P", "P.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(origin, "src", "Q", "Q.csproj"), "<Project />");
        Git(origin, "add", "-A");
        Git(origin, "commit", "-m", "base");
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["base"] = Git(origin, "rev-parse", "HEAD").Trim() };
        values["a"] = Branch(origin, BranchA, "a.txt", "task a");
        values["b"] = Branch(origin, BranchB, "b.txt", "task b");
        Git(origin, "checkout", "-b", BranchC, values["base"]);
        Git(origin, "rm", "-r", "-q", "src/Q");
        Git(origin, "commit", "-m", "delete project Q");
        values["c"] = Git(origin, "rev-parse", "HEAD").Trim();
        Git(origin, "checkout", "main");
        Git(root, "clone", origin, clone);
        Git(clone, "config", "user.email", "c0824@localhost");
        Git(clone, "config", "user.name", "c0824");
        return values;
    }

    private static string Branch(string origin, string branch, string file, string text)
    {
        Git(origin, "checkout", "-b", branch, "main");
        File.WriteAllText(Path.Combine(origin, file), text);
        Git(origin, "add", file);
        Git(origin, "commit", "-m", branch);
        var sha = Git(origin, "rev-parse", "HEAD").Trim();
        Git(origin, "checkout", "main");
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
                var shell = new ProcessStartInfo
                {
                    FileName = "/bin/sh",
                    WorkingDirectory = scratch.Root,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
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
        RunnerWorkspaceService? service = null, IWorkspaceSlotProcessProbe? processes = null)
    {
        var owner = service ?? Service();
        var pool = new RunnerWorkspaceSlotPool(owner, settings ?? Settings(), capacity, Clock, FileSystem, processes ?? Processes, Disk);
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
        if (GitExit(Origin, "rev-parse", "-q", "--verify", "refs/heads/" + branch).Exit != 0)
            Git(Origin, "branch", branch, Base);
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

    public static string GitDir(string worktree) => Git(worktree, "rev-parse", "--path-format=absolute", "--git-dir").Trim();

    public void Dispose()
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(Root, "*", SearchOption.AllDirectories))
                File.SetAttributes(directory, FileAttributes.Directory);
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(Root, recursive: true);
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

/// <summary>A scripted git failure: the matched call runs <c>sh</c> printing the stderr and exiting.</summary>
internal sealed class GitFault(Func<string, string[], bool> match, string stderr, int remaining = 1, int exitCode = 1)
{
    public Func<string, string[], bool> Match { get; } = match;
    public string Stderr { get; } = stderr;
    public int ExitCode { get; } = exitCode;
    public int Remaining { get; set; } = remaining;
    public int Hits { get; set; }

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

    public (long FreeBytes, long TotalBytes) Volume(string path) => (Free, Total);

    public long Measure(string path) =>
        Bytes.TryGetValue(path.Replace('\\', '/').TrimEnd('/'), out var bytes) ? bytes : DefaultBytes;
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
