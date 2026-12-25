using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #381: <c>OutOfDiffFindings</c> on a whole run with one blocker outside the diff.</summary>
public partial class ReviewEndToEndApiTests
{
    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    private IDisposable OutOfDiffMode(string? mode, string? atLeast = null)
    {
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var prior = (policy.OutOfDiffFindings, policy.OutOfDiffBlockAtLeast);
        (policy.OutOfDiffFindings, policy.OutOfDiffBlockAtLeast) = (mode, atLeast);
        return new Restore(() => (policy.OutOfDiffFindings, policy.OutOfDiffBlockAtLeast) = prior);
    }

    [Test]
    [Arguments(null, 0.90, "approves", 381001)]
    [Arguments("block", 0.90, "blocks", 381002)]
    [Arguments("blockersGate", 0.90, "asks", 381003)]
    [Arguments("advice", 0.90, "approves", 381004)]
    [Arguments("block", 0.08, "approves", 381006)]
    [Arguments("blockersGate", 0.08, "approves", 381007)]
    [Arguments("advice", 0.08, "approves", 381008)]
    public async Task A_blocker_outside_the_diff_blocks_asks_a_person_or_is_advice(string? mode, double worth, string expected, int number)
    {
        var head = ScopeSha(number);
        var pr = factory.Host.Open(number, "Release the lease", "dana", BaseSha, head, Files, Diff);
        Report[] reports = [new(new("SEED-0001", "blocker", 0.95, Endpoint, "ReadPage();", "Page count overflows", "Check the size."), 0.90, worth)];
        await WithOutsideAsync(number, 1, "rules", reports, new() { [Endpoint] = "ReadPage();\n" }, async client =>
        {
            var id = await StartAsync(client, ScopeRepo, number);
            var round = await ReadScopeAsync(client, id, 1, pr, reports);
            round.Collate.Candidates.Single().InDiff.ShouldBeFalse();
            var blocker = round.Findings.Single();
            blocker.Flags.Contains(ScopeFlag).ShouldBe(expected == "approves");
            blocker.Flags.Contains("out-of-diff-gate").ShouldBe(expected == "asks");
            round.CheckRoute(pr, expected == "blocks" ? [blocker.Key] : []);
            switch (expected)
            {
                case "blocks":
                    await WaitForAsync(client, id, "AwaitingFixes");
                    pr.Read(p => p.Approvals.Count).ShouldBe(0);
                    break;
                case "asks":
                    var asked = OpenGate(await WaitForGateAsync(client, id, "ApprovalGate"), "ApprovalGate");
                    Reasons(asked).ShouldContain($"a blocker outside the diff needs a person's decision ({blocker.Key}, OutOfDiffFindings)");
                    pr.Read(p => p.Approvals.Count).ShouldBe(0, "the bot does not approve");
                    pr.Status("antiphon/approval", head).ShouldNotBeNull().State.ShouldBe(CodeHostStatusState.Pending);
                    (await FindingsAsync(client, id))[blocker.Key].GetProperty("placementReason").GetString().ShouldContain("a person decides it at the human gate");
                    break;
                default:
                    if (worth < 0.5)
                        AdviceOnly(blocker, round.Receipt, "low worth 0.08");
                    else
                    {
                        // Linked to the change: it keeps the thread ProxyAnchor gives it, which says it is advice.
                        round.Receipt.Review.Comments.Single().Body.ShouldContain("_Advice: it is outside this PR's diff and does not block approval._");
                        (await FindingsAsync(client, id))[blocker.Key].GetProperty("placementReason").GetString().ShouldContain("Shown as advice, not blocking");
                        await ScopeCountsAsync(client, id, 1, 1, 0, 0);
                    }
                    var run = await WaitForGateAsync(client, id, "MergeGate");
                    run.GetProperty("needsHumanApproval").GetBoolean().ShouldBeFalse();
                    pr.Read(p => p.Approvals.ToArray()).ShouldBe([head]);
                    break;
            }
        }, outOfDiff: mode);
    }
}
