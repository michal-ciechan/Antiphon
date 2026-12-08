using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// GitHub #183: <c>scripts/antiphon asks list|show|act|reply</c> (Antiphon.Nightly.AsksCli) in process against a fake asks API:
/// list prints each ask with the commands you can take; show prints the body, recipients, actions and thread; act sends the
/// command as typed (with the channel and version) and prints the reply; a refused act is exit 1 with the server's detail (who
/// can act); reply posts an agent's answer; the BYOA key goes as a header; usage errors are exit 2. The source stays ASCII.
/// </summary>
[Category("Unit")]
public sealed class AsksCommandTests
{
    private const string Ask = "5f1e0a3c-0000-4000-8000-000000000183";

    private const string OpenAsk = $$"""
        {"id":"{{Ask}}","version":2,"kind":"review-gate","subject":{"kind":"review-gate","id":"g1","link":"/reviews/r1"},
         "title":"acme/widgets#7: approval gate - Lease","body":"Why a person is needed","state":"Open","canAct":true,
         "actions":[{"id":"accept","label":"Accept","command":"/accept"},{"id":"reject","label":"Reject","command":"/reject <reason>"}],
         "recipients":[{"login":"lee","reason":"started the review"}],
         "thread":[{"seq":1,"at":"2026-12-08T09:00:00Z","author":"antiphon","kind":"note","text":"Opened","pending":false},
                   {"seq":2,"at":"2026-12-08T09:01:00Z","author":"lee","kind":"prompt","text":"/explain","pending":true}]}
        """;

    [Test]
    public void List_show_act_and_reply_talk_to_the_asks_routes()
    {
        File.ReadAllBytes(Path.Combine(Antiphon.Tests.Application.DelegateScriptRunner.RepoRoot, "scripts", "lib", "Antiphon.Nightly", "AsksCli.cs"))
            .ShouldAllBe(b => b < 128);
        var calls = new List<(string Method, string Uri, string? Body, IReadOnlyDictionary<string, string> Headers)>();
        NightlyReportHttp http = (method, uri, headers, body) =>
        {
            calls.Add((method, uri, body, headers));
            var path = new Uri(uri).AbsolutePath;
            if (method == "GET" && path == "/api/asks")
                return new NightlyReportHttpResponse(200, $"[{OpenAsk}]");
            if (method == "GET" && path == $"/api/asks/{Ask}")
                return new NightlyReportHttpResponse(200, OpenAsk);
            if (method == "POST" && path == $"/api/asks/{Ask}/act")
                return body!.Contains("/reject", StringComparison.Ordinal)
                    ? new NightlyReportHttpResponse(409, """{"title":"Conflict","detail":"Already answered by lee at 2026-12-08 09:05 UTC.","code":"ask_already_answered"}""")
                    : new NightlyReportHttpResponse(200, $$$"""{"applied":true,"reply":"Gate approved by lee; the run continues.","ask":{"id":"{{{Ask}}}","state":"Answered","kind":"review-gate","title":"t","answeredBy":"lee","answerActionId":"accept","canAct":false}}""");
            if (method == "POST" && path == $"/api/asks/{Ask}/reply")
                return new NightlyReportHttpResponse(200, OpenAsk);
            return new NightlyReportHttpResponse(404, """{"title":"Not Found"}""");
        };
        var auth = new ReviewApiAuth { ApiKey = "ak_test" };

        var list = Run(http, auth, ["list", "--state", "open"]);
        list.Exit.ShouldBe(0, list.All);
        list.Output.ShouldContain($"{Ask} [Open] review-gate: acme/widgets#7: approval gate - Lease  /accept /reject");
        calls[0].Uri.ShouldEndWith("/api/asks?state=open");
        calls[0].Headers[ReviewApiAuth.ApiKeyHeader].ShouldBe("ak_test");

        var show = Run(http, auth, ["show", Ask]);
        show.Exit.ShouldBe(0, show.All);
        show.Output.ShouldContain("subject: review-gate http://127.0.0.1:17202/reviews/r1");
        show.Output.ShouldContain("asked: lee (started the review)");
        show.Output.ShouldContain("  /reject <reason>  Reject");
        show.Output.ShouldContain("lee prompt: /explain  (waiting for the agent)");

        var act = Run(http, auth, ["act", Ask, "--text", "/accept", "--version", "2"]);
        act.Exit.ShouldBe(0, act.All);
        act.Output.ShouldContain("Gate approved by lee; the run continues.");
        act.Output.ShouldContain("[Answered] review-gate: t (answered by lee: accept)");
        var sent = JsonNode.Parse(calls[^1].Body!)!;
        ((string)sent["text"]!, (string)sent["channel"]!, (int)sent["version"]!).ShouldBe(("/accept", "cli", 2));

        var refused = Run(http, auth, ["act", Ask, "--text", "/reject too late"]);
        refused.Exit.ShouldBe(1);
        refused.Error.ShouldContain("Already answered by lee at 2026-12-08 09:05 UTC.");

        var reply = Run(http, auth, ["reply", Ask, "--text", "Because the contract changes."]);
        reply.Exit.ShouldBe(0, reply.All);
        ((string)JsonNode.Parse(calls[^1].Body!)!["text"]!).ShouldBe("Because the contract changes.");

        Run(http, auth, ["act", Ask]).Exit.ShouldBe(2, "act needs --text");
        Run(http, auth, ["show", "CARD-0042"]).Exit.ShouldBe(2, "an ask id is a guid");
        Run(http, auth, ["list", "--text", "x"]).Exit.ShouldBe(2);
        Run(http, auth, ["close", Ask]).Exit.ShouldBe(2);
    }

    private static BoardCommandRun.Result Run(NightlyReportHttp http, ReviewApiAuth auth, string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        try
        {
            var options = AsksCliOptions.Parse(args, CardCommandRun.Api, auth);
            var exit = AsksCli.Run(options, CardCommandRun.Host(output, error), http);
            return new BoardCommandRun.Result(exit, output.ToString(), error.ToString());
        }
        catch (NightlyUsageException e)
        {
            error.WriteLine("usage: " + e.Message);
            return new BoardCommandRun.Result(2, output.ToString(), error.ToString());
        }
    }
}
