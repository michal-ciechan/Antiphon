using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2503 V-1..V-4. The workspace-slots cold-reset verb (Antiphon.Nightly.WorkspaceSlots) exits 1 when a slot outcome is
/// <c>quarantined</c> or the observed pool is degraded, and prints one <c>runner=&lt;id&gt; quarantined=&lt;n&gt; open=&lt;open&gt;/&lt;limit&gt;</c>
/// line per answering runner from a <c>GET /api/session-runners</c> made after the resets. An unavailable observation prints
/// <c>open=unknown</c> and never changes the exit. Runs in process on the recording transport: no listener, clock or process.
/// The gate only reports: the exact call lists hold the verb to the cold-reset route and the catalogue (custody, R-2).
/// </summary>
[Category("Integration")]
public sealed class C2503WorkspaceSlotsColdResetGateTests
{
    private const string ColdReset = "POST /api/session-runners/server2/workspace-slots/cold-reset";
    private const string Catalogue = "GET /api/session-runners";

    [Test]
    public async Task C2503_quarantined_outcome_exits_1_and_prints_the_summary()
    {
        // V-1, G-1, G-2, G-6, G-8.
        var run = Run(["cold-reset", "--runner", "server2", "--reason", "rc qualification"],
            """{"requestId":"r-1","slots":[{"slotId":"ws-01","outcome":"cold_reset"},{"slotId":"ws-02","outcome":"quarantined"}]}""",
            _ => new(200, """[{"runnerId":"server2","features":["workspaceSlotV1"],"workspaceSlotPool":{"openQuarantines":3,"maxQuarantinedDirectories":4,"degraded":false}}]"""));

        run.Exit.ShouldBe(1, run.Out + run.Err);
        run.Out.ShouldBe("""
            runner=server2 request=r-1
              ws-01 cold_reset
              ws-02 quarantined
            runner=server2 quarantined=1 open=3/4

            """.Replace("\r\n", "\n"));
        run.Calls.ShouldBe([ColdReset, Catalogue]);
        await Task.CompletedTask;
    }

    [Test]
    public async Task C2503_clean_all_runners_reset_exits_0_with_the_post_reset_open_count()
    {
        // V-2, G-4: the target-selection GET has no pool; only the GET after the POST does.
        var run = Run(["cold-reset", "--all-runners", "--reason", "rc qualification"],
            """{"requestId":"r-2","slots":[{"slotId":"ws-01","outcome":"cold_reset"},{"slotId":"ws-02","outcome":"pending"}]}""",
            getIndex => new(200, getIndex == 0
                ? """[{"runnerId":"server2","features":["workspaceSlotV1"]}]"""
                : """[{"runnerId":"server2","features":["workspaceSlotV1"],"workspaceSlotPool":{"openQuarantines":2,"maxQuarantinedDirectories":4,"degraded":false}}]"""));

        run.Exit.ShouldBe(0, run.Out + run.Err);
        run.Out.ShouldBe("""
            runner=server2 request=r-2
              ws-01 cold_reset
              ws-02 pending
            runner=server2 quarantined=0 open=2/4

            """.Replace("\r\n", "\n"));
        run.Calls.ShouldBe([Catalogue, ColdReset, Catalogue]);
        await Task.CompletedTask;
    }

    [Test]
    public async Task C2503_degraded_pool_exits_1_without_a_quarantine()
    {
        // V-3, G-3.
        var run = Run(["cold-reset", "--runner", "server2", "--reason", "rc qualification"],
            """{"requestId":"r-3","slots":[{"slotId":"ws-01","outcome":"cold_reset"}]}""",
            _ => new(200, """[{"runnerId":"server2","features":["workspaceSlotV1"],"workspaceSlotPool":{"openQuarantines":5,"maxQuarantinedDirectories":4,"degraded":true}}]"""));

        run.Exit.ShouldBe(1, run.Out + run.Err);
        run.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last().ShouldBe("runner=server2 quarantined=0 open=5/4 degraded");
        run.Calls.ShouldBe([ColdReset, Catalogue]);
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("absent")]
    [Arguments("no-row")]
    [Arguments("http-500")]
    public async Task C2503_unavailable_pool_prints_unknown_and_keeps_the_exit(string shape)
    {
        // V-4, G-5: an old server or runner omits the pool, or the GET fails; the exit stays 0.
        var run = Run(["cold-reset", "--runner", "server2", "--reason", "rc qualification"],
            """{"requestId":"r-4","slots":[{"slotId":"ws-01","outcome":"cold_reset"}]}""",
            _ => shape switch
            {
                "absent" => new(200, """[{"runnerId":"server2","features":["workspaceSlotV1"]}]"""),
                "no-row" => new(200, """[{"runnerId":"desktop","features":[],"workspaceSlotPool":{"openQuarantines":9,"maxQuarantinedDirectories":4,"degraded":true}}]"""),
                _ => new(500, "down"),
            });

        run.Exit.ShouldBe(0, run.Out + run.Err);
        run.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last().ShouldBe("runner=server2 quarantined=0 open=unknown");
        run.Calls.ShouldBe([ColdReset, Catalogue]);
        if (shape == "http-500")
        {
            run.Err.ShouldContain("GET /api/session-runners failed");
            run.Out.ShouldNotContain("GET /api/session-runners failed");
        }
        await Task.CompletedTask;
    }

    // Runs the verb in process. POSTs answer postBody; each GET answers get(<GETs seen before it>).
    private static (int Exit, string Out, string Err, string[] Calls) Run(string[] args, string postBody, Func<int, NightlyReportHttpResponse> get)
    {
        using var token = new TokenFile();
        var gets = 0;
        var http = new RecordingOperatorHttp(call => call.Method == "GET" ? get(gets++) : new(200, postBody));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var options = WorkspaceSlotsOptions.Parse(args, "http://127.0.0.1:17202", "", token.Path, "2503");
        var exit = WorkspaceSlots.Run(options, NightlyHost.Production(stdout, stderr), new System.IO.Abstractions.FileSystem(), http.Transport);
        http.Calls.ShouldAllBe(call => call.Headers["X-Antiphon-Operator-Token"] == token.Value);
        (stdout.ToString() + stderr.ToString()).ShouldNotContain(token.Value, Case.Insensitive);
        return (exit, stdout.ToString().Replace("\r\n", "\n"), stderr.ToString(), http.Calls.Select(call => call.Method + " " + call.Path).ToArray());
    }

    private sealed class TokenFile : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("c2503-operator-").FullName;

        public TokenFile()
        {
            Path = System.IO.Path.Combine(_directory, "operator-token");
            File.WriteAllText(Path, Value + "\n");
        }

        public string Path { get; }
        public string Value { get; } = Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();

        public void Dispose()
        {
            try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
        }
    }
}
