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
    private const string Link = "5f1e0a3c-0000-4000-8000-0000000001a2";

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
            if (method == "GET" && path == "/api/asks/links")
                return new NightlyReportHttpResponse(200, uri.EndsWith("all=true", StringComparison.Ordinal)
                    ? $$"""[{"id":"{{Link}}","provider":"slack","displayName":"Lee","enabled":true,"revokedAt":"2026-12-08T10:00:00Z"}]"""
                    : $$"""[{"id":"{{Link}}","provider":"slack","displayName":"Lee","enabled":true,"revokedAt":null}]""");
            if (method == "POST" && path == "/api/asks/links/code")
                return new NightlyReportHttpResponse(200, """{"code":"ABCD2345","expiresAt":"2026-12-08T09:10:00Z","instructions":"Send /link ABCD2345."}""");
            if (method == "DELETE" && path == $"/api/asks/links/{Link}")
                return new NightlyReportHttpResponse(204, "");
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

        // GitHub #183 phase 2: chat links.
        var links = Run(http, auth, ["links"]);
        links.Exit.ShouldBe(0, links.All);
        links.Output.ShouldContain($"{Link} slack Lee [delivery on]");
        calls[^1].Uri.ShouldEndWith("/api/asks/links");
        Run(http, auth, ["links", "--all", "true"]).Output.ShouldContain("[revoked 2026-12-08T10:00:00Z]");
        calls[^1].Uri.ShouldEndWith("/api/asks/links?all=true");
        var code = Run(http, auth, ["link-code"]);
        code.Exit.ShouldBe(0, code.All);
        code.Output.ShouldContain("ABCD2345");
        (calls[^1].Method, new Uri(calls[^1].Uri).AbsolutePath).ShouldBe(("POST", "/api/asks/links/code"));
        var unlink = Run(http, auth, ["unlink", Link]);
        unlink.Exit.ShouldBe(0, unlink.All);
        (calls[^1].Method, new Uri(calls[^1].Uri).AbsolutePath).ShouldBe(("DELETE", $"/api/asks/links/{Link}"));
        Run(http, auth, ["unlink"]).Exit.ShouldBe(2, "unlink needs the link id");

        Run(http, auth, ["act", Ask]).Exit.ShouldBe(2, "act needs --text");
        Run(http, auth, ["show", "CARD-0042"]).Exit.ShouldBe(2, "an ask id is a guid");
        Run(http, auth, ["list", "--text", "x"]).Exit.ShouldBe(2);
        Run(http, auth, ["close", Ask]).Exit.ShouldBe(2);
    }

    /// <summary>GitHub #183 grill Q8: <c>asks smoke-test</c> prints each hop and exits 1 when one failed.</summary>
    [Test]
    public void Smoke_test_prints_each_hop_and_exits_one_when_a_hop_failed()
    {
        var bodies = new List<string?>();
        var receipted = true;
        NightlyReportHttp http = (method, uri, headers, body) =>
        {
            bodies.Add(body);
            if (method != "POST" || new Uri(uri).AbsolutePath != "/api/asks/smoke-test")
                return new NightlyReportHttpResponse(404, """{"title":"Not Found"}""");
            return new NightlyReportHttpResponse(200, $$"""
                {"ok":{{(receipted ? "true" : "false")}},"askId":"{{Ask}}","hops":[
                  {"name":"link","ok":true,"detail":"slack account Lee (conversation D0LEE)"},
                  {"name":"receipt","ok":{{(receipted ? "true" : "false")}},"detail":"{{(receipted ? "The gateway posted it" : "No delivery receipt from the gateway")}}"}]}
                """);
        };
        var auth = new ReviewApiAuth();

        var passed = Run(http, auth, ["smoke-test", "--wait", "5"]);
        passed.Exit.ShouldBe(0, passed.All);
        passed.Output.ShouldContain("[ok]   link: slack account Lee (conversation D0LEE)");
        passed.Output.ShouldContain("smoke test passed");
        ((int)JsonNode.Parse(bodies[^1]!)!["waitSeconds"]!).ShouldBe(5);

        receipted = false;
        var failed = Run(http, auth, ["smoke-test"]);
        failed.Exit.ShouldBe(1, failed.All);
        failed.Output.ShouldContain("[FAIL] receipt: No delivery receipt from the gateway");
        failed.Output.ShouldContain("smoke test failed");
        Run(http, auth, ["smoke-test", "--wait", "500"]).Exit.ShouldBe(2, "at most 120 seconds");
        Run(http, auth, ["smoke-test", "--text", "x"]).Exit.ShouldBe(2);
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
