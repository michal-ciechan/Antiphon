using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #145 item 3: promotion reads a dry run's recorded statuses back from the summary the dry-run host writes.</summary>
[Category("Unit")]
public sealed class ReviewDryRunStatusParseTests
{
    [Test]
    public async Task A_recorded_status_reads_back_as_its_context_state_and_description()
    {
        var run = new ReviewRun();
        var host = new ReviewDryRunCodeHost(new ScriptedCodeHost(), run, () => DateTime.UtcNow);
        await host.SetCommitStatusAsync(new CodeHostTarget("github", Antiphon.Server.Domain.Enums.ReviewHost.GitHub, "acme/widgets", 1, null, null, null),
            "abc", new CodeHostCommitStatus("antiphon/review", CodeHostStatusState.Failure, "1 findings (1 major: lease (early))", null), CancellationToken.None);

        var recorded = ReviewDryRunCodeHost.Read(run).ShouldHaveSingleItem();
        ReviewDryRunCodeHost.ParseStatus(recorded.Summary)
            .ShouldBe(("antiphon/review", CodeHostStatusState.Failure, "1 findings (1 major: lease (early))"));
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("review with 1 inline comments")]
    [Arguments("antiphon/review: maybe (x)")]
    [Arguments("antiphon/review: success")]
    public void Anything_else_is_not_a_status(string? summary) =>
        ReviewDryRunCodeHost.ParseStatus(summary).ShouldBeNull();
}
