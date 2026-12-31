using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
// No limiter: scripted drivers and an owner reader of its own; its only children are a few of the tool's own short git reads in
// the case's temp root, as in the unlimited CheckpointSourceExecutionTests. No build, tool process or test host. On the tool lane
// its cases (a third of the lane's time) held back the classes that do start those.
public sealed class CheckpointAppTests : CheckpointTestBase
{
    [Test]
    public async Task C2269_task_storage_admission()
    {
        await Start("checkpoint_wrong_worktree", c => c.Repo = c.Nested);
        await Start("checkpoint_wrong_worktree", c => c.Repo = c.Sibling);
        await Start("checkpoint_project_refused", c => c.Project = "other/" + c.Project);
        await Start("checkpoint_results_refused", c => c.Results = ".antiphon/checkpoints-other");
        await Start("checkpoint_results_refused", c => c.Override = "elsewhere");
        await Start("checkpoint_binding_invalid", c => c.Environment[StorageCase.Hold] = "-1");
        await Start(null, c => c.Environment.Clear());
        await Start(null, c => c.Environment[StorageCase.Worktree] += "/.");
        await Start(null, c => c.Verb = "run");
        await Start("owner-ended", c => { c.Disk(-1); c.OwnerRefusal = "owner-ended"; });
        await Start("checkpoint_disk_unknown", c => c.Disk(null));
        await Start("checkpoint_disk_low", c => c.Disk(-1));
        await Start(null, c => c.Disk(0));
        await Start(null, c => c.Disk(1));
    }

    [Test]
    [Arguments("start")]
    [Arguments("run")]
    public async Task C2269_task_storage_admission_baseline(string verb)
    {
        await Start(null, c => { c.Verb = verb; c.Environment.Clear(); }, baseline: true);
        await Start("checkpoint_baseline_refused", c => c.Verb = verb, baseline: true);
    }

    [Test]
    [Arguments("../outside")]
    [Arguments("/outside")]
    [Arguments(@"..\outside")]
    [Arguments("CP-safe.2")]
    public async Task C2269_task_storage_admission_manifest_id(string id)
    {
        await Start(id == "CP-safe.2" ? null : "checkpoint id must be a single path segment",
            _ => { }, secondId: id);
    }

    [Test]
    public async Task C2269_task_evidence_budget()
    {
        var message = await Start(StorageCase.Exceeded, c =>
        {
            c.Environment["ANTIPHON_TASK_ID"] = FakeOwnerReader.OtherTaskId.ToString();
            c.Fit();
            c.Bytes(c.Retained + "/old/other", 1);
            c.Override = ".antiphon/checkpoints/fresh";
        });
        StorageCase.CheckTotals(message);
        await Start(null, c => c.Fit());
        await Start(StorageCase.Unknown, c => c.Inventory.Add(c.DebugLeaf, new("link", "symlink", 0)));
        await Start(StorageCase.Unknown, c => c.Inventory.Add(c.DebugLeaf, new("invalid", "file", -1)));
        await Start(StorageCase.Unknown, c =>
        {
            c.Inventory.Add(c.DebugLeaf, new("repeat", "file", 1));
            c.Inventory.Add(c.DebugLeaf, new("repeat", "file", 2));
        });
        new CheckpointApp.Runtime().EvidenceEntries.ShouldBe(100_000);
        // Two local entries (old and its receipt), plus two or three in the second root.
        await Start(null, c => c.SplitEntries(2));
        await Start(StorageCase.Unknown, c => c.SplitEntries(3));
        await Start(StorageCase.Exceeded, c => c.Bytes(c.DebugLeaf, long.MaxValue));
        await Start(StorageCase.Unknown, c => c.Inventory.Fail(c.DebugLeaf));
        await Start(StorageCase.Exceeded, c =>
        {
            c.Bytes(c.Local + "/old", 900L << 20);
            c.Inventory.Fail(c.DebugLeaf);
        });
        var native = await Start(StorageCase.Exceeded, c =>
        {
            c.Context = CheckpointCleanupDefaults.Context;
            c.Context.Io.Platform.ShouldBe(CheckpointNativePlatforms.Current.Platform);
            if (OperatingSystem.IsLinux()) c.Context.Io.Platform.ShouldBe(CheckpointPlatform.Linux);
            c.Environment[EvidenceContentPolicy.PackLimitVariable] = "1024";
        });
        native.ShouldContain("checkpoints=3");
        await Start("checkpoint_binding_invalid", c => c.Owner = null);
        await Start("canceled: caller-requested", c => c.Inventory.CancelAt(c.DebugLeaf, c.Cancel));
    }

