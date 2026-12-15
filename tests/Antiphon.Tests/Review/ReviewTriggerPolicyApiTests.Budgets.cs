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
    public async Task C273_spend_and_round_budgets_are_validated_shown_and_named_by_explain()
    {
        const string repo = "spend-org/service";
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 8732);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity?.Invoke(target);
        using var client = factory.CreateClient();
        var enrollment = $"/api/review-triggers/repos/{Uri.EscapeDataString(identity.Key)}/enrollment";
        const string rulePath = "/api/review-triggers/rules/org/spend-org";
        try
        {
            using (var user = await client.PutAsJsonAsync("/api/review-triggers/rules/user/anyone", new { maxUsdPerDay = 5 }))
                user.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using (var negative = await client.PutAsJsonAsync(rulePath, new { maxRoundsPerDay = -1 }))
                negative.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await client.PutAsJsonAsync(enrollment, new { enrolled = true, repo })).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync(rulePath, new { maxUsdPerDay = 0 })).EnsureSuccessStatusCode();

            var spend = await Explain();
            spend.GetProperty("result").GetString().ShouldBe("Ignore");
            spend.GetProperty("reason").GetString().ShouldBe("Daily spend budget for org spend-org reached ($0.00 of $0.00)");
            var rule = await client.GetFromJsonAsync<JsonElement>(rulePath);
            rule.GetProperty("settings").GetProperty("maxUsdPerDay").GetDecimal().ShouldBe(0m);
            rule.GetProperty("roundsToday").GetInt32().ShouldBe(0);
            rule.GetProperty("spentTodayUsd").GetDecimal().ShouldBe(0m);
            var inherited = await client.GetFromJsonAsync<JsonElement>(rulePath + "/inherited");
            inherited.GetProperty("spentTodayUsd").GetDecimal().ShouldBe(0m);

            (await client.PutAsJsonAsync(rulePath, new { maxRoundsPerDay = 0, maxUsdPerDay = 10 })).EnsureSuccessStatusCode();
            (await Explain()).GetProperty("reason").GetString().ShouldBe("Daily round budget for org spend-org reached (0 rounds)");
            (await client.PutAsJsonAsync(rulePath, new { maxRoundsPerDay = 50, maxUsdPerDay = 10 })).EnsureSuccessStatusCode();
            (await Explain()).GetProperty("result").GetString().ShouldBe("StartRun");
        }
        finally
        {
            await client.DeleteAsync(rulePath);
            await client.PutAsJsonAsync(enrollment, new { enrolled = false });
            factory.Host.RepositoryIdentity = originalIdentity;
        }

        async Task<JsonElement> Explain()
        {
            using var response = await client.PostAsJsonAsync("/api/review-triggers/explain",
                new { repo, facts = new ReviewTriggerFacts("bob", false, "main", [], "head") });
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
