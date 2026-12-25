using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #300: a run at a person's gate keeps its checks as the <c>await-checks</c> wait does, and a poll reads them again only when none
/// are kept for the head or the kept ones are still open and stale.
/// </summary>
[Category("Unit")]
public sealed class ReviewGateChecksTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
    private static readonly ReviewChecksWait.Spec All = new(ReviewChecksWait.All, true, 60, [], []);
    private static readonly CodeHostTarget Target = new("github", Antiphon.Server.Domain.Enums.ReviewHost.GitHub, "acme/widgets", 7);

    [Test]
    public async Task GH300_the_checks_are_kept_as_the_wait_keeps_them_and_read_off_without_asking_the_host_when_the_wait_is_off()
    {
        var host = new ScriptedCodeHost();
        host.Checks["h1"] = [new CodeHostCheck("build", CodeHostCheckState.Failed, "https://ci.example/1", "failure")];

        var kept = ReviewChecksWait.Snapshot(await ReviewGateChecks.ReadAsync(host, Target, "main", "h1", All, Now, CancellationToken.None), "h1")
            .ShouldNotBeNull();
        (kept.State, kept.Total, kept.ReadAt).ShouldBe(("failed", 1, Now));

        var reads = host.ChecksReads;
        var off = ReviewChecksWait.Snapshot(await ReviewGateChecks.ReadAsync(host, Target, "main", "h1", All with { Mode = ReviewChecksWait.Off }, Now,
            CancellationToken.None), "h1").ShouldNotBeNull();
        off.State.ShouldBe("off");
        host.ChecksReads.ShouldBe(reads, "with the wait off nothing is read");
    }

    [Test]
    public void GH300_a_poll_reads_a_gated_runs_checks_when_none_are_kept_for_the_head_or_open_ones_are_stale()
    {
        string Kept(string state, DateTime at) => ReviewChecksWait.Record(
            new ReviewChecksWait.State(state switch { "passed" => ReviewChecksWait.Verdict.Passed, "failed" => ReviewChecksWait.Verdict.Failed, _ => ReviewChecksWait.Verdict.Pending },
                [new ReviewChecksWait.Line("build", state)], "CI"), All, "h1", at);

        ReviewGateChecks.Due(null, "h1", Now, 10).ShouldBeTrue("none kept");
        ReviewGateChecks.Due(Kept("passed", Now), "h2", Now, 10).ShouldBeTrue("kept for another head");
        ReviewGateChecks.Due(Kept("pending", Now.AddMinutes(-9)), "h1", Now, 10).ShouldBeFalse("pending, read 9 minutes ago");
        ReviewGateChecks.Due(Kept("pending", Now.AddMinutes(-10)), "h1", Now, 10).ShouldBeTrue("pending, read 10 minutes ago");
        ReviewGateChecks.Due(Kept("failed", Now.AddHours(-1)), "h1", Now, 10).ShouldBeTrue("a failed check can be re-run");
        ReviewGateChecks.Due(Kept("passed", Now.AddDays(-1)), "h1", Now, 10).ShouldBeFalse("settled: a push or a check event reads them again");
    }
}
