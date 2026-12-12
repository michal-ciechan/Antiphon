using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #68: a pinned source whose ref moved is reported with the files and diff under its path.</summary>
[Category("Unit")]
public class ReviewSourceWatcherTests
{
    [Test]
    public async Task C2338_Pending_evidence_cannot_merge()
    {
        var fixture = new ReviewLayerReMergeTests.EvidenceFixture();
        await fixture.StartAsync();
        await fixture.AdvanceAsync();
        fixture.Pr.State.ShouldBe(CodeHostPullRequestState.Open);
        fixture.Pr.Merges.ShouldBeEmpty();
        fixture.Pins.ShouldBeEmpty();
        (await fixture.RecoverAsync()).Evidence.ShouldNotBeNull().State.ShouldBe(ReviewLayerMergeEvidenceDto.Running);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2338_Source_or_pin_change_invalidates_recovered_approval(bool changePin)
    {
        var fixture = new ReviewLayerReMergeTests.EvidenceFixture();
        await fixture.StartAsync();
        fixture.Score();
        if (changePin)
            await fixture.DecidePinAsync(ReviewSourcePins.Accepted);
        else
            fixture.Settings.Layers.Teams["acme/payments"].Ref = "changed";

        var draft = await fixture.RecoverAsync();
        draft.Gate.ShouldBe(ReviewLayerReMerge.HumanGate);
        fixture.Pr.Merges.ShouldBeEmpty();
        if (changePin)
            fixture.Pins.ShouldHaveSingleItem().Actor.ShouldBe("ops");
        else
            fixture.Pins.ShouldBeEmpty();
    }

    [Test]
    public async Task C2338_Manual_reject_wins_before_auto_merge_claim()
    {
        var fixture = new ReviewLayerReMergeTests.EvidenceFixture();
        await fixture.StartAsync();
        fixture.Score();
        await fixture.RejectWithStaleWatcherAsync();
        fixture.Pins.ShouldHaveSingleItem().Action.ShouldBe(ReviewSourcePins.Rejected);
        fixture.Pr.State.ShouldBe(CodeHostPullRequestState.Open);
        fixture.Pr.Merges.ShouldBeEmpty();
    }

    [Test]
    public async Task C2338_Evidence_defaults_off_and_drafts_do_not_publish()
    {
        var defaults = new ReviewLayerSettings();
        defaults.MergeEvidence.ShouldBeFalse();
        var fixture = new ReviewLayerReMergeTests.EvidenceFixture(configure: layers =>
        {
            layers.MergeEvidence = defaults.MergeEvidence;
            layers.MergeDelivery = defaults.MergeDelivery;
        });
        await fixture.StartAsync();
        fixture.Host.OpenedPullRequests.ShouldBeEmpty();
        fixture.EvalStarts.ShouldBe(0);
    }

    [Test]
    public async Task C2338_Default_draft_delivery_stays_local()
    {
        var fixture = new ReviewLayerReMergeTests.EvidenceFixture(configure: layers =>
            layers.MergeDelivery = new ReviewLayerSettings().MergeDelivery);
        await fixture.StartAsync();
        fixture.Host.OpenedPullRequests.ShouldBeEmpty();
        fixture.EvalStarts.ShouldBe(0);
    }

    private const string Pin = "1111111111111111111111111111111111111111";
    private const string Tip = "2222222222222222222222222222222222222222";

    [Test]
    public async Task A_moved_ref_reports_the_changed_files_under_the_path_and_an_unwatched_source_says_why()
    {
        var host = new ScriptedCodeHost();
        host.RefComparisons[("acme/prompts", Pin, "main")] = new CodeHostComparison(Pin, Tip, Pin, 3, 0,
        [
            new("review/checks/sql.md", CodeHostFileStatus.Modified, 4, 1),
            new("README.md", CodeHostFileStatus.Modified, 1, 1),
        ]);
        host.RangeDiffs[("acme/prompts", Pin, Tip)] =
            "diff --git a/review/checks/sql.md b/review/checks/sql.md\n--- a/review/checks/sql.md\n+++ b/review/checks/sql.md\n@@ -1 +1 @@\n-old\n+new\n"
            + "diff --git a/README.md b/README.md\n--- a/README.md\n+++ b/README.md\n@@ -1 +1 @@\n-a\n+b\n";
        using var services = CreateServices(host);
        var settings = new ReviewSettings
        {
            Sources =
            [
                new ReviewSourceSettings { Name = "prompts", Repo = "acme/prompts", Path = "review/checks", Sha = Pin, Ref = "main" },
                new ReviewSourceSettings { Name = "floating", Repo = "acme/prompts", Path = "review", Ref = "main" },
            ],
        };
        using var watcher = new ReviewSourceWatcher(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), TimeProvider.System,
            NullLogger<ReviewSourceWatcher>.Instance);

        var status = await watcher.CheckAsync(CancellationToken.None);

        var moved = status.Single(s => s.Name == "prompts");
        (moved.State, moved.UpstreamSha, moved.AheadBy).ShouldBe(("moved", Tip, 3));
        moved.ChangedPaths.ShouldBe(["review/checks/sql.md"]);
        moved.Diff.ShouldNotBeNull().ShouldContain("+new");
        moved.Diff.ShouldNotContain("README.md");
        moved.Detail.ShouldNotBeNull().ShouldContain($"accept {Tip} (POST /api/review-sources/prompts/accept)");
        status.Single(s => s.Name == "floating").State.ShouldBe("not-watched");
        watcher.Status.Count.ShouldBe(2);
    }

    [Test]
    public async Task A_missing_upstream_is_reported_as_an_error_for_the_named_source()
    {
        var host = new ScriptedCodeHost();
        using var services = CreateServices(host);
        var settings = new ReviewSettings
        {
            Sources =
            [
                new ReviewSourceSettings { Name = "missing-upstream", Repo = "acme/prompts", Sha = Pin, Ref = "main" },
            ],
        };
        using var watcher = new ReviewSourceWatcher(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), TimeProvider.System,
            NullLogger<ReviewSourceWatcher>.Instance);

        var status = await watcher.CheckAsync(CancellationToken.None);

        var source = status.ShouldHaveSingleItem();
        source.Name.ShouldBe("missing-upstream");
        source.State.ShouldBe("error");
        source.Detail.ShouldBe("Not Found");
        host.SourceReads.ShouldHaveSingleItem().ShouldBe(("compare", "acme/prompts", Pin, "main"));
    }

    private static ServiceProvider CreateServices(ScriptedCodeHost host) => new ServiceCollection()
        .AddSingleton<ICodeHost>(host)
        .AddSingleton(Options.Create(new ReviewCodeHostSettings
        {
            Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
        }))
        .AddScoped<CodeHostRouter>()
        .BuildServiceProvider();
}
