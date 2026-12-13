using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Screens;
using Antiphon.Server.Application.Services;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #241: the configuration guides stay true. Every example in a guide names its file (<c>```yaml file=...</c>) and is read here by
/// the parser Antiphon reads that file with, so a format change breaks the build instead of leaving a guide wrong. GitHub #242: each
/// example is also checked through <c>POST /api/config/check</c> with a key that holds only <c>reviews.read</c>, as an agent checks a file
/// it has not pushed.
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

    [Test]
    [Category("Integration")]
    [ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
    public async Task Every_guide_example_checks_clean_through_the_route_with_a_key_that_only_reads(AntiphonWebAppFactory factory)
    {
        await factory.ResetAsync();
        using var client = factory.CreateClient();
        var reader = await KeyAsync(client, "reviews.read");

        foreach (var example in ConfigGuides.Examples())
        {
            var (status, result) = await CheckAsync(client, reader, example.File, example.Text);
            status.ShouldBe(HttpStatusCode.OK, $"{example.Guide} {example.File}");
            result!.Ok.ShouldBeTrue($"{example.Guide} {example.File}: {string.Join("; ", result.Problems)}");
            result.File.ShouldBe(example.File);
            result.Read.ShouldNotBeEmpty();
        }

        // A flow the agent has not pushed, with a mistake: the key sees what the catalog would report, with nothing pushed or stored.
        var (_, broken) = await CheckAsync(client, reader, ".antiphon/flows/default.yaml", "name: default\nstages:\n  - id: code\n    review: kode\n");
        broken!.Ok.ShouldBeFalse();
        broken.Problems.ShouldContain(p => p.Contains("review 'kode' is not one of"));

        // The route reads nothing stored, so a key of any area may call it; a file Antiphon does not read is refused as such.
        var cards = await KeyAsync(client, "cards.read");
        (await CheckAsync(client, cards, ".antiphon/screens.yaml", "book: true\n")).Status.ShouldBe(HttpStatusCode.OK);
        (await CheckAsync(client, cards, "README.md", "# hello")).Status.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static async Task<string> KeyAsync(HttpClient client, string scope)
    {
        var response = await client.PostAsJsonAsync("/api/byoa/keys", new { name = $"config check {scope}", scopes = new[] { scope } });
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("secret").GetString()!;
    }

    private static async Task<(HttpStatusCode Status, ConfigCheckDto? Result)> CheckAsync(HttpClient client, string key, string file, string text)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/config/check") { Content = JsonContent.Create(new { file, text }) };
        request.Headers.Add("X-Antiphon-Api-Key", key);
        using var response = await client.SendAsync(request);
        return (response.StatusCode, response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadFromJsonAsync<ConfigCheckDto>(Web) : null);
    }
}
