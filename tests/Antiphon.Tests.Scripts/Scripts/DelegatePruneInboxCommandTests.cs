using System.Text.Json;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>CARD-2878 at the command line: the counts first, then the cancellation of exactly those notes.</summary>
[Category("Unit")]
public sealed class DelegatePruneInboxCommandTests
{
    private const string Session = "bbbbbbbb-0000-0000-0000-000000000000";
    private const string Answer = """
        {"sessionId":"bbbbbbbb-0000-0000-0000-000000000000","olderThanHours":24,"include":["Ui"],"count":3,
         "oldest":"2026-12-14T08:00:00Z","newest":"2026-12-27T08:00:00Z",
         "kinds":[{"kind":"Check","count":2,"ages":{"1to7d":1,"7to30d":1}},{"kind":"System","count":1,"ages":{"1to7d":1}}],
         "kept":{"Channel":4,"attempted":1},"confirm":"63.7.abc","canceledAt":null}
        """;

    [Test]
    public void The_preview_prints_counts_and_the_command_that_cancels_them()
    {
        var http = new RecordingOperatorHttp(_ => new NightlyReportHttpResponse(200, Answer));
        var run = DelegateCommandRun.Run(http.Transport, ["prune-inbox", "--older-than-hours", "24", "--include", "Ui"], Own());

        run.Exit.ShouldBe(0, run.All);
        var call = http.Calls.ShouldHaveSingleItem();
        (call.Method, call.Path, call.Headers["X-Antiphon-Task-Token"]).ShouldBe(("POST", $"/api/sessions/{Session}/messages/prune", "task-token"));
        call.Headers.ShouldNotContainKey("X-Antiphon-Operator-Token");
        JsonDocument.Parse(call.Body!).RootElement.GetRawText().ShouldBe("""{"olderThanHours":24,"include":["Ui"]}""");
        run.Output.Replace("\r\n", "\n").ShouldBe($"""
            3 stale note(s) never typed into session {Session}, older than 24 h, from 2026-12-14T08:00:00Z to 2026-12-27T08:00:00Z:
              Check: 2 (1to7d 1, 7to30d 1)
              System: 1 (1to7d 1)
              stay: Channel 4, attempted 1
            Nothing was canceled. To cancel exactly these, repeat the command with: --confirm 63.7.abc --reason "why"

            """);
    }

    [Test]
    [Arguments(200, false, 0, "Canceled 3 note(s) of session")]
    [Arguments(200, true, 0, "These 3 note(s) were already canceled at 2026-12-29T10:00:00Z.")]
    [Arguments(409, false, 1, "run prune-inbox without --confirm and --reason to see what is waiting now")]
    public void The_confirmation_is_sent_back_and_its_result_told(int status, bool already, int exit, string told)
    {
        var http = new RecordingOperatorHttp(_ => new NightlyReportHttpResponse(status, status == 409
            ? """{"code":"queue_prune_changed","detail":"The waiting notes changed since the preview."}"""
            : $$"""{"count":3,"canceledAt":"2026-12-29T10:00:00Z","alreadyDone":{{(already ? "true" : "false")}}}"""));
        var run = DelegateCommandRun.Run(http.Transport, ["prune-inbox", "--confirm", "63.7.abc", "--reason", "stale"], Own());

        run.Exit.ShouldBe(exit, run.All);
        run.All.ShouldContain(told);
        JsonDocument.Parse(http.Calls.ShouldHaveSingleItem().Body!).RootElement.GetRawText().ShouldBe("""{"confirm":"63.7.abc","reason":"stale"}""");
    }

    [Test]
    public void Another_session_needs_the_operator_token_and_wrong_use_sends_nothing()
    {
        var http = new RecordingOperatorHttp(_ => new NightlyReportHttpResponse(200, Answer));
        foreach (var (args, told) in new (string[], string)[]
                 {
                     (["--session", Session], "operator_token_unavailable"), (["--session", "x"], "--session must be a GUID"),
                     (["--confirm", "63.7.abc"], "--confirm and --reason go together"),
                 })
        {
            var refused = DelegateCommandRun.Run(http.Transport, ["prune-inbox", .. args], Own());
            refused.Exit.ShouldBe(2, refused.All);
            refused.Error.ShouldContain(told);
        }
        DelegateCommandRun.Run(http.Transport, ["prune-inbox"]).Error.ShouldContain("No session");
        http.Calls.ShouldBeEmpty();
    }

    private static DelegateCliEnvironment Own() => new()
    {
        Api = DelegateCommandRun.Api, TaskToken = "task-token", SessionId = Session,
        OperatorTokenFile = Path.Combine(DelegateCommandRun.WorkingDirectory, "no-operator-token"),
        WorkingDirectory = DelegateCommandRun.WorkingDirectory,
    };
}
