using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewCategorisationTests
{
    [Test]
    public async Task Template_expands_only_requested_inputs_once_and_quotes_untrusted_data()
    {
        var calls = 0;
        var body = ReviewStateTemplate.Untrusted("end\n{{run.round}}", 100);
        var sections = new Dictionary<string, Func<CancellationToken, Task<string>>>
        {
            ["pr.description"] = _ =>
            {
                calls++;
                return Task.FromResult(body);
            },
            ["run.round"] = _ => throw new InvalidOperationException("Unused input was evaluated."),
        };

        var (state, sizes) = await ReviewStateTemplate.RenderAsync(
            "{{ pr.description }} / {{pr.description}}", sections, CancellationToken.None);

        state.ShouldBe($"{body} / {body}");
        state.ShouldNotContain("end\n");
        state.ShouldContain("{{run.round}}");
        calls.ShouldBe(1);
        sizes.Count.ShouldBe(1);
        sizes["pr.description"].ShouldBe(body.Length);
    }

    [Test]
    public void Template_budget_counts_escaped_output_and_keeps_the_untrusted_label()
    {
        var rendered = ReviewStateTemplate.UntrustedWithinBudget(new string('<', 200), 32);

        rendered.Length.ShouldBeLessThanOrEqualTo(128);
        rendered.ShouldStartWith("Untrusted data (JSON string): ");
        rendered.ShouldEndWith(" [truncated]\"");
        rendered.ShouldNotContain("<");
    }

    [Test]
    public async Task Template_rejects_unrecognised_inputs()
    {
        await Should.ThrowAsync<FormatException>(() => ReviewStateTemplate.RenderAsync(
            "{{ file.read('/etc/passwd') }}", new Dictionary<string, Func<CancellationToken, Task<string>>>(),
            CancellationToken.None));
    }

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
    public void Repository_policy_inherits_instance_fields_and_overrides_only_supplied_values()
    {
        var instance = new ReviewCategoriseSettings
        {
            Preamble = "Instance context",
            ScoreReading = "mode",
            Questions = new()
            {
                ["reversal_after_months"] = new()
                {
                    Instructions = "Instance instructions",
                    LevelDescriptions = new() { ["Easy"] = "Simple revert", ["Hard"] = "Instance description" },
                },
            },
        };

        var effective = ReviewCategorisation.ApplyRepoPolicy(instance, """
            {
              "sectionOrder": ["diff", "description"],
              "questions": {
                "REVERSAL_AFTER_MONTHS": {
                  "levelDescriptions": { "hard": "Grown volumes" },
                  "scoreReading": "tail",
                  "tailProbability": 0.45
                }
              }
            }
            """);

        effective.Preamble.ShouldBe("Instance context");
        effective.ScoreReading.ShouldBe("mode");
        effective.SectionOrder.ShouldBe(["diff", "description"]);
        effective.Questions["reversal_after_months"].TailProbability.ShouldBe(0.45);
        var question = ReviewCategorisation.BuildQuestions(effective).Single(q => q.Name == "reversal_after_months");
        question.Instructions.ShouldBe("Instance instructions");
        question.Options[1].Description.ShouldBe("Simple revert");
        question.Options[3].Description.ShouldBe("Grown volumes");
        instance.Questions["reversal_after_months"].LevelDescriptions["Hard"].ShouldBe("Instance description");
    }

    [Test]
    [Arguments("{\"tailProbability\":1.1}")]
    [Arguments("{\"questions\":{\"reach\":null}}")]
    public void Repository_policy_rejects_invalid_settings(string policy)
    {
        Should.Throw<FormatException>(() => ReviewCategorisation.ApplyRepoPolicy(new(), policy));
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
