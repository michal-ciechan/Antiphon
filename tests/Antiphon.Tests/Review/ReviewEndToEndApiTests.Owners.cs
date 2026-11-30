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
    /// <summary>GitHub #75: intake stores the owners a fallback gives and says where they came from.</summary>
    [Test]
    public async Task Intake_records_fallback_owners_and_their_source_on_the_run()
    {
        const int number = 110;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var original = settings.Owners;
        factory.Host.Open(number, "Owners fixture", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Offline = true;
        using var client = factory.CreateClient();
        try
        {
            settings.Owners = new ReviewOwnerSettings
            {
                Fallbacks = [ReviewOwnerSettings.Fixed],
                Repos = { ["acme/widgets"] = new() { Owners = ["@acme/widgets-team", "erin"] } },
            };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            var subject = run.GetProperty("subject");
            subject.GetProperty("owners").EnumerateArray().Select(o => (o.GetProperty("kind").GetString(), o.GetProperty("name").GetString()))
                .ShouldBe([("Team", "@acme/widgets-team"), ("User", "erin")]);
            subject.GetProperty("ownersSource").GetString().ShouldBe("no CODEOWNERS; fallback: Review:Owners:Repos:acme/widgets",
                "the scripted host reads no files, so there is no CODEOWNERS");
            Node(run, 1, "intake").GetProperty("summary").GetString()!
                .ShouldContain("Owners: @acme/widgets-team, erin (no CODEOWNERS; fallback: Review:Owners:Repos:acme/widgets)");
        }
        finally
        {
            settings.Owners = original;
        }
    }
}
