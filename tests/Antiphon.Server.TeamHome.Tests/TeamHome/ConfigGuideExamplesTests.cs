using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Screens;
using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #241: the configuration guides stay true. Every example in a guide names its file (<c>```yaml file=...</c>) and is read here by
/// the parser Antiphon reads that file with, so a format change breaks the build instead of leaving a guide wrong. The route check
/// (GitHub #242) is <see cref="ConfigGuideExamplesRouteTests"/>.
/// </summary>
[Category("Unit")]
public sealed class ConfigGuideExamplesTests
{
    [Test]
    public void Every_guide_example_reads_with_no_problem_in_the_real_parser()
    {
        var examples = ConfigGuides.Examples();
        examples.Select(e => $"{e.Guide}:{e.File}").ShouldBe(
        [
            "add-a-repo:.antiphon/review/policy.yaml",
            "flows:.antiphon/flows/default.yaml",
            "flows:.antiphon/flows/hotfix.yaml",
            "screens:.antiphon/screens.yaml",
            "after-merge:.antiphon/flows/default.yaml",
        ], ignoreOrder: true);

        foreach (var example in examples)
        {
            var problems = new List<string>();
            var where = $"{example.Guide} {example.File}";
            if (example.File.StartsWith(".antiphon/flows/", StringComparison.Ordinal))
            {
                var flow = FlowParser.Parse(Path.GetFileName(example.File), example.Text, problems);
                flow.ShouldNotBeNull(where);
                EnvironmentSpecs.Of(flow, problems);
                flow.Stages.ShouldNotBeEmpty(where);
            }
            else if (example.File == ScreensConfig.FilePath)
            {
                var config = ScreensConfig.Parse(example.Text, problems);
                config.Book.ShouldBe(ScreensConfig.DefaultBook, where);
                config.Viewports.Count.ShouldBe(2, where);
            }
            else if (example.File == ".antiphon/review/policy.yaml")
            {
                var file = ReviewTriggerRepoFile.ParsePolicy(example.Text);
                file.Problem.ShouldBeNull(where);
                problems.AddRange(file.Warnings);
                file.Policy.ShouldNotBeNull(where);
                file.Paths.Count.ShouldBe(1, where);
            }
            else
            {
                problems.Add("no parser is known for this file: add one to this test");
            }

            problems.ShouldBeEmpty(where);
        }
    }

    [Test]
    public void The_after_merge_example_declares_a_lane_a_watched_production_and_a_promotion_gate()
    {
        var example = ConfigGuides.Examples().Single(e => e.Guide == "after-merge");
        var problems = new List<string>();
        var flow = FlowParser.Parse("default.yaml", example.Text, problems)!;
        var environments = EnvironmentSpecs.Of(flow, problems);
        problems.ShouldBeEmpty();
        environments.Select(e => e.Key).ShouldBe(["dev", "e2e", "production"]);
        environments.Single(e => e.Key == "production").Production.ShouldBeTrue();
    }

    [Test]
    public void A_guide_renders_its_title_summary_and_the_common_block_with_the_address_filled()
    {
        var guide = ConfigGuides.Find("flows")!;
        var text = ConfigGuides.Render(guide, "https://antiphon.example/");
        text.ShouldStartWith("# Configuration guide: flows\n\n" + guide.Summary);
        text.ShouldContain("## How to use this guide");
        text.ShouldContain("https://antiphon.example/api/flows?repo=");
        text.ShouldNotContain(ByoaGuides.BaseUrlPlaceholder);
        ConfigGuides.Find("FLOWS ").ShouldBe(guide);
        ConfigGuides.Find("secrets").ShouldBeNull();
    }

    [Test]
    public void The_prompt_names_the_guide_carries_the_facts_says_how_to_check_and_asks_for_a_pull_request()
    {
        var prompt = GuidesService.Prompt(ConfigGuides.Find("flows")!, "acme/widgets", "https://antiphon.example",
            ["No flow file at the default branch: the built-in flow (build, code, merge) applies."]);
        prompt.ShouldContain("for the repo acme/widgets: Flows.");
        prompt.ShouldContain("https://antiphon.example/byoa/flows.md");
        prompt.ShouldContain("What Antiphon already knows about acme/widgets:\n- No flow file at the default branch");
        prompt.ShouldContain("3. Check the result: before you push, POST https://antiphon.example/api/config/check with "
            + "{\"file\": \".antiphon/flows/<name>.yaml\", \"text\": \"<the whole file>\"} must answer \"ok\": true with no problems for each flow file you wrote.");
        prompt.ShouldContain("Once the branch is pushed, GET https://antiphon.example/api/flows?repo=acme/widgets&sha=<your branch's commit> must list no problems too.");
        prompt.ShouldContain("Open it as a pull request on a new branch");
        prompt.ShouldContain("Never put a key, token or password");

        var person = GuidesService.Prompt(ConfigGuides.Find("notifications")!, null, "https://antiphon.example", ["I am alice on Antiphon."]);
        person.ShouldContain("https://antiphon.example: Notifications.");
        person.ShouldContain("What Antiphon already knows:\n- I am alice on Antiphon.");
        person.ShouldNotContain("pull request");
    }
}
