using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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

    /// <summary>
    /// GitHub #303 follow-up: the instance rule takes cap warnings and a notify target (the defaults of every capped scope), a user rule
    /// still refuses them, and the credential profiles list shows each profile's NotifyAtPercent, NotifyAtUsd and Notify.
    /// </summary>
    [Test]
    public async Task C303_the_instance_rule_takes_cap_warnings_and_the_profiles_list_shows_theirs()
    {
        using var client = factory.CreateClient();
        const string instancePath = "/api/review-triggers/rules/instance/default";
        const string profileName = "cap-notify-303";
        var credentials = factory.Services.GetRequiredService<IOptionsMonitor<ReviewCredentialSettings>>().CurrentValue;
        credentials.Profiles[profileName] = new ReviewCredentialProfileSettings
        {
            SpendCapUsd = 100m, NotifyAtPercent = [80], NotifyAtUsd = 90m, Notify = new() { Channel = "slack:CPROF", Users = ["dana"] },
        };
        try
        {
            using (var user = await client.PutAsJsonAsync("/api/review-triggers/rules/user/anyone", new { notifyAtPercent = new[] { 80 } }))
            {
                user.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                (await user.Content.ReadAsStringAsync()).ShouldContain("need instance, org, team or repo scope");
            }
            using (var instance = await client.PutAsJsonAsync(instancePath, new { notifyAtPercent = new[] { 80, 100 }, notify = new { channel = "slack:CINST" } }))
                instance.StatusCode.ShouldBe(HttpStatusCode.OK, await instance.Content.ReadAsStringAsync());
            var settings = (await client.GetFromJsonAsync<JsonElement>(instancePath)).GetProperty("settings");
            settings.GetProperty("notifyAtPercent").EnumerateArray().Select(p => p.GetInt32()).ShouldBe([80, 100]);
            settings.GetProperty("notify").GetProperty("channel").GetString().ShouldBe("slack:CINST");

            var profiles = (await client.GetFromJsonAsync<JsonElement>("/api/review-runs/credential-profiles")).EnumerateArray().ToList();
            var profile = profiles.Single(p => p.GetProperty("name").GetString() == profileName);
            profile.GetProperty("notifyAtPercent").EnumerateArray().Select(p => p.GetInt32()).ShouldBe([80]);
            profile.GetProperty("notifyAtUsd").GetDecimal().ShouldBe(90m);
            profile.GetProperty("notify").GetProperty("channel").GetString().ShouldBe("slack:CPROF");
            profile.GetProperty("notify").GetProperty("users").EnumerateArray().Select(u => u.GetString()).ShouldBe(["dana"]);
            var fallback = profiles.Single(p => p.GetProperty("name").GetString() == ReviewCredentialSettings.DefaultProfile);
            fallback.GetProperty("notifyAtPercent").GetArrayLength().ShouldBe(0, "a profile without warnings lists none");
        }
        finally
        {
            credentials.Profiles.Remove(profileName);
            await client.DeleteAsync(instancePath);
        }
    }
}
