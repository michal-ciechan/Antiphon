using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string LaneSettings = "src/Orders/appsettings.json";

    private static string LaneJson(string linger) =>
        "{\n  \"Kafka\": {\n    \"Consumer\": {\n      \"FetchMaxBytes\": 1048576,\n      \"LingerMs\": " + linger + "\n    }\n  }\n}\n";

    /// <summary>
    /// GitHub #365, the issue's case: Kafka client tuning in an <c>appsettings</c> JSON file, explained by a simple-change rule with a
    /// per-key bound (<c>KeyBounds</c>) and a lane (<c>Checks</c>). <c>clean</c>: the run skips categorise, select takes the lane's
    /// check with no question, the reviewer passes it and the bot approves. <c>finding</c>: the lane check's major finding waits for a
    /// fix. <c>missing-check</c>: a lane check that is not in the catalogue takes the normal review. <c>out-of-bounds</c>: a value
    /// outside its bound takes the normal review, and a person must approve (<c>OnPatternMismatch: human</c>).
    /// </summary>
    [Test]
    [Arguments(36511, "clean")]
    [Arguments(36512, "finding")]
    [Arguments(36513, "missing-check")]
    [Arguments(36514, "out-of-bounds")]
    public async Task A_simple_change_with_a_lane_is_reviewed_by_its_checks_only(int number, string variant)
    {
        var repo = $"acme/kafka-lane-{variant}";
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        policy.Repos[repo] = new()
        {
            SimpleChange =
            [
                new()
                {
                    Id = "kafka-client-tuning",
                    Files = ["**/appsettings*.json"],
                    KeyBounds = [new() { Key = "**.Kafka.**.LingerMs", Min = 0, Max = 1000, MaxFactor = 10 }],
                    OnPatternMismatch = "human",
                    Checks = [variant == "missing-check" ? "kafka-values" : "SEED-0001"],
                },
            ],
        };
        var (baseSha, headSha) = ShasFor(number);
        var linger = variant == "out-of-bounds" ? "5000" : "200";
        var pr = factory.Host.Open(number, "Tune the consumer linger", "dana", baseSha, headSha,
            [new(LaneSettings, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{LaneSettings} b/{LaneSettings}\n--- a/{LaneSettings}\n+++ b/{LaneSettings}\n@@ -4,2 +4,2 @@\n"
            + $"       \"FetchMaxBytes\": 1048576,\n-      \"LingerMs\": 50\n+      \"LingerMs\": {linger}\n");
        factory.Host.FileContents[(baseSha, LaneSettings)] = LaneJson("50");
        factory.Host.FileContents[(headSha, LaneSettings)] = LaneJson(linger);
        factory.Decisions.Categorise(externalContract: 0.1);
        // A selector question would leave SEED-0001 out (p 0.05): a lane selects it with no question.
        Applies(0.05, 0.05, 0.05, 0.05);
        if (variant == "finding")
            factory.Reviewer.Script(number, 1, "correctness", new ScriptedFinding("SEED-0001", "major", 0.9, LaneSettings, "\"LingerMs\": 200",
                "A linger of 200 ms delays every send", "Producers now wait up to 200 ms to fill a batch."));
        using var client = factory.CreateClient();
        try
        {
            var id = await StartAsync(client, repo, number);
            switch (variant)
            {
                case "clean":
                {
                    var run = await WaitForGateAsync(client, id, "MergeGate");
                    Outcomes(run, 1).Take(19).ShouldBe(
                    [
                        ("intake", "Succeeded", null), ("delta", "Succeeded", "full"), ("fix-verify", "Skipped", null), ("thread-verdicts", "Skipped", null),
                        ("conventions", "Succeeded", null), ("regex-checks", "Succeeded", null), ("simple-change", "Succeeded", "lane"), ("select", "Succeeded", null),
                        ("context-plan", "Skipped", null), ("group", "Succeeded", null), ("packs", "Succeeded", null), ("review", "Succeeded", null),
                        ("collate", "Succeeded", null), ("verify", "Succeeded", null), ("publish", "Succeeded", null), ("route", "Succeeded", "clean"),
                        ("needs-human-approval", "Succeeded", "no"), ("await-checks", "Succeeded", "checks-passed"), ("bot-approve", "Succeeded", null),
                    ]);
                    Node(run, 1, "simple-change").GetProperty("summary").GetString()!
                        .ShouldStartWith($"simple-change lane: kafka-client-tuning (1 files; checks SEED-0001; policy: Review:Policy:Repos:{repo})");
                    var select = Node(run, 1, "select");
                    select.GetProperty("summary").GetString()!
                        .ShouldContain("the simple-change lane (kafka-client-tuning) selected 1 with no question: SEED-0001");
                    select.GetProperty("provider").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null, "no selector question was asked");
                    Reviewers(run, 1).ShouldBe(["correctness"]);
                    pr.Read(p => p.Approvals.ToList()).ShouldBe([headSha]);
                    break;
                }
                case "finding":
                {
                    var run = await WaitForAsync(client, id, "AwaitingFixes");
                    Outcomes(run, 1).Select(o => o.Node).ShouldNotContain("categorise");
                    Node(run, 1, "route").GetProperty("outcome").GetString().ShouldBe("findings");
                    var finding = (await FindingsAsync(client, id)).Values.ShouldHaveSingleItem();
                    finding.GetProperty("checkId").GetString().ShouldBe("SEED-0001");
                    finding.GetProperty("severity").GetString().ShouldBe("Major");
                    pr.Read(p => p.Approvals.Count).ShouldBe(0);
                    break;
                }
                case "missing-check":
                {
                    var run = await WaitForGateAsync(client, id, "ApprovalGate");
                    var simple = Node(run, 1, "simple-change");
                    simple.GetProperty("outcome").GetString().ShouldBe("normal");
                    simple.GetProperty("summary").GetString()!.ShouldStartWith(
                        "simple-change kafka-client-tuning names lane checks that are not active checks (kafka-values): the normal review");
                    Node(run, 1, "categorise").GetProperty("status").GetString().ShouldBe("Succeeded");
                    break;
                }
                default:
                {
                    var run = await WaitForGateAsync(client, id, "ApprovalGate");
                    var simple = Node(run, 1, "simple-change");
                    simple.GetProperty("outcome").GetString().ShouldBe("normal");
                    simple.GetProperty("summary").GetString()!.ShouldContain("key Kafka.Consumer.LingerMs value '5000' is outside 0..1000 (KeyBounds)");
                    OpenGate(run, "ApprovalGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ShouldContain(
                        $"simple-change kafka-client-tuning: value '5000' of Kafka.Consumer.LingerMs in {LaneSettings} is outside 0..1000 (OnPatternMismatch: human)");
                    break;
                }
            }
        }
        finally
        {
            policy.Repos.Remove(repo);
        }
    }
}
