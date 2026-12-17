using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #316: <c>deck.questions</c> chooses what a reviewer deck seeds as questions (findings, checks, both or none; none drops the
/// Questions slide and the model's own questions), <c>deck.findingsChip: false</c> leaves the findings chip out of the PR block, and a
/// check no finding answers is labelled <c>check</c>, not <c>missing</c>. Each setting changes the prompt version (the cache key).
/// </summary>
[Category("Unit")]
public sealed class ReviewDeckQuestionsTests
{
    private static readonly string Head = new('b', 40);

    [Test]
    public async Task C316_deck_questions_chooses_the_seeds_and_none_leaves_the_questions_slide_out()
    {
        var both = Draft(null);
        both.Seeds.Select(s => s.Source).ShouldBe(["finding", "check"]);
        both.Prompt.ShouldNotBeNull().Version.ShouldBe(ReviewDeckBuilder.PromptVersion, "both is today's behaviour");

        var findings = Draft(new ReviewDeckPolicySettings { Questions = ReviewDeckQuestions.Findings });
        findings.Seeds.Select(s => s.Source).ShouldBe(["finding"]);
        findings.Request.Instructions.ShouldContain("Only the verified findings are seeded as questions (deck.questions: findings)", Case.Sensitive);
        findings.Prompt!.Version.ShouldNotBe(ReviewDeckBuilder.PromptVersion);

        var checks = Draft(new ReviewDeckPolicySettings { Questions = ReviewDeckQuestions.Checks });
        checks.Seeds.Select(s => s.Source).ShouldBe(["check"]);
        checks.Prompt!.Version.ShouldNotBe(findings.Prompt.Version);

        var none = Draft(new ReviewDeckPolicySettings { Questions = ReviewDeckQuestions.None });
        none.Seeds.ShouldBeEmpty();
        none.Request.Instructions.ShouldContain("This deck has no Questions slide (deck.questions: none): answer asks and questions as [].", Case.Sensitive);
        var noneDeck = await ReviewDeckBuilder.AssembleAsync(none, Answer, Read, CancellationToken.None);
        noneDeck.Story.Slides.ShouldNotContain(s => s.Kicker == "Questions", "the model's own question is left out too");

        var bothDeck = await ReviewDeckBuilder.AssembleAsync(both, Answer, Read, CancellationToken.None);
        var asked = bothDeck.Story.Slides.Single(s => s.Kicker == "Questions").Columns.SelectMany(c => c).OfType<DeckQuestionBlock>().ToList();
        asked.Select(q => (q.Source, q.Body.Label)).ShouldBe([("finding", "verified"), ("check", ReviewDeckSchema.CheckLabel), ("model", "inferred")]);
        ReviewDeckSchema.Validate(JsonSerializer.SerializeToElement(bothDeck.Story, ReviewWalk.Json)).ShouldBeEmpty();

        // A reviewer outline without a questions slide seeds none, with the outline's own note only.
        var outlined = Draft(new ReviewDeckPolicySettings
        {
            Questions = ReviewDeckQuestions.Findings,
            Outlines = new() { [ReviewDeckKinds.Reviewer] = [new() { Slide = "change" }] },
        });
        outlined.Seeds.ShouldBeEmpty();
        outlined.Request.Instructions.ShouldNotContain("deck.questions", Case.Sensitive);
    }

    [Test]
    public async Task C316_the_findings_chip_can_be_left_out_and_that_changes_the_version()
    {
        var shown = await ReviewDeckBuilder.AssembleAsync(Draft(null), Answer, Read, CancellationToken.None);
        shown.Story.Pr.Chips.ShouldContain(c => c.Label == "1 verified findings");

        var hidden = Draft(new ReviewDeckPolicySettings { FindingsChip = false });
        hidden.Prompt!.Version.ShouldNotBe(ReviewDeckBuilder.PromptVersion);
        hidden.Request.Instructions.ShouldNotContain("findings-chip", Case.Sensitive, "the cache-key token is never sent to the model");
        var deck = await ReviewDeckBuilder.AssembleAsync(hidden, Answer, Read, CancellationToken.None);
        deck.Story.Pr.Chips.ShouldNotContain(c => c.Label.Contains("verified findings", StringComparison.Ordinal));
        hidden.Seeds.Select(s => s.Source).ShouldBe(["finding", "check"], "the chip setting leaves the questions alone");
    }

