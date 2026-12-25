using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>The repo of the GitHub #280 queue filter runs.</summary>
    private const string QueueFilterRepo = "acme/queue-filters";

    /// <summary>
    /// GitHub #280 through the API: a configured default-on <c>-author:*[bot]</c> chip is offered with the qualifier reference; its query
    /// on <c>GET /api/review-runs?q=</c> hides the bot's run and leaving it out shows it; intake stores the PR's labels and size for
    /// <c>label:</c> and <c>size:</c>; OR, parentheses and severity combine; an unknown qualifier is a 400 naming it, on the queue too;
    /// and a viewer's own saved filter and toggles are checked, kept and read back.
    /// </summary>
    [Test]
    public async Task C280_queue_filter_chips_and_the_query_syntax_filter_the_runs_list_and_the_queue()
    {
        const int human = 2801, bot = 2802;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var humanPr = factory.Host.Open(human, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        humanPr.Labels.Add("needs-review");
        factory.Host.Open(bot, "Bump Lease.Core to 2.1", "renovate[bot]", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        foreach (var number in new[] { human, bot })
        {
            factory.Reviewer.Script(number, 1, MixedGroup,
                new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."));
        }

        using var client = factory.CreateClient();
        try
        {
            policy.QueueFilters = [new() { Name = "Hide bots", Query = "-author:*[bot]", Default = "on", Icon = "robot" }];
            var humanRun = await StartAsync(client, QueueFilterRepo, human);
            var botRun = await StartAsync(client, QueueFilterRepo, bot);
            await WaitForAsync(client, humanRun, "AwaitingFixes");
            await WaitForAsync(client, botRun, "AwaitingFixes");

            // The chip, from the instance policy, with the qualifier reference for the "?" help.
            using (var chips = await client.GetAsync("/api/review-queue-filters"))
            {
                chips.StatusCode.ShouldBe(HttpStatusCode.OK, await chips.Content.ReadAsStringAsync());
                var body = await chips.Content.ReadFromJsonAsync<JsonElement>();
                var chip = body.GetProperty("filters").EnumerateArray().ShouldHaveSingleItem();
                chip.GetProperty("name").GetString().ShouldBe("Hide bots");
                chip.GetProperty("query").GetString().ShouldBe("-author:*[bot]");
                chip.GetProperty("defaultOn").GetBoolean().ShouldBeTrue();
                chip.GetProperty("source").GetString().ShouldBe("instance");
                body.GetProperty("qualifiers").GetArrayLength().ShouldBe(ReviewRunQuery.Reference.Count);
            }

            (await RunNumbersAsync(client, "-author:*[bot]")).ShouldBe([human], "the default-on chip hides the bot's run");
            (await RunNumbersAsync(client, null)).ShouldBe([bot, human], ignoreOrder: true, "toggled off, the bot's run shows");
            (await RunNumbersAsync(client, "label:needs-*")).ShouldBe([human]);
            (await RunNumbersAsync(client, "(author:dana OR bot:true) severity:major size:XS,S,M,L,XL")).ShouldBe([bot, human], ignoreOrder: true);
            (await RunNumbersAsync(client, "-(author:dana OR bot:true)")).ShouldBeEmpty();
            (await RunNumbersAsync(client, "Bump status:awaiting-fixes open:>0")).ShouldBe([bot], "free text matches the title");

            using (var list = await client.GetAsync($"/api/review-runs?repo={QueueFilterRepo}&q=label:needs-review"))
            {
                var subject = (await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray().ShouldHaveSingleItem()
                    .GetProperty("subject");
                subject.GetProperty("labels").EnumerateArray().Select(l => l.GetString()).ShouldBe(["needs-review"]);
                subject.GetProperty("size").GetString().ShouldNotBeNullOrEmpty();
                subject.GetProperty("isDraft").GetBoolean().ShouldBeFalse();
            }

            foreach (var path in new[] { "/api/review-runs?q=nope:1", "/api/review-queue?scope=All&q=nope:1" })
            {
                using var refused = await client.GetAsync(path);
                refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, path);
                var error = await refused.Content.ReadAsStringAsync();
                error.ShouldContain("invalid_query");
                error.ShouldContain("Unknown qualifier", Case.Sensitive);
                error.ShouldContain("nope:", Case.Sensitive);
            }

            using (var queue = await client.GetAsync("/api/review-queue?scope=All&q=-author:*[bot]"))
                queue.StatusCode.ShouldBe(HttpStatusCode.OK, await queue.Content.ReadAsStringAsync());

            // The viewer's own filter and toggle: checked, kept, read back.
            using (var refused = await client.SendAsync(Request(HttpMethod.Put, "/api/review-queue-filters", "pat",
                       new { saved = new[] { new { name = "Broken", query = "round:>x" } } })))
            {
                refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                (await refused.Content.ReadAsStringAsync()).ShouldContain("not a number");
            }

            using (var saved = await client.SendAsync(Request(HttpMethod.Put, "/api/review-queue-filters", "pat",
                       new { saved = new[] { new { name = "Mine to review", query = "waiting:me" } }, on = new Dictionary<string, bool> { ["Hide bots"] = false } })))
                saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            using (var mine = await client.SendAsync(Request(HttpMethod.Get, "/api/review-queue-filters", "pat", new { })))
            {
                var body = await mine.Content.ReadFromJsonAsync<JsonElement>();
                var own = body.GetProperty("saved").EnumerateArray().ShouldHaveSingleItem();
                own.GetProperty("name").GetString().ShouldBe("Mine to review");
                own.GetProperty("source").GetString().ShouldBe("mine");
                body.GetProperty("on").GetProperty("Hide bots").GetBoolean().ShouldBeFalse();
            }
        }
        finally
        {
            policy.QueueFilters = null;
        }
    }

    /// <summary>The PR numbers <c>GET /api/review-runs</c> lists for the queue filter repo with this query.</summary>
    private static async Task<int[]> RunNumbersAsync(HttpClient client, string? q)
    {
        using var list = await client.GetAsync($"/api/review-runs?repo={QueueFilterRepo}" + (q is null ? "" : "&q=" + Uri.EscapeDataString(q)));
        list.StatusCode.ShouldBe(HttpStatusCode.OK, await list.Content.ReadAsStringAsync());
        return (await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray()
            .Select(r => r.GetProperty("subject").GetProperty("prNumber").GetInt32()).ToArray();
    }
}
