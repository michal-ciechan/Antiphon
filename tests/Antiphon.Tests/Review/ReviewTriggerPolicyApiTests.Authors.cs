using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public sealed partial class ReviewTriggerPolicyApiTests
{
    [Test]
    public async Task C272_an_org_rule_excludes_bot_authors_and_explain_names_the_rule()
    {
        const string repo = "author-org/service";
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 8721);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity?.Invoke(target);
        using var client = factory.CreateClient();
        var enrollment = $"/api/review-triggers/repos/{Uri.EscapeDataString(identity.Key)}/enrollment";
        const string rulePath = "/api/review-triggers/rules/org/author-org";
        try
        {
            using (var user = await client.PutAsJsonAsync("/api/review-triggers/rules/user/anyone", new { skipAuthors = new[] { "*[bot]" } }))
                user.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using (var bad = await client.PutAsJsonAsync(rulePath, new { skipAuthors = new[] { "two words" } }))
                bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await client.PutAsJsonAsync(enrollment, new { enrolled = true, repo })).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync(rulePath, new { skipAuthors = new[] { "dependency-bot", "*[bot]" } })).EnsureSuccessStatusCode();

            var bot = await Explain("renovate[bot]");
            bot.GetProperty("result").GetString().ShouldBe("Ignore");
            bot.GetProperty("reason").GetString().ShouldBe("Not reviewed: author is excluded (org author-org)");
            (await Explain("copilot-agent")).GetProperty("result").GetString().ShouldBe("StartRun");
        }
        finally
        {
            await client.DeleteAsync(rulePath);
            await client.PutAsJsonAsync(enrollment, new { enrolled = false });
            factory.Host.RepositoryIdentity = originalIdentity;
        }

        async Task<JsonElement> Explain(string author)
        {
            using var response = await client.PostAsJsonAsync("/api/review-triggers/explain",
                new { repo, facts = new ReviewTriggerFacts(author, false, "main", [], "head") });
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