    [Test]
    public void C316_the_validator_names_an_unknown_questions_mode()
    {
        var invalid = JsonSerializer.Deserialize<ReviewPolicySettings>("""
            {"deck":{"questions":"all"},"repos":{"acme/widgets":{"deck":{"questions":"Findings"}}}}
            """, ReviewWalk.Json)!;
        var problems = ReviewPolicySettingsValidator.Problems(invalid);
        problems.ShouldContain(p => p.Contains("Policy:Deck:Questions 'all' is not findings, checks, both, none.", StringComparison.Ordinal));
        problems.ShouldContain(p => p.Contains("Repos:acme/widgets:Deck:Questions 'Findings' is not", StringComparison.Ordinal));
        ReviewPolicySettingsValidator.Problems(JsonSerializer.Deserialize<ReviewPolicySettings>("""{"deck":{"questions":"none","findingsChip":false}}""",
            ReviewWalk.Json)!).ShouldNotContain(p => p.Contains("Questions", StringComparison.Ordinal));
    }

    private static ReviewDeckDraft Draft(ReviewDeckPolicySettings? deck) =>
        ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default, prompt: ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, deck: deck));

    private const string Diff = """
        diff --git a/src/Retry.cs b/src/Retry.cs
        --- a/src/Retry.cs
        +++ b/src/Retry.cs
        @@ -10,4 +10,5 @@ public sealed class RetryController
             public IActionResult Retry(string id)
             {
        -        return _retries.Run(id);
        +        var limit = overrides?.MaxAttempts ?? 3;
        +        return _retries.Run(id, limit);
             }
        """;

    private static Task<string?> Read(string path, CancellationToken ct) =>
        Task.FromResult<string?>(string.Join("\n", Enumerable.Range(1, 60).Select(i => $"line {i}")));

    private static ReviewDeckInputs Inputs() => new("GitHub", "acme/widgets", 7, "Retry overrides", new string('a', 40), Head, "dana",
        "https://github.example/acme/widgets/pull/7", "Adds optional overrides.", Diff,
        [new CodeHostChangedFile("src/Retry.cs", CodeHostFileStatus.Modified, 2, 1)],
        new CategorisationOutcome("feature", 3, 2, 1, 2, 1, 2, ["api"]),
        new SelectOutput("seed", [],
        [
            new("SEED-0001", "Retries stay bounded", "correctness", ReviewSeverity.Major, 0.9, true, "applies"),
            new("SEED-0002", "Public API is versioned", "api", ReviewSeverity.Blocker, 0.8, true, "applies"),
        ]),
        [new FindingCandidate("c1", "g", "SEED-0001", ReviewSeverity.Major, 0.9, "src/Retry.cs", 12, null, true, "var limit", "Unbounded default",
            "body", null, [], null)],
        "S", null, null);

    private const string Answer = """
        {"summary":{"headline":"Retry takes optional overrides","why":"Callers need a limit","whyLabel":"documented","points":[],
          "risk":{"level":"low","reason":"small"}},
         "flows":[{"title":"Retry request","nodes":[{"id":"api","label":"POST /retry","state":"same"}],"edges":[]}],
         "asks":[],
         "questions":[{"level":"minor","body":"Is the default documented?","ask":"Where is three written down?","label":"inferred","refs":[]}],
         "rollout":[{"text":"Ships as is","label":"inferred"}],"contracts":[]}
        """;
}
