using System.Text.Json;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2140 S3b-2. The workspace-slots verbs an operator uses on runner desktop: list and inspect read the slot ledger with one
/// GET, record posts the record-release route and prints whether the runner freed the lease (Review 90496e19 N-2). Each runs on a
/// recording transport with the operator token from a file, never printed.
/// </summary>
[Category("Integration")]
public sealed class C2140WorkspaceSlotsDesktopVerbsTests
{
    private const string Ledger = """
        {"storeId":"21400000-0000-4000-8000-000000000001",
         "slots":[{"slotId":"ws-01","state":"Leased","generation":3,"preparationId":"21400000-0000-4000-8000-0000000000a1",
                   "taskId":"21400000-0000-4000-8000-0000000000b1","branch":"feat/card-task-21400001","sha":null,
                   "path":"C:/slots/worktrees/ws-01","leasedAt":null,"releaseRequested":true,"detail":null},
                  {"slotId":"ws-02","state":"Free","generation":2,"preparationId":null,"taskId":null,"branch":null,"sha":null,
                   "path":"C:/slots/worktrees/ws-02","leasedAt":null,"releaseRequested":false,"detail":null}],
         "quarantines":[{"dirId":"0123456789ab","slotId":"ws-01","directoryGeneration":7,"path":"C:/slots/worktrees/ws-01.q1",
                   "taskId":"21400000-0000-4000-8000-0000000000b1","branch":"feat/card-task-21400001","head":null,
                   "reason":"unpushed","bytes":10,"at":"2026-12-25T00:00:00+00:00"}]}
        """;

    [Test]
    public void C2140_List_and_inspect_read_the_desktop_ledger_once()
    {
        var list = Run(_ => new(200, Ledger), "list", "--runner", "desktop");
        list.Exit.ShouldBe(0, list.Output);
        list.Calls.ShouldBe(["GET /api/session-runners/desktop/workspace-slots"]);
        list.Output.Replace("\r\n", "\n").ShouldBe("""
            runner=desktop store=21400000-0000-4000-8000-000000000001 slots=2 openQuarantines=1
              ws-01 Leased generation=3 task=21400000-0000-4000-8000-0000000000b1 branch=feat/card-task-21400001 releaseRequested
              ws-02 Free generation=2 task= branch=
              quarantine dir=0123456789ab slot=ws-01 directoryGeneration=7 task=21400000-0000-4000-8000-0000000000b1 branch=feat/card-task-21400001 path=C:/slots/worktrees/ws-01.q1 reason=unpushed

            """.Replace("\r\n", "\n"));

        var inspect = Run(_ => new(200, Ledger), "inspect", "--runner", "desktop", "--slot", "ws-02");
        inspect.Exit.ShouldBe(0, inspect.Output);
        inspect.Calls.ShouldBe(["GET /api/session-runners/desktop/workspace-slots"]);
        inspect.Output.ShouldContain("  state=Free");
        inspect.Output.ShouldContain("  generation=2");
        inspect.Output.ShouldNotContain("quarantine dir=", customMessage: "ws-02 has no open quarantine");

        var missing = Run(_ => new(200, Ledger), "inspect", "--runner", "desktop", "--slot", "ws-09");
        missing.Exit.ShouldBe(1, missing.Output);
        missing.Output.ShouldContain("ws-09 not in the ledger");

        var refused = Run(_ => new(409, """{"error":"workspace_slot_runner_unavailable"}"""), "list", "--runner", "desktop");
        refused.Exit.ShouldBe(1, refused.Output);
        refused.Output.ShouldContain("runner=desktop failed: HTTP 409");
    }

    [Test]
    [Arguments("released", 0)]
    [Arguments("quarantined: kept C:/slots/worktrees/ws-01.q2", 0)]
    [Arguments("not_held", 0)]
    [Arguments("deferred", 1)]
    [Arguments("unknown (workspace_slot_unavailable)", 1)]
    public void C2140_Record_posts_the_release_and_prints_the_runner_answer(string runnerRelease, int exit)
    {
        var run = Run(_ => new(200, JsonSerializer.Serialize(new { runnerRelease })), "record", "--runner", "desktop", "--slot", "ws-01",
            "--task-id", "21400000-0000-4000-8000-0000000000b1", "--generation", "3", "--reason", "stuck", "--requester", "op");
        run.Exit.ShouldBe(exit, run.Output);
        run.Calls.ShouldBe(["POST /api/session-runners/desktop/workspace-slots/ws-01/record-release"]);
        run.Output.ShouldContain("runner=desktop slot=ws-01 generation=3 task=21400000-0000-4000-8000-0000000000b1 recorded runnerRelease=" + runnerRelease);
        using var body = JsonDocument.Parse(run.Bodies.Single()!);
        body.RootElement.GetProperty("taskId").GetGuid().ShouldBe(Guid.Parse("21400000-0000-4000-8000-0000000000b1"));
        body.RootElement.GetProperty("generation").GetInt32().ShouldBe(3);
        (body.RootElement.GetProperty("reason").GetString(), body.RootElement.GetProperty("requester").GetString()).ShouldBe(("stuck", "op"));
    }

    [Test]
    [Arguments("list")]
    [Arguments("inspect")]
    [Arguments("record")]
    public void C2140_Ledger_verb_usage_errors_send_nothing(string verb)
    {
        string[] args = verb switch
        {
            "list" => ["list", "--slot", "ws-01"],
            "inspect" => ["inspect", "--runner", "desktop"],
            _ => ["record", "--runner", "desktop", "--slot", "ws-01", "--generation", "3", "--reason", "stuck"],
        };
        Should.Throw<NightlyUsageException>(() => WorkspaceSlotsOptions.Parse(args, null, null, "unused", null))
            .Message.ShouldContain("workspace_slots_target:");
    }

    private static (int Exit, string Output, string[] Calls, string?[] Bodies) Run(
        Func<RecordingOperatorHttp.Call, NightlyReportHttpResponse> answer, params string[] args)
    {
        var directory = Directory.CreateTempSubdirectory("c2140-operator-").FullName;
        try
        {
            var tokenPath = Path.Combine(directory, "operator-token");
            var token = Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();
            File.WriteAllText(tokenPath, token + "\n");
            var http = new RecordingOperatorHttp(answer);
            var output = new StringWriter();
            var options = WorkspaceSlotsOptions.Parse(args, "http://127.0.0.1:17202", "", tokenPath, "");
            var exit = WorkspaceSlots.Run(options, NightlyHost.Production(output, output), new System.IO.Abstractions.FileSystem(), http.Transport);
            http.Calls.ShouldAllBe(call => call.Headers["X-Antiphon-Operator-Token"] == token);
            output.ToString().ShouldNotContain(token, Case.Insensitive);
            return (exit, output.ToString(), http.Calls.Select(call => call.Method + " " + call.Path).ToArray(), http.Calls.Select(call => call.Body).ToArray());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
