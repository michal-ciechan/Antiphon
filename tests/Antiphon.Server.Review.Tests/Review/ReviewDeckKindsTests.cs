using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #219: deck kinds and decks over several pull requests: each per-PR kind has its own outline, prompt and prompt version; the
/// release deck and the summary card assemble their own slides; the general <c>deck.generation: auto</c> writes only the reviewer deck at
/// publish; PR references, ticket keys and merged PRs are read from text and commits; a deck over two repos checks each reference in its
/// own repo; an update carries the slides that did not change.
/// </summary>
[Category("Unit")]
public sealed class ReviewDeckKindsTests
{
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private const string Diff = """
        diff --git a/src/Retry.cs b/src/Retry.cs
        --- a/src/Retry.cs
        +++ b/src/Retry.cs
        @@ -10,2 +10,3 @@ public sealed class RetryController
             public IActionResult Retry(string id)
        +        var limit = overrides?.MaxAttempts ?? 3;
             {
        diff --git a/deploy/values.yaml b/deploy/values.yaml
        --- a/deploy/values.yaml
        +++ b/deploy/values.yaml
        @@ -1,1 +1,2 @@
         replicas: 2
        +retryLimit: 3
        """;

    private static readonly IReadOnlyList<CodeHostChangedFile> Files =
    [
        new("src/Retry.cs", CodeHostFileStatus.Modified, 1, 0),
        new("deploy/values.yaml", CodeHostFileStatus.Modified, 1, 0),
    ];

    [Test]
    public async Task Each_per_pr_kind_has_its_own_prompt_version_and_the_release_deck_and_summary_card_their_own_slides()
    {
        ReviewDeckKinds.PromptVersionOf("reviewer").ShouldBe(ReviewDeckBuilder.PromptVersion);
        new[] { "reviewer", "release", "summary", "linked", "release-range" }.Select(ReviewDeckKinds.PromptVersionOf).Distinct().Count().ShouldBe(5);

        var release = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default, ReviewDeckKinds.Release);
        release.Request.Instructions.ShouldContain(ReviewDeckBuilder.RequestMarker);
        release.Request.Instructions.ShouldContain("of kind release");
        ReviewDeckBuilder.RejectAnswerFor("release")("""{"summary":{"headline":"h","why":"w","risk":{"level":"low","reason":"r"}}}""")
            .ShouldNotBeNull("a release deck needs its rollout");
        var deck = await ReviewDeckBuilder.AssembleAsync(release, """
            {"summary":{"headline":"Retry limit is configurable","why":"Ops asked","risk":{"level":"low","reason":"r"}},
             "rollout":[{"text":"Roll the chart","label":"inferred"}],"config":[{"text":"retryLimit defaults to 3","label":"verified"}],
             "rollback":[],"watch":[{"text":"Retry rate","label":"inferred"}]}
            """, (_, _) => Task.FromResult<string?>(null), CancellationToken.None);
        deck.Story.Kind.ShouldBe("release");
        deck.Story.Slides.Select(s => s.Kicker).ShouldBe(["The change", "Rollout", "Configuration", "Rollback", "Watch after release", "Post-release tests"]);
        var config = deck.Story.Slides[2].Columns[0];
        config.OfType<DeckFilesBlock>().Single().Paths.ShouldBe(["deploy/values.yaml"], "code lists the deployment file");
        deck.Story.Slides[3].Columns[0].OfType<DeckPlanBlock>().Single().Steps.Single().Label.ShouldBe("missing", "no rollback plan was given");
        deck.Story.Slides[5].Columns[0].OfType<DeckTestsBlock>().Single().Rows.ShouldAllBe(r => r.Layer == "post-release");
        using (var json = JsonDocument.Parse(JsonSerializer.Serialize(deck.Story, ReviewWalk.Json)))
            ReviewDeckSchema.Validate(json.RootElement).ShouldBeEmpty();

