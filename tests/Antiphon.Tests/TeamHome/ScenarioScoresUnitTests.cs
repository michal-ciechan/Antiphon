using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Screens;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #240 without a database: the scorer's request (the step, the outline, the layout problems and the screenshot), reading its
/// three-line answer, the rule's scores from the outline and the problems, the score drop between a PR's base and head, the screens.yaml
/// <c>book</c> key, the book's note, and the screenshot as an image part in the OpenAI and Anthropic request bodies.
/// </summary>
[Category("Unit")]
public sealed class ScenarioScoresUnitTests
{
    private static readonly ScenarioStepDto Step = new("J1", "What needs me now?", 2, "Answer the top question", "Alice (author)",
        "Answer the agent's question without leaving the home page");

    private const string Outline = "headings: Needs me\nactions: Answer | Open\ncontrols: 6 (6 above the fold)\ntext: 400 characters\npage: 1440x900 at 1440x900";

    [Test]
    public void The_request_carries_the_step_the_outline_the_problems_and_the_screenshot()
    {
        var findings = new List<ScreenFindingDto>
        {
            new("squeezed", "text \"Rename the job?\"", "4 lines in 60px", true, null),
            new(ScenarioScores.ScoreDrop, "scenario step", "simple 5 -> 4", true, null),
        };
        var request = ScenarioScores.Request(Step, Outline, findings, [1, 2, 3], "scenario-score:x");

        request.Instructions.ShouldContain("where do I look?");
        request.Instructions.ShouldContain("simple: <1-5>");
        request.Inputs.Select(i => i.Name).ShouldBe(["step", "outline", "problems"]);
        request.Inputs[0].Body.ShouldBe("Job J1 (What needs me now?), step 2: Answer the top question\nPerson: Alice (author)\n"
            + "Goal: Answer the agent's question without leaving the home page");
        request.Inputs[1].Body.ShouldBe(Outline);
        request.Inputs[2].Body.ShouldBe("- text \"Rename the job?\" is squeezed to one word per line", "a score drop is not a layout problem");
        request.Images.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => (i.MediaType, i.Base64).ShouldBe(("image/png", "AQID")));
        (request.CorrelationId, request.TimeoutSeconds).ShouldBe(("scenario-score:x", 120));

