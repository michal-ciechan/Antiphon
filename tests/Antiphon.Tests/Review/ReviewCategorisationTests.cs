using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewCategorisationTests
{
    [Test]
    public void Settings_overlay_the_prompt_without_changing_level_labels()
    {
        var settings = new ReviewCategoriseSettings
        {
            Preamble = "This repository contains GitOps deployment values.",
            SectionOrder = ["title", "diff", "description"],
            Questions = new()
            {
                ["reversal_after_months"] = new()
                {
                    Instructions = "Consider volumes that cannot be shrunk.",
                    LevelDescriptions = new() { ["Hard"] = "Requires data migration." },
                },
            },
        };

        var question = ReviewCategorisation.BuildQuestions(settings).Single(q => q.Name == "reversal_after_months");
        question.Instructions.ShouldBe("Consider volumes that cannot be shrunk.");
        question.Options[3].ShouldBe(new DecisionOption("Hard", "Requires data migration."));

        var state = ReviewCategorisation.BuildState("Grow volume", "PR body", "full", [], null, "Diff unavailable", settings);
        state.ShouldStartWith(settings.Preamble!);
        state.IndexOf("Diff unavailable", StringComparison.Ordinal).ShouldBeLessThan(state.IndexOf("PR body", StringComparison.Ordinal));
        state.ShouldContain("Changed files:");
    }

    [Test]
    [Arguments("round-mean", 3)]
    [Arguments("mode", 4)]
    [Arguments("tail", 4)]
    public void Score_reading_changes_the_reversal_level_kept_for_gate_rules(string reading, int level)
    {
        var answers = ReviewCategorisation.Questions.ToDictionary(q => q.Name, q =>
            new DecisionAnswer(q.Name, q.Kind, q.Kind == DecisionQuestionKind.Noul ? "no" : q.Options[0].Value, 1,
                q.Kind == DecisionQuestionKind.Noul ? new Dictionary<string, double> { ["yes"] = 0 } : null, false));
        answers["reversal_after_months"] = answers["reversal_after_months"] with
        {
            Value = "Moderate",
            Probabilities = new Dictionary<string, double> { ["Easy"] = 0.31, ["Moderate"] = 0.19, ["Hard"] = 0.35, ["One-way door"] = 0.15 },
        };
        var settings = new ReviewCategoriseSettings
        {
            Questions = new() { ["reversal_after_months"] = new() { ScoreReading = reading, TailProbability = 0.45 } },
        };

        var result = ReviewCategorisation.Read(answers, out var unanswered, settings);

        unanswered.ShouldBeEmpty();
        result.ShouldNotBeNull();
        result.ReversalAfterMonths.ShouldBe(level);
        result.Reach.ShouldBe(1);
    }
}
