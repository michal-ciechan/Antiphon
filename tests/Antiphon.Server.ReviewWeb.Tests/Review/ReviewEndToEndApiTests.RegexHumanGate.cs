using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string KafkaRepo = "acme/kafka-clients";

    private const string KafkaConfig = "config/kafka.yaml";

    /// <summary>
    /// GitHub #365: a repo <c>kind: regex</c> check for a semantic Kafka setting, at severity major. With <c>requiresHuman: true</c> its
    /// finding asks for a person, so the run goes to the approval gate and does not wait in await-fixes; without it the finding blocks
    /// for a fix as before.
    /// </summary>
    [Test]
    [Arguments(36501, true)]
    [Arguments(36502, false)]
    public async Task A_requires_human_regex_finding_goes_to_the_human_gate_not_await_fixes(int number, bool requiresHuman)
    {
        var (baseSha, headSha) = ShasFor(number);
        factory.Host.Open(number, "Turn on auto commit", "dana", baseSha, headSha,
            [new(KafkaConfig, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{KafkaConfig} b/{KafkaConfig}\n--- a/{KafkaConfig}\n+++ b/{KafkaConfig}\n@@ -1,3 +1,3 @@\n consumer:\n-  enableAutoCommit: false\n+  enableAutoCommit: true\n   group: orders\n");
        factory.Host.FileContents[(baseSha, $"{ReviewCheckCatalogue.RepoChecksDirectory}/kafka-semantic.md")] = $"""
            ---
            id: kafka-semantic
            title: Semantic Kafka setting changed
            severity: major
            kind: regex
            pattern: 'enableAutoCommit'
            requiresHuman: {(requiresHuman ? "true" : "false")}
            triggers:
              globs: ["**/*.yaml"]
            ---
            # @humans: Why this check exists
            A person decides semantic Kafka settings.
            """;
        factory.Host.FileContents[(baseSha, KafkaConfig)] = "consumer:\n  enableAutoCommit: false\n  group: orders\n";
        factory.Host.FileContents[(headSha, KafkaConfig)] = "consumer:\n  enableAutoCommit: true\n  group: orders\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(0.1, 0.1, 0.1, 0.1);
        using var client = factory.CreateClient();
        // The repo checks folder is listed only from a host that reads files.
        var capabilities = factory.Host.Capabilities;
        factory.Host.Capabilities = capabilities with { CanReadFiles = true };
        try
        {
            await AssertHumanGateAsync(client, number, requiresHuman);
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }

    private static async Task AssertHumanGateAsync(HttpClient client, int number, bool requiresHuman)
    {
        var id = await StartAsync(client, KafkaRepo, number);

        var run = requiresHuman ? await WaitForGateAsync(client, id, "ApprovalGate") : await WaitForAsync(client, id, "AwaitingFixes");
        var finding = (await FindingsAsync(client, id)).Values.Single(f => f.GetProperty("checkId").GetString() == "kafka-semantic");
        finding.GetProperty("severity").GetString().ShouldBe("Major");
        var flags = finding.GetProperty("flags").EnumerateArray().Select(f => f.GetString()).ToList();
        var route = Node(run, 1, "route");
        if (requiresHuman)
        {
            flags.ShouldContain(ReviewRoundsPolicy.HumanGateFlag);
            route.GetProperty("outcome").GetString().ShouldBe("clean");
            route.GetProperty("summary").GetString()!.ShouldStartWith("Round 1: 0 open findings above the bar");
            Node(run, 1, "needs-human-approval").GetProperty("outcome").GetString().ShouldBe("yes");
            OpenGate(run, "ApprovalGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString())
                .ShouldContain("check kafka-semantic requires a human");
            finding.GetProperty("placementReason").GetString()!.ShouldContain("Not blocking: its regex check requires a human");
            Outcomes(run, 1).Select(o => o.Node).ShouldNotContain("await-fixes");
        }
        else
        {
            flags.ShouldNotContain(ReviewRoundsPolicy.HumanGateFlag);
            route.GetProperty("outcome").GetString().ShouldBe("findings");
        }
    }
}
