using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>The repo whose entry sets <c>SummaryShape</c> layout with its own <c>SummaryLayout</c> (GitHub #278 follow-up).</summary>
    private const string LayoutRepo = "acme/summary-layout";

    /// <summary>
    /// GitHub #278 (operator follow-up) through the real Publish step and the API: a repo's SummaryLayout posts round 1's summary folded
    /// under its own title with its sections in order; the template preview renders another layout against the stored run (and names a
    /// layout's problems as a 400); and a viewer's own layout is checked, saved and read back, without changing what was posted.
    /// </summary>
    [Test]
    public async Task C278_a_summary_layout_shapes_the_posted_summary_and_previews_against_the_stored_run()
    {
        const int number = 2781;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Repos[LayoutRepo] = new()
            {
                SummaryShape = "layout",
                SummaryLayout = new()
                {
                    Title = "{{verdict.emoji}} {{run.link}} · round {{round}} · {{verdict.label}} · {{counts.open}} open{{#if counts.blocker}} · blockers{{/if}}",
                    Sections = ["findings", "stillOpen"],
                    Emoji = new() { Major = ":warning:" },
                },
            };
            var id = await StartAsync(client, LayoutRepo, number);
            await WaitForAsync(client, id, "AwaitingFixes");
            var link = $"https://antiphon.test/reviews/{id}";
            var posted = pr.Read(p => p.Reviews.ShouldHaveSingleItem()).Body;
            posted.ShouldStartWith($"<details><summary>:warning: <a href=\"{link}\">Antiphon review</a> · round 1 · MAJOR · 1 open</summary>", Case.Sensitive);
            posted.ShouldContain("Findings:");
            posted.ShouldNotContain("**Antiphon review**, round", Case.Sensitive, "the layout's title replaces the heading");

            // Another layout previewed against the stored run: open, its own title; nothing is posted.
            using (var preview = await client.PostAsJsonAsync($"/api/review-runs/{id}/template-preview",
                       new { template = "summary-layout", text = "collapsed: false\ntitle: \"{{verdict.label}} for {{pr.number}}\"\nsections: [findings]", comment = "publish" }))
            {
                preview.StatusCode.ShouldBe(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
                var rendered = (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rendered").GetString()!;
                rendered.ShouldStartWith($"MAJOR for #{number}");
                rendered.ShouldContain("Findings:");
                rendered.ShouldNotContain("<details><summary>MAJOR");
            }
            using (var approval = await client.PostAsJsonAsync($"/api/review-runs/{id}/template-preview",
                       new { template = "summary-layout", text = "approval: { title: \"{{verdict.label}} round {{round}}\" }", comment = "approval" }))
            {
                approval.StatusCode.ShouldBe(HttpStatusCode.OK, await approval.Content.ReadAsStringAsync());
                (await approval.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rendered").GetString()!
                    .ShouldStartWith("<details><summary>APPROVED round 1</summary>");
            }
            using (var bad = await client.PostAsJsonAsync($"/api/review-runs/{id}/template-preview",
                       new { template = "summary-layout", text = "sections: [overview]\ntitle: \"{{nope}}\"" }))
            {
                bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                var error = await bad.Content.ReadAsStringAsync();
                error.ShouldContain("invalid_review_template");
                error.ShouldContain("must name findings");
                error.ShouldContain("nope", Case.Sensitive, "every problem is named");
            }
            pr.Read(p => p.Reviews.Count).ShouldBe(1, "a preview posts nothing");

            // A viewer's own layout: checked, saved, read back, cleared.
            using (var refused = await client.SendAsync(Request(HttpMethod.Put, "/api/review-preferences/summary-layout", "pat",
                       new { summaryLayout = "titel: x" })))
                refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using (var saved = await client.SendAsync(Request(HttpMethod.Put, "/api/review-preferences/summary-layout", "pat",
                       new { summaryLayout = "title: \"{{verdict.label}}\"" })))
                saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            using (var mine = await client.SendAsync(Request(HttpMethod.Get, "/api/review-preferences", "pat", new { })))
                (await mine.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("summaryLayout").GetString().ShouldBe("title: \"{{verdict.label}}\"");
            using (var cleared = await client.SendAsync(Request(HttpMethod.Put, "/api/review-preferences/summary-layout", "pat",
                       new { summaryLayout = (string?)null })))
                (await cleared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("summaryLayout").ValueKind.ShouldBe(JsonValueKind.Null);
        }
        finally
        {
            policy.Repos.Remove(LayoutRepo);
        }
    }
}
