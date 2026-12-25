using System.IO.Abstractions.TestingHelpers;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// GitHub #182: <c>scripts/antiphon card grill start|status|patch</c> (Antiphon.Nightly.CardGrillCli) in process against a fake
/// card grill API: start sends the topic, people and round-1 patch and prints the page link; status prints each person's
/// answer and the disputes; patch posts the file as is and prints the server's one line; a refused patch is exit 1 with the
/// server's detail; usage errors are exit 2. The source stays ASCII.
/// </summary>
[Category("Unit")]
public sealed class CardGrillCommandTests
{
    private const string Session = "5f1e0a3c-0000-4000-8000-000000000001";

    [Test]
    public void Start_status_and_patch_talk_to_the_grill_routes()
    {
        File.ReadAllBytes(Path.Combine(Antiphon.Tests.Application.DelegateScriptRunner.RepoRoot, "scripts", "lib", "Antiphon.Nightly", "CardGrillCli.cs"))
            .ShouldAllBe(b => b < 128);
        var calls = new List<(string Method, string Uri, string? Body)>();
        NightlyReportHttp http = (method, uri, headers, body) =>
        {
            calls.Add((method, uri, body));
            var path = new Uri(uri).AbsolutePath;
            if (method == "POST" && path == "/api/cards/CARD-0042/grill")
                return new NightlyReportHttpResponse(201, $$"""{"sessionId":"{{Session}}","cardIdentifier":"CARD-0042","pageUrl":"/api/cards/c/grill/{{Session}}/page","summary":{"questions":2},"agentNotified":false}""");
            if (method == "GET" && path == $"/api/cards/CARD-0042/grill/{Session}")
                return new NightlyReportHttpResponse(200, $$"""
                    {"session":{"id":"{{Session}}","topic":"Drafts","owner":"agent-bot","decider":"carol","questions":2,"open":1,"answered":1,"disputed":1,"queued":0,"pageUrl":"/p"},
                     "agentAttached":true,
                     "questions":[{"id":"q1","status":"reopened","title":"Where?","disputed":true,"answers":[{"by":"alice","label":"A: Postgres"},{"by":"bob","label":"B: Files","note":"diffs"}]},
                                  {"id":"q3","status":"answered","title":"Who edits?","decisionLabel":"A: Owner","settledBy":"alice","answers":[{"by":"alice","label":"A: Owner"}]}]}
                    """);
            if (method == "POST" && path == $"/api/cards/CARD-0042/grill/{Session}/patch")
                return body!.Contains("q9", StringComparison.Ordinal)
                    ? new NightlyReportHttpResponse(400, """{"title":"Bad Request","detail":"patch rejected (state unchanged): no question \"q9\" in state.json","code":"grill_patch_rejected"}""")
                    : new NightlyReportHttpResponse(200, """{"ok":true,"questions":3,"open":1,"handled":4,"bytes":2100}""");
            return new NightlyReportHttpResponse(404, """{"title":"Not Found"}""");
        };
        var files = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [MockUnixSupport.Path(@"C:\work\round1.json")] = new("""{"questions":[{"id":"q1","round":1,"title":"Where?","rec":{"option":"A"}}]}"""),
            [MockUnixSupport.Path(@"C:\work\patch.json")] = new("""{"agent":{"status":"waiting","handled":4}}"""),
            [MockUnixSupport.Path(@"C:\work\bad.json")] = new("""{"questions":[{"id":"q9","status":"open"}]}"""),
        });

        var start = Run(http, files, ["start", "CARD-0042", "--topic", "Drafts", "--people", "alice, bob", "--decider", "carol", "--patch-file", MockUnixSupport.Path(@"C:\work\round1.json")]);
        start.Exit.ShouldBe(0, start.All);
        start.Output.ShouldContain($"grill {Session} on CARD-0042: http://127.0.0.1:17202/api/cards/c/grill/{Session}/page");
        start.Output.ShouldContain("2 questions; queued for the card's agent (none attached)");
        var sent = JsonNode.Parse(calls[0].Body!)!;
        ((string)sent["topic"]!).ShouldBe("Drafts");
        sent["people"]!.AsArray().Select(p => (string)p!).ShouldBe(["alice", "bob"]);
        ((string)sent["patch"]!["questions"]![0]!["id"]!).ShouldBe("q1");
        calls[0].Uri.ShouldContain("?cwd=");

        var status = Run(http, files, ["status", "CARD-0042", "--session", Session]);
        status.Exit.ShouldBe(0, status.All);
        status.Output.ShouldContain("disputed=1");
        status.Output.ShouldContain("q1 [reopened] Where?  DISPUTED");
        status.Output.ShouldContain("    bob: B: Files (diffs)");
        status.Output.ShouldContain("q3 [answered] Who edits? -> A: Owner (alice)");

        var patched = Run(http, files, ["patch", "CARD-0042", "--session", Session, "--file", MockUnixSupport.Path(@"C:\work\patch.json")]);
        patched.Exit.ShouldBe(0, patched.All);
        patched.Output.Trim().ShouldBe("""{"ok":true,"questions":3,"open":1,"handled":4,"bytes":2100}""");
        calls[^1].Body.ShouldBe("""{"agent":{"status":"waiting","handled":4}}""", "the patch file goes as is");

        var refused = Run(http, files, ["patch", "CARD-0042", "--session", Session, "--file", MockUnixSupport.Path(@"C:\work\bad.json")]);
        refused.Exit.ShouldBe(1);
        refused.Error.ShouldContain("no question \"q9\"");

        Run(http, files, ["patch", "CARD-0042", "--file", MockUnixSupport.Path(@"C:\work\patch.json")]).Exit.ShouldBe(2, "patch needs --session");
        Run(http, files, ["start", "CARD-0042"]).Exit.ShouldBe(2, "start needs --topic");
        Run(http, files, ["ask", "CARD-0042"]).Exit.ShouldBe(2);
    }

    private static BoardCommandRun.Result Run(NightlyReportHttp http, MockFileSystem files, string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        try
        {
            var options = CardGrillCliOptions.Parse(args, CardCommandRun.Api, null, MockUnixSupport.Path(@"C:\work"));
            var exit = CardGrillCli.Run(options, CardCommandRun.Host(output, error), files, http);
            return new BoardCommandRun.Result(exit, output.ToString(), error.ToString());
        }
        catch (NightlyUsageException e)
        {
            error.WriteLine("usage: " + e.Message);
            return new BoardCommandRun.Result(2, output.ToString(), error.ToString());
        }
    }
}