        var bare = ScenarioScores.Request(Step with { Person = null, Goal = null, JobTitle = null, StepTitle = null }, null, [], null, "c");
        bare.Images.ShouldBeEmpty();
        bare.Inputs.Select(i => i.Body).ShouldBe(["Job J1, step 2\nPerson: a team member\nGoal: (not stated)", "(no outline)", "none"]);
    }

    [Test]
    public void The_answer_needs_both_scores_in_range_and_keeps_the_reason()
    {
        ScenarioScores.Parse("simple: 4\nobvious: 2\nwhy: The answer box is below the fold.").ShouldBe((4, 2, "The answer box is below the fold."));
        ScenarioScores.Parse("**Simple**: 5\n**Obvious:** 3").ShouldBe((5, 3, "no reason given"));
        ScenarioScores.Parse("Simple : 3\r\nOBVIOUS: 3\r\nWhy: fine").ShouldBe((3, 3, "fine"));
        ScenarioScores.Parse("simple: 6\nobvious: 3").ShouldBeNull("6 is out of range");
        ScenarioScores.Parse("simple: 4").ShouldBeNull();
        ScenarioScores.Parse("I think it is quite simple: maybe 4 out of 5").ShouldBeNull();
        ScenarioScores.Parse(null).ShouldBeNull();
        ScenarioScores.Parse($"simple: 4\nobvious: 4\nwhy: {new string('x', 400)}")!.Value.Why.Length.ShouldBe(300);
    }

    [Test]
    public void The_rule_scores_from_the_outline_and_the_layout_problems()
    {
        ScenarioScores.Rules(Outline, []).ShouldBe((5, 5, "rules: 6 controls above the fold, 1 heading, 2 actions, 0 layout problems"));

        var busy = "headings: (none)\nactions: (none)\ncontrols: 60 (40 above the fold)\ntext: 5000 characters";
        ScenarioScores.Rules(busy, []).ShouldBe((2, 2, "rules: 40 controls above the fold, 0 headings, 0 actions, 0 layout problems"));

        var three = new List<ScreenFindingDto>
        {
            new("overlap", "text \"A\"", "text \"B\"", true, null),
            new("covered", "button \"Accept\"", "a sticky div", true, null),
            new("overflow", "page", "620px wide at 390px", false, null),
            new(ScenarioScores.ScoreDrop, "scenario step", "simple 5 -> 4", true, null),
        };
        ScenarioScores.Rules(Outline, three).ShouldBe((3, 4, "rules: 6 controls above the fold, 1 heading, 2 actions, 3 layout problems"));
        ScenarioScores.Rules(null, []).ShouldBe((5, 2, "rules: 0 controls above the fold, 0 headings, 0 actions, 0 layout problems"));
    }

    [Test]
    public void A_drop_on_either_score_is_an_introduced_finding()
    {
        ScenarioScores.Drop(5, 5, 4, 5).ShouldBe(new ScreenFindingDto(ScenarioScores.ScoreDrop, "scenario step", "simple 5 -> 4", true, null));
        ScenarioScores.Drop(5, 4, 3, 2)!.Other.ShouldBe("simple 5 -> 3, obvious 4 -> 2");
        ScenarioScores.Drop(3, 3, 4, 3).ShouldBeNull("a rise is not a finding");
        ScenarioScores.Drop(null, null, 1, 1).ShouldBeNull("a new step has nothing to drop from");
        ScreensService.Describe(ScenarioScores.Drop(5, 5, 4, 4)!).ShouldBe("the scenario step scores lower (simple 5 -> 4, obvious 5 -> 4)");
        ScreensService.Describe(new ScreenFindingDto("squeezed", "text \"Title\"", "3 lines in 40px", true, null))
            .ShouldBe("text \"Title\" is squeezed to one word per line");
        ScreensService.Describe(new ScreenFindingDto("covered", "text \"Finding\"", "a sticky div \"Draft\"", true, null))
            .ShouldBe("text \"Finding\" is covered by a sticky div \"Draft\"");
        ScreensService.Describe(new ScreenFindingDto("overflow", "page", "620px wide at 390px", true, null))
            .ShouldBe("the page is wider than the screen (620px wide at 390px)");
    }

    [Test]
    public void Screens_yaml_book_is_true_a_glob_or_off()
    {
        ScreensConfig Book(string yaml, List<string>? problems = null) => ScreensConfig.Parse(yaml, problems ?? []);
        Book("workdir: client\nbook: true\n").Book.ShouldBe(ScreensConfig.DefaultBook);
        Book("workdir: client\nbook: src/book/**/*.stories.tsx\n").Book.ShouldBe("src/book/**/*.stories.tsx");
        Book("workdir: client\nbook: false\n").Book.ShouldBeNull();
        Book("workdir: client\n").Book.ShouldBeNull();
        var problems = new List<string>();
        Book($"workdir: client\nbook: {new string('a', 301)}\n", problems).Book.ShouldBeNull();
        problems.ShouldContain(".antiphon/screens.yaml: book must be true or a glob of the scenario story files.");
    }

    [Test]
    public void The_book_note_averages_the_scores_and_counts_the_problems()
    {
        var run = Guid.NewGuid();
        ScreenShot Shot(string story, string viewport, int simple, int obvious, string? findings = null) => new()
        {
            Id = Guid.NewGuid(), RunId = run, StoryId = story, Title = "T", Name = "N", Viewport = viewport, Width = 1440, Height = 900,
            After = "shots/a.png", Simple = simple, Obvious = obvious, FindingsJson = findings, ScenarioJson = "{}",
        };
        var squeezed = """[{"kind":"squeezed","element":"text \"x\"","other":null,"introduced":false,"rect":null}]""";
        ScreensService.BookNote([Shot("a", "desktop", 5, 4), Shot("a", "phone", 4, 4, squeezed), Shot("b", "desktop", 3, 2)])
            .ShouldBe("2 steps, 3 screenshots: simple 4.0, obvious 3.3 on average; 1 layout problem.");
        ScreensService.BookNote([]).ShouldBe("No scenario step was found (stories need parameters.scenario).");
    }

    [Test]
    public void The_screenshot_goes_as_an_image_part_to_openai_and_anthropic()
    {
        var image = new CompletionImage("image/png", [1, 2, 3]);

        OpenAiChatCompletionModel.UserContent("score this", []).GetValue<string>().ShouldBe("score this");
        var openAi = OpenAiChatCompletionModel.UserContent("score this", [image]).AsArray();
        openAi[0]!["type"]!.GetValue<string>().ShouldBe("text");
        openAi[0]!["text"]!.GetValue<string>().ShouldBe("score this");
        openAi[1]!["type"]!.GetValue<string>().ShouldBe("image_url");
        openAi[1]!["image_url"]!["url"]!.GetValue<string>().ShouldBe("data:image/png;base64,AQID");

        AnthropicMessagesCompletionModel.UserContent("score this", null).GetValue<string>().ShouldBe("score this");
        var anthropic = AnthropicMessagesCompletionModel.UserContent("score this", [image]).AsArray();
        anthropic[0]!["type"]!.GetValue<string>().ShouldBe("image");
        anthropic[0]!["source"]!["type"]!.GetValue<string>().ShouldBe("base64");
        anthropic[0]!["source"]!["media_type"]!.GetValue<string>().ShouldBe("image/png");
        anthropic[0]!["source"]!["data"]!.GetValue<string>().ShouldBe("AQID");
        anthropic[1]!["text"]!.GetValue<string>().ShouldBe("score this");
    }
}