    private async Task<string> Start(string? refusal, Action<StorageCase> arrange,
        bool baseline = false, string? secondId = null)
    {
        using var custody = CustodyCheckouts.Answer();
        var c = new StorageCase(TempDir(), custody);
        arrange(c);
        var manifest = CheckpointFixtures.SampleYaml().Replace("tests/Antiphon.Tests", c.Project);
        if (secondId != null)
            manifest += $"\n  - id: '{secondId}'\n    after: [S1]\n    build: bin-ex\n    filter: '/*/*/SiblingTests/*'";
        manifest += "\nresultsRoot: " + c.Results + "\n";
        File.WriteAllText(Path.Combine(c.Repo, "test.yaml"), manifest);
        var args = new List<string> { c.Verb, "test.yaml", "--repo-root", c.Repo, "--expected-source-sha", new string('a', 40) };
        if (c.Override != null) args.AddRange(["--results-root", c.Override]);
        if (baseline) args.AddRange(["--baseline", "HEAD"]);
        var output = new StringWriter();
        var guard = new ScriptedOwnerGuard { StarterRefusal = c.OwnerRefusal, TaskId = c.Owner };
        int copies = 0, launches = 0, waits = 0;
        var runtime = new CheckpointApp.Runtime
        {
            EvidenceEntries = c.Entries, CleanupContext = c.Context, CancellationToken = c.Cancel.Token,
            AvailableBytes = c.ReadVolume, Output = output, EnvironmentLookup = c.Lookup, OwnerGuard = guard.Create,
            SourceBranch = "fixture", SourceCapture = _ => CheckpointFixtures.CleanSource(),
            HostSnapshotText = "fixture", GitSnapshotText = "fixture", ToolDirectory = TinyToolDirectory(),
            CopyToolOutput = (from, to) => { copies++; ShadowCopy.CopyToolOutput(from, to, c.Context); },
            Launch = _ => { launches++; return Environment.ProcessId; },
            Wait = run => { waits++; Path.GetDirectoryName(run).ShouldBe(c.Output); return Task.FromResult(0); },
        };
        int exit;
        try { exit = await Antiphon.Checkpoints.Program.RunAsync(args.ToArray(), runtime); }
        catch (ManifestValidationException ex) when (secondId != null && ex.Field == "id")
        {
            output.WriteLine(ex.Message);
            exit = ex.ExitCode;
        }
        var text = output.ToString();
        c.Verify(exit, refusal, text);
        copies.ShouldBe(refusal == null ? 1 : 0);
        launches.ShouldBe(copies);
        waits.ShouldBe(c.Verb == "run" ? copies : 0);
        if (refusal == null)
        {
            var run = Directory.GetDirectories(c.Output).Single();
            var request = System.Text.Json.JsonSerializer.Deserialize<RunRequest>(
                File.ReadAllText(Path.Combine(run, "request.json")), CheckpointApp.Json);
            request!.OwnerTaskId.ShouldBe(guard.TaskId);
            request.OwnerSessionId.ShouldBe(guard.SessionId);
            request.OwnerAttempt.ShouldBe(guard.Attempt);
            if (baseline) request.Baseline.ShouldBe("HEAD");
        }
        return text;
    }

    [Test]
    public void create_run_uses_the_manifest_results_root()
    {
        var repo = TempDir();
        var manifest = new CheckpointManifest { ResultsRoot = ".antiphon/custom-root" };
        manifest.Checkpoints.Add(new CheckpointSpec
        {
            Id = "CP-1",
            After = ["S1"],
            Command = "echo hi",
        });
        var directory = CheckpointApp.CreateRun(manifest, new RunRequest(), repo);
        directory.ShouldContain("custom-root");
        File.Exists(Path.Combine(directory, "manifest.resolved.yaml")).ShouldBeTrue();
        File.Exists(Path.Combine(directory, "request.json")).ShouldBeTrue();
        Directory.Exists(Path.Combine(repo, ".antiphon", "checkpoints")).ShouldBeFalse();
    }

    [Test]
    public void phase_done_is_published_before_cleanup_and_cleanup_failures_are_kept()
    {
        var order = new List<string>();
        var state = new RunState { Phase = "running" };
        CheckpointApp.Finish(
            state,
            0,
            () => order.Add("publish:" + state.Phase),
            () =>
            {
                order.Add("cleanup");
                throw new UnauthorizedAccessException("tool");
            },
            message => order.Add("note:" + message));
        state.Phase.ShouldBe("done");
        state.ExitCode.ShouldBe(0);
        order[0].ShouldBe("publish:done");
        order.ShouldContain("cleanup");
        order.ShouldContain(item => item.Contains("UnauthorizedAccessException", StringComparison.Ordinal));
    }

