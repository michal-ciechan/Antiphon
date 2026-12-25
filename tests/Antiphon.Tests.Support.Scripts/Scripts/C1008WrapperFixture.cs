using System.Text.Json.Nodes;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Scripts;

// Unit 65: the deploy-server2 command in process on Server2RollingWorld (the C# port of c727-fake-http.ps1 and c727-fake-verify.ps1),
// on the CARD-1008 state shape. It replaced the pwsh child of scripts/deploy-server2.ps1 with the C727_TEST_* environment; the
// drivers' timings stay (Timing: 100 ms waits, 5 ms polls, a 100 ms bound-land wait), Environment's C727_TEST_WAIT_MS,
// C727_TEST_POLL_MS and C727_TEST_LAND_WAIT_MS keys set them, and the trace accumulates across runs as the trace file did.
internal sealed class C1008WrapperFixture : IDisposable
{
    /// <summary>The task list the recycle census reads: open work, or work with a land pending.</summary>
    internal static string C1087ListPath(string project, string kind) =>
        $"/api/agent-tasks?projectId={project}&unscoped=include&includeChecks=true&" +
        (kind == "open" ? "status=Queued,Dispatched,Working,Blocked" : "landPending=true");

    private readonly Server2RollingWorld _world;
    internal string Root => _world.Root;
    internal string TracePath => Path.Combine(Root, "trace.jsonl");
    internal Server2RollingWorld World => _world;
    internal string ReadTraceText()
    {
        if (!File.Exists(TracePath)) return "";
        using var stream = new FileStream(TracePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
    internal JsonObject State { get => _world.State; set => _world.State = value; }
    // The timing keys a driver set in the child environment (CARD-1353: C727_TEST_LAND_WAIT_MS); any other key is the host's.
    internal Dictionary<string, string> Environment { get; } = new();

    internal C1008WrapperFixture()
    {
        using var setupPhase = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "seed");
        var vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot,
            "scripts/fixtures/c1008-recycle-cases.json")))!;
        _world = new Server2RollingWorld(new JsonObject
        {
            ["scenario"] = "c1008", ["sha"] = vectors["sourceSha"]!.DeepClone(), ["oldDeployed"] = false,
            ["tempContainer"] = false, ["clockMs"] = 0,
            ["statuses"] = new JsonObject
            {
                ["server2"] = vectors["mainAccepting"]!.DeepClone(),
                ["server2-temp"] = vectors["tempRetiredAbsent"]!.DeepClone()
            },
            ["tasks"] = vectors["emptyTasks"]!.DeepClone()
        }, Directory.CreateTempSubdirectory("c1008-wrapper-").FullName);
        _world.TracePath = TracePath;
        File.WriteAllText(_world.TokenPath, "C1008_TEST_TOKEN_SENTINEL");
        _world.Variables["ANTIPHON_TASK_TOKEN"] = "";
        _world.Variables["ANTIPHON_API"] = "http://127.0.0.1:1";
    }

    internal void MainDrained()
    {
        var vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/fixtures/c1008-recycle-cases.json")))!;
        State["statuses"]!["server2"] = vectors["mainDrained"]!.DeepClone();
        State["statuses"]!["server2-temp"] = vectors["tempAccepting"]!.DeepClone();
    }

    /// <summary>Empties the trace (the PowerShell fixtures deleted the trace file before a run).</summary>
    internal void ClearTrace() => _world.ClearTrace();

    internal Task<(int Exit, string Output, JsonObject[] Trace)> Run(string phase, params string[] extra)
    {
        int? Ms(string key) => Environment.TryGetValue(key, out var value) ? int.Parse(value) : null;
        _world.Timing = new Antiphon.Nightly.Server2RollingTiming
        {
            WaitMs = Ms("C727_TEST_WAIT_MS") ?? 100, PollMs = Ms("C727_TEST_POLL_MS") ?? 5,
            LandWaitMs = Ms("C727_TEST_LAND_WAIT_MS") ?? 100, StubbedReads = true,
        };
        foreach (var (key, value) in Environment)
            if (!key.StartsWith("C727_TEST_", StringComparison.Ordinal)) _world.Variables[key] = value;
        var arguments = new[] { "--rolling", "--sha", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "--phase", phase }.Concat(extra).ToArray();
        return Task.Run(() =>
        {
            using var runPhase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "deploy-server2");
            var run = _world.Run(arguments);
            return (run.Exit, run.Output, run.Trace);
        });
    }

    public void Dispose()
    {
        using var teardownPhase = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "delete-tree");
        Directory.Delete(Root, recursive: true);
    }
}