        var summary = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default, ReviewDeckKinds.Summary);
        var card = await ReviewDeckBuilder.AssembleAsync(summary, """
            {"summary":{"headline":"Retry limit is configurable","why":"Ops asked","risk":{"level":"low","reason":"r"}}}
            """, (_, _) => Task.FromResult<string?>(null), CancellationToken.None);
        card.Story.Slides.ShouldHaveSingleItem().Kicker.ShouldBe("Summary card");
        ReviewDeckSteps.PreviewOf(JsonSerializer.Serialize(card.Story, ReviewWalk.Json)).ShouldBe("Retry limit is configurable (low risk)");
    }

    /// <summary>GitHub #374: "What it does" keeps only the points a reader can check, and says where each was read from.</summary>
    [Test]
    public async Task What_a_change_does_is_read_from_its_deck_and_every_line_links_to_its_source()
    {
        var draft = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default, ReviewDeckKinds.Summary);
        var deck = await ReviewDeckBuilder.AssembleAsync(draft, """
            {"summary":{"headline":"Retry limit is configurable","why":"Ops asked","points":[
               {"text":"Retries are nicer now","label":"inferred"},
               {"text":"`MaxAttempts` can be overridden per call","label":"verified"},
               {"text":"`retryLimit` sets the default","label":"verified"},
               {"text":"Ops asked for this","label":"documented"},
               {"text":"`replicas` stays at 2","label":"verified"}],
             "risk":{"level":"low","reason":"r"}}}
            """, (_, _) => Task.FromResult<string?>(null), CancellationToken.None);
        var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", Url = "https://github.com/acme/widgets/pull/7" };

        ReviewDeckAbout.Lines(deck.Story, deck.Hunks, subject).ShouldBe(
        [
            new("`MaxAttempts` can be overridden per call", new("Retry.cs:11", $"https://github.com/acme/widgets/blob/{Head}/src/Retry.cs#L11")),
            new("`retryLimit` sets the default", new("values.yaml:2", $"https://github.com/acme/widgets/blob/{Head}/deploy/values.yaml#L2")),
            new("Ops asked for this", new("the pull request", "https://github.com/acme/widgets/pull/7")),
        ], "a point nobody can check is left out, and three lines are enough");
    }

    [Test]
    public void The_general_auto_writes_only_the_reviewer_deck_at_publish_and_never_applies_to_every_kind()
    {
        var auto = new ReviewPolicySettings { Deck = new ReviewDeckPolicySettings { Generation = "auto" } };
        ReviewDeckGeneration.Resolve(auto, null, "reviewer", null).Mode.ShouldBe("auto");
        ReviewDeckGeneration.Resolve(auto, null, "release", null).Mode.ShouldBe("lazy");
        var kinds = new ReviewPolicySettings { Deck = new ReviewDeckPolicySettings { Generation = "auto", Kinds = new() { ["summary"] = "auto" } } };
        ReviewDeckGeneration.Resolve(kinds, null, "summary", null).Mode.ShouldBe("auto");
        var never = new ReviewPolicySettings { Deck = new ReviewDeckPolicySettings { Generation = "never" } };
        ReviewDeckKinds.All.ShouldAllBe(k => ReviewDeckGeneration.Resolve(never, null, k.Id, null).Disabled);
        ReviewDeckGeneration.Resolve(new ReviewPolicySettings(), null, "linked", null).Mode.ShouldBe("lazy");
    }

    [Test]
    public void Pull_requests_ticket_keys_and_merged_prs_are_read_from_text_and_commits()
    {
        ReviewDeckMulti.References("Needs acme/api#12 and https://github.com/acme/web/pull/34, see #7; not x#y or a#b", "acme/widgets")
            .ShouldBe([("acme/api", 12), ("acme/web", 34), ("acme/widgets", 7)]);
        ReviewDeckMulti.Tickets(null, "CARD-219 Release the lease", null, "feature/CARD-219-gateway OPS-7").ShouldBe(["CARD-219", "OPS-7"]);
        ReviewDeckMulti.Tickets(@"JIRA-\d+", "JIRA-5 and CARD-1").ShouldBe(["JIRA-5"]);
        ReviewDeckMulti.MergedPullRequests(
        [
            new CodeHostCommit("a", [], "Merge pull request #21 from acme/x\n\nbody (#99)"),
            new CodeHostCommit("b", [], "Retry overrides (#22)"),
            new CodeHostCommit("c", [], "chore: bump #23"),
            new CodeHostCommit("d", [], "Merge pull request #21 from acme/x"),
        ]).ShouldBe([21, 22]);
    }

    [Test]
    public async Task A_deck_over_two_repos_checks_each_reference_in_its_own_repo_and_an_update_carries_unchanged_slides()
    {
        var api = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default);
        var web = ReviewDeckBuilder.Prepare(Inputs() with { Repo = "acme/web", Number = 8, Focus = null }, ReviewFileClassifier.Default);
        IReadOnlyList<ReviewDeckMemberSource> members =
        [
            new("acme/widgets", 7, "Retry overrides", Guid.NewGuid(), Head, new string('a', 40), "https://github.example/acme/widgets/pull/7", api,
                (_, _) => Task.FromResult<string?>("one\ntwo")),
            new("acme/web", 8, "Show the limit", Guid.NewGuid(), new string('c', 40), new string('a', 40), "https://github.example/acme/web/pull/8", web, null),
        ];
        var draft = ReviewDeckMulti.Prepare(ReviewDeckKinds.Linked, "GitHub", "acme/widgets", null, null, members);
        draft.Hunks.Hunks.Select(h => (h.Id, h.Repo)).ShouldContain(("p2-h1", "acme/web"));
        draft.Request.Instructions.ShouldContain(ReviewDeckMulti.MultiRequestMarker);

        var result = await ReviewDeckMulti.AssembleAsync(draft, """
            {"summary":{"headline":"Configurable retries end to end","why":"w","risk":{"level":"low","reason":"r"}},
             "flows":[{"title":"Web to API","nodes":[{"id":"w","label":"limit","state":"changed","repo":"acme/web","hunks":["p2-h1","p9-h1"],"path":"src/Retry.cs","line":11},
               {"id":"a","label":"api","state":"changed","repo":"acme/widgets","path":"src/Retry.cs","line":2}],"edges":[{"from":"w","to":"a"}]}],
             "steps":[{"pr":"acme/web#8","text":"Web first","label":"inferred"}],
             "questions":[{"level":"minor","body":"b","ask":"a","label":"inferred","refs":[{"repo":"acme/nowhere","path":"src/Retry.cs","line":11},{"repo":"acme/web","path":"src/Retry.cs","line":11}]}]}
            """, CancellationToken.None);
        var nodes = result.Story.Slides.SelectMany(s => s.Columns.SelectMany(c => c)).OfType<DeckFlowBlock>().Single().Nodes;
        nodes[0].Ref.ShouldBe(new DeckRef("src/Retry.cs", 11, true) { Repo = "acme/web" });
        nodes[0].Hunks.ShouldBe(["p2-h1"]);
        nodes[1].Ref.ShouldBe(new DeckRef("src/Retry.cs", 2, false) { Repo = "acme/widgets" }, "outside the diff, inside that repo's file at its head");
        result.Story.Prs!.Select(p => (p.Repo, p.HeadSha)).ShouldBe([("acme/widgets", Head), ("acme/web", new string('c', 40))]);
        var rows = result.Story.Slides[0].Columns[1].OfType<DeckPrsBlock>().Single().Rows;
        rows.Select(r => r.Step).ShouldBe([null, "step 1: Web first"]);
        result.Story.Slides.Single(s => s.Kicker == "Rollout").Columns[0].OfType<DeckPlanBlock>().First().Steps.Last().Label.ShouldBe("missing",
            "a PR the model gave no step gets a missing one");
        result.Story.Slides.SelectMany(s => s.Columns.SelectMany(c => c)).OfType<DeckQuestionBlock>().Single(q => q.Source == "model").Refs
            .ShouldBe([new DeckRef("src/Retry.cs", 11, true) { Repo = "acme/web" }]);
        result.Problems.ShouldContain(p => p.Contains("p9-h1"));
        using (var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Story, ReviewWalk.Json)))
            ReviewDeckSchema.Validate(json.RootElement).ShouldBeEmpty();

        // An update: a slide that comes out the same is carried; one that changed is updated.
        var changed = result.Story with { Slides = [result.Story.Slides[0] with { Title = "Another headline" }, .. result.Story.Slides.Skip(1)] };
        var (carried, changes) = ReviewDeckMulti.Carry(result.Story, changed, Head);
        changes[0].Status.ShouldBe(ReviewDeckSlideChange.Updated);
        changes.Skip(1).ShouldAllBe(c => c.Status == ReviewDeckSlideChange.Unchanged);
        ReferenceEquals(carried.Slides[1], result.Story.Slides[1]).ShouldBeTrue();
    }

    private static ReviewDeckInputs Inputs() => new("GitHub", "acme/widgets", 7, "Retry overrides", new string('a', 40), Head, "dana",
        "https://github.example/acme/widgets/pull/7", "Adds overrides.", Diff, Files, null, null, [], "S", null, null);
}
