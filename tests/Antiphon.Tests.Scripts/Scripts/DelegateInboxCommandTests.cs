using System.Text.Json;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2719 items 1 and 2 at the command line. create says plainly when notes to the caller's own
/// session are withheld and names what works instead; inbox prints the caller's held notes oldest
/// first and acknowledges them only after they were printed.
/// </summary>
[Category("Unit")]
public sealed class DelegateInboxCommandTests
{
    private const string First = "aaaaaaaa-0000-0000-0000-000000000001";
    private const string Second = "aaaaaaaa-0000-0000-0000-000000000002";

    [Test]
    public void Create_with_withheld_caller_notes_says_the_report_will_not_be_typed()
    {
        var http = new RecordingOperatorHttp(_ => new NightlyReportHttpResponse(200,
            DelegateCommandRun.Created(""","callerNotesWithheld":"Claude dialog observation unavailable: adopted session" """)));
        var run = DelegateCommandRun.Run(http.Transport, ["create", "--role", "Plan", "--goal", "x"]);

        run.Exit.ShouldBe(0, run.All);
        run.Output.ShouldNotContain("will arrive in your session");
        run.Output.ShouldContain("queued task 11111111 (worker plan on High) - its report will NOT be typed into your session:"
            + " notes to it are withheld (Claude dialog observation unavailable: adopted session)");
        run.Output.ShouldContain("  collect it with: scripts/antiphon delegate inbox (your held notes, nothing typed),"
            + " delegate watch 11111111, or delegate status 11111111");

        var plain = new RecordingOperatorHttp(_ => new NightlyReportHttpResponse(200, DelegateCommandRun.Created()));
        DelegateCommandRun.Run(plain.Transport, ["create", "--role", "Plan", "--goal", "x"]).Output
            .ShouldContain(" - its report will arrive in your session");
    }

    [Test]
    public void Inbox_prints_oldest_first_then_acknowledges_what_it_printed()
    {
        var http = new RecordingOperatorHttp(call => call.Path switch
        {
            "/api/agent-tasks/caller-notes/collect" => new NightlyReportHttpResponse(200, $$"""
                {"sessionId":"bbbbbbbb-0000-0000-0000-000000000000","remaining":3,
                 "withholdReason":"Claude dialog observation unavailable: adopted session","leaseUntil":"2026-12-24T13:12:00Z",
                 "notes":[
                  {"id":"{{First}}","sequence":41,"body":"[task 276926c0 done] plan\n\nreport one","createdAt":"2026-12-24T11:22:52Z","origin":"Delegation"},
                  {"id":"{{Second}}","sequence":42,"body":"[check 50a2affe] working","createdAt":"2026-12-24T11:26:15Z","origin":"System"}]}
                """),
            "/api/agent-tasks/caller-notes/ack" => new NightlyReportHttpResponse(200,
                $$"""{"received":["{{First}}"],"notTaken":["{{Second}}"]}"""),
            _ => new NightlyReportHttpResponse(404, "{}"),
        });

        var run = DelegateCommandRun.Run(http.Transport, ["inbox", "--limit", "2"], DelegateCommandRun.Environment("task-token"));

        run.Exit.ShouldBe(0, run.All);
        http.Calls.Select(c => (c.Method, c.Path)).ShouldBe([
            ("POST", "/api/agent-tasks/caller-notes/collect"), ("POST", "/api/agent-tasks/caller-notes/ack")]);
        http.Calls.ShouldAllBe(c => c.Headers["X-Antiphon-Task-Token"] == "task-token");
        JsonDocument.Parse(http.Calls[0].Body!).RootElement.GetProperty("limit").GetInt32().ShouldBe(2);
        JsonDocument.Parse(http.Calls[1].Body!).RootElement.GetProperty("ids").EnumerateArray()
            .Select(e => e.GetString()).ShouldBe([First, Second]);
        JsonDocument.Parse(http.Calls[1].Body!).RootElement.GetProperty("leaseUntil").GetString()
            .ShouldBe("2026-12-24T13:12:00Z", "the ack names the page whose lease handed the notes out");
        var text = run.Output.Replace("\r\n", "\n");
        text.ShouldContain("Held notes for this session, oldest first (notes to it are withheld: Claude dialog observation unavailable: adopted session):");
        text.IndexOf("report one", StringComparison.Ordinal).ShouldBeLessThan(text.IndexOf("[check 50a2affe] working", StringComparison.Ordinal));
        text.ShouldContain("=== note 1 of 2: seq 41, Delegation, queued 2026-12-24T11:22:52Z ===\n[task 276926c0 done] plan\n\nreport one\n");
        text.ShouldContain("=== end of held notes ===");
        text.ShouldContain("Marked 1 note(s) received. 1 was not taken (typed meanwhile, canceled, or collected again after its lease ran out)"
            + " and stays with the queue.");
        text.ShouldContain("3 more pending: run scripts/antiphon delegate inbox again.");
        text.IndexOf("=== end of held notes ===", StringComparison.Ordinal)
            .ShouldBeLessThan(text.IndexOf("Marked 1", StringComparison.Ordinal));
    }

    [Test]
    public void Inbox_with_nothing_held_and_a_failed_ack_say_so()
    {
        var empty = new RecordingOperatorHttp(_ => new NightlyReportHttpResponse(200,
            """{"sessionId":"bbbbbbbb-0000-0000-0000-000000000000","remaining":0,"withholdReason":null,"leaseUntil":null,"notes":[]}"""));
        var none = DelegateCommandRun.Run(empty.Transport, ["inbox"], DelegateCommandRun.Environment("task-token"));
        none.Exit.ShouldBe(0, none.All);
        none.Output.Trim().ShouldBe("No held notes for this session.");
        empty.Calls.ShouldHaveSingleItem();
        JsonDocument.Parse(empty.Calls[0].Body!).RootElement.GetProperty("limit").GetInt32().ShouldBe(10);

        var failing = new RecordingOperatorHttp(call => call.Path.EndsWith("/collect", StringComparison.Ordinal)
            ? new NightlyReportHttpResponse(200, $$"""
                {"sessionId":"bbbbbbbb-0000-0000-0000-000000000000","remaining":0,"withholdReason":null,"leaseUntil":"2026-12-24T13:12:00Z",
                 "notes":[{"id":"{{First}}","sequence":7,"body":"only note","createdAt":"2026-12-24T11:22:52Z","origin":"Delegation"}]}
                """)
            : new NightlyReportHttpResponse(500, """{"title":"boom"}"""));
        var failed = DelegateCommandRun.Run(failing.Transport, ["inbox"], DelegateCommandRun.Environment("task-token"));
        failed.Exit.ShouldBe(1, failed.All);
        failed.Output.ShouldContain("only note");
        failed.Error.ShouldContain("NOT marked received");

        var usage = DelegateCommandRun.Run(empty.Transport, ["inbox", "--limit", "0"]);
        usage.Exit.ShouldBe(2, usage.All);
        usage.Error.ShouldContain("--limit must be from 1 to 50");
    }
}