    [Test]
    public void create_run_preserves_finished_and_live_sibling_tool_copies()
    {
        var repo = TempDir();
        var root = Path.Combine(repo, ".antiphon", "checkpoints");
        var finished = Path.Combine(root, "old-run");
        var live = Path.Combine(root, "live-run");
        Directory.CreateDirectory(Path.Combine(finished, "tool"));
        Directory.CreateDirectory(Path.Combine(live, "tool"));
        CheckpointFixtures.MarkRun(finished, alive: false);
        CheckpointFixtures.MarkRun(live, alive: true);
        File.WriteAllText(Path.Combine(finished, "tool", "Antiphon.Checkpoints.dll"), "old");
        File.WriteAllText(Path.Combine(live, "tool", "Antiphon.Checkpoints.dll"), "live");
        var store = new RunStateStore();
        store.Write(Path.Combine(finished, "state.json"), new RunState
        {
            RunId = "old-run",
            Phase = "done",
            ExecutorPid = 2_100_000_001,
            StartedAt = DateTimeOffset.UtcNow,
        });
        store.Write(Path.Combine(live, "state.json"), new RunState
        {
            RunId = "live-run",
            Phase = "running",
            ExecutorPid = Environment.ProcessId,
            StartedAt = DateTimeOffset.UtcNow,
        });
        var manifest = new CheckpointManifest { ResultsRoot = ".antiphon/checkpoints" };
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-1", After = ["S1"], Command = "echo hi" });
        CheckpointApp.CreateRun(manifest, new RunRequest(), repo);
        Directory.Exists(Path.Combine(finished, "tool")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(finished, "tool/Antiphon.Checkpoints.dll")).ShouldBe("old");
        File.ReadAllText(Path.Combine(live, "tool/Antiphon.Checkpoints.dll")).ShouldBe("live");
        Directory.Exists(Path.Combine(live, "tool")).ShouldBeTrue();
    }
}


internal sealed class StorageCase
{
    public const string Worktree = "ANTIPHON_CHECKPOINT_WORKTREE", Hold = "ANTIPHON_CHECKPOINT_HOLD_GIB";
    public const string Exceeded = "task_evidence_budget_exceeded", Unknown = "task_evidence_unknown";
    public string? Owner { get; set; } = FakeOwnerReader.TaskId.ToString();
    public string Assigned { get; }
    public string Work => Path.GetDirectoryName(Path.GetDirectoryName(Assigned)!)!;
    public string Local => Path.Combine(Assigned, ".antiphon/checkpoints");
    public static string Id => FakeOwnerReader.TaskId.ToString("N");
    public string DebugLeaf => Path.Combine(Work, "debug-evidence", "task-" + Id[..8]);
    public string Retained => Path.Combine(Work, "retained", Id);
    public BudgetIo Inventory { get; } = new();
    public CheckpointCleanupContext Context { get; set; }
    public int Entries { get; set; } = 100_000;
    public void SplitEntries(int count)
    {
        Entries = 4;
        for (int i = 0; i < count; i++)
            Inventory.Add(DebugLeaf, new($"zero{i}", "file", 0));
    }
    public CancellationTokenSource Cancel { get; } = new();

    public void Bytes(string directory, long length) => Inventory.Add(directory, new("extra", "file", length));

    // Four 192 MiB groups, with the real three-byte receipt inside the first group.
    public void Fit()
    {
        Pack(Local + "/old", 4, 3);
        Pack(Local + "/failed", 4);
        Pack(Retained + "/old", 4);
        Pack(Retained + "/new", 4);
        Pack(DebugLeaf + "/node_modules", 8);
        Pack(Path.Combine(Work, "evidence", Id), 8);
    }

    public void Pack(string directory, int count, int discount = 0)
    {
        for (int i = 0; i < count; i++)
            Inventory.Add(directory, new($"part{i}", "file", (24L << 20) - (i == 0 ? discount : 0)));
    }

