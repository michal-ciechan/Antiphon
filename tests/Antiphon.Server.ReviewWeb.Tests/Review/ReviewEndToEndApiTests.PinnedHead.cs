using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private static string Unfetchable(int number) =>
        $"origin's refs/pull/{number}/head does not contain {HeadSha}, and origin did not serve it by its SHA either "
        + "(fatal: remote error: upload-pack: not our ref) (the PR moved; Refresh the run).";

    /// <summary>
    /// GitHub #368: a GitHub eval case pinned to a head the PR no longer has (the author force-pushed) asks the reviewers' transport for
    /// that head before categorise. <c>fetchable</c>: the transport reaches it (by its SHA), so the case is reviewed as before.
    /// <c>gone</c>: the code host serves it neither way, so the run fails at delta, before any decision or reviewer call, with advice
    /// that fits a pinned case instead of "Refresh the run".
    /// </summary>
    [Test]
    [Arguments(36801, "fetchable")]
    [Arguments(36802, "gone")]
    public async Task GH368_a_pinned_head_the_pr_no_longer_has_is_fetched_or_fails_the_run_before_categorise(int number, string variant)
    {
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        factory.Reviewer.ReachHead = probe => probe.PrNumber == number && variant == "gone" ? Unfetchable(number) : null;
        using var client = factory.CreateClient();
        using var root = new EvalRoot(EvalSettings);
        var suite = $"pinned-head-{variant}";
        root.Write(suite, "case", $"host: GitHub\nrepo: acme/widgets\nprNumber: {number}\nbaseSha: {BaseSha}\nheadSha: {HeadSha}\n"
            + "expect:\n  mustFind:\n    - file: src/Lease.cs\n      phrases: [released before the save]\n      minSeverity: major\n");
        // The author force-pushes after the case was written: the PR's head is another commit.
        pr.Read(p => p.Heads[HeadSha] = (Files, Diff));
        pr.Push(FixedHeadSha, [new CodeHostChangedFile("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        try
        {
            var id = await StartCaseAsync(client, suite);
            var probe = await WaitForProbeAsync(number);
            (probe.HeadSha, probe.Repo, probe.Host, probe.Pack).ShouldBe((HeadSha, "acme/widgets", ReviewHost.GitHub, ""));
            if (variant == "fetchable")
            {
                var reviewed = await WaitForReviewerAsync(id);
                reviewed.HeadSha.ShouldBe(HeadSha, "the pinned head is reviewed");
                return;
            }

            var run = await WaitForFailedAsync(client, id);
            var delta = Node(run, 1, "delta");
            delta.GetProperty("status").GetString().ShouldBe("Failed");
            delta.GetProperty("summary").GetString().ShouldBe(
                $"The pinned head {HeadSha} is no longer fetchable, so no reviewer could check it out: {Unfetchable(number).TrimEnd('.')}. "
                + "Pin another head (the case's headSha), or use a Local commit pair.");
            Outcomes(run, 1).Select(o => o.Node).ShouldBe(["intake", "delta"], "nothing runs after delta: no categorise, select or reviewer");
            factory.Reviewer.Requests.ShouldNotContain(r => r.RunId.ToString() == id);
        }
        finally
        {
            factory.Reviewer.ReachHead = null;
        }
    }

    private async Task<ReviewAgentRequest> WaitForProbeAsync(int number)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            if (factory.Reviewer.HeadProbes.FirstOrDefault(p => p.PrNumber == number) is { } probe)
                return probe;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"No head probe for PR {number} within {StepTimeout}");
            await Task.Delay(100);
        }
    }

    private async Task<ReviewAgentRequest> WaitForReviewerAsync(string runId)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            if (factory.Reviewer.Requests.FirstOrDefault(r => r.RunId.ToString() == runId) is { } request)
                return request;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"No reviewer of run {runId} started within {StepTimeout}");
            await Task.Delay(100);
        }
    }
}