    public static void CheckTotals(string message)
    {
        message.ShouldContain(FakeOwnerReader.TaskId.ToString());
        message.ShouldContain("checkpoints=201326592");
        message.ShouldContain("debug-evidence=201326592");
        message.ShouldContain("evidence=201326592");
        message.ShouldContain("retained=201326593");
        message.ShouldContain("requested=268435456");
        message.ShouldContain("allowed=1073741824");
    }
    public string Nested => Path.Combine(Assigned, ".antiphon", "verify2531", "s1");
    public string Sibling => Assigned + "0";
    public string Temp { get; }
    public string Repo { get; set; }
    public string Verb { get; set; } = "start";
    public string Project { get; set; } = "tests/Antiphon.Tests";
    public string Results { get; set; } = ".antiphon/checkpoints/new";
    public string? Override { get; set; }
    public string Output => Path.GetFullPath(Override ?? Results, Repo);
    public string? OwnerRefusal { get; set; }
    public Dictionary<string, string> Environment { get; } = new();
    public string? Lookup(string key) => Environment.GetValueOrDefault(key);
    private long? _bytes;
    private int _reads;
    public void Disk(long? offset)
    {
        Environment[Hold] = "23";
        _bytes = (23L << 30) + offset;
    }

    public long ReadVolume(string path)
    {
        path.ShouldBe(Assigned);
        _reads++;
        return _bytes ?? throw new IOException("unavailable");
    }

    public string Receipt => Path.Combine(Assigned, ".antiphon/checkpoints/old/report.json");

    public StorageCase(string root, CustodyCheckouts custody)
    {
        Context = new(Inventory, CheckpointCleanupDefaults.Context.Git, trackedPaths: custody);
        Repo = Assigned = Path.Combine(root, "work", "worktrees", "ws-12-d2");
        Temp = Path.Combine(root, "temp");
        Environment[Worktree] = Assigned;
        Environment[Hold] = "0";
        Environment["ANTIPHON_TASK_ID"] = FakeOwnerReader.TaskId.ToString();
        foreach (var path in new[] { Assigned, Nested, Sibling, Temp, Path.Combine(Assigned, "other") })
        {
            Directory.CreateDirectory(Path.Combine(path, Project));
            File.WriteAllText(Path.Combine(path, Project, "Test.csproj"), "<Project />");
            if (path != Sibling) Directory.CreateDirectory(Path.Combine(path, ".git"));
            custody.Model(path, Project + "/Test.csproj");
        }
        Directory.CreateDirectory(Path.Combine(Assigned, ".antiphon/files"));
        Directory.CreateDirectory(Path.GetDirectoryName(Receipt)!);
        File.WriteAllText(Receipt, "old");
    }

    public void Verify(int exit, string? refusal, string text)
    {
        exit.ShouldBe(refusal == null ? 0 : OwnerRefusal != null ? 7 : Cancel.IsCancellationRequested ? 130 : 2, text);
        if (refusal != null)
        {
            text.ShouldContain(refusal);
            Directory.Exists(Output).ShouldBeFalse();
            Directory.Exists(Path.Combine(Repo, Results)).ShouldBeFalse();
        }
        _reads.ShouldBe(Lookup(Hold) == "23" && OwnerRefusal == null ? 1 : 0);
        if (refusal == "checkpoint_disk_low")
        {
            text.ShouldContain(Assigned);
            text.ShouldContain("available=24696061951");
            text.ShouldContain("required=24696061952");
        }
        File.ReadAllText(Receipt).ShouldBe("old");
        foreach (var root in new[] { Assigned, Nested, Temp })
            File.ReadAllText(Path.Combine(root, "tests/Antiphon.Tests/Test.csproj")).ShouldBe("<Project />");
    }
}

internal sealed class BudgetIo : ForwardingNativeIo
{
    private readonly Dictionary<string, List<AnchoredChild>> _files = new();
    private readonly Dictionary<string, Action> _onRead = new();
    public void Add(string directory, AnchoredChild child)
    {
        var path = Directory.CreateDirectory(directory).FullName;
        if (!_files.TryGetValue(path, out var files)) _files[path] = files = [];
        files.Add(child);
    }

    public void Fail(string path) =>
        _onRead[Directory.CreateDirectory(path).FullName] = () => throw new IOException("fixture");

    public void CancelAt(string path, CancellationTokenSource cancel)
    {
        Add(path, new("payload", "file", 1));
        _onRead[Path.GetFullPath(path)] = cancel.Cancel;
    }

    public override IReadOnlyList<AnchoredChild> ListAnchored(string directory)
    {
        _onRead.GetValueOrDefault(directory)?.Invoke();
        var entries = base.ListAnchored(directory);
        return _files.TryGetValue(directory, out var files) ? [.. entries, .. files] : entries;
    }
}
