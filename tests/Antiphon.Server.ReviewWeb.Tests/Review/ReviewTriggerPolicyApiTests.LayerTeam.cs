using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public sealed partial class ReviewTriggerPolicyApiTests
{
    [Test]
    public async Task C271_a_layer_team_selector_enrolls_the_teams_repos_and_a_codeowners_change_unenrolls_them()
    {
        using var client = factory.CreateClient();
        const string owner = "layer-org";
        const string payments = owner + "/payments-svc", platform = owner + "/platform-svc", manual = owner + "/manual";
        var issuer = new Uri("https://github.example/api/v3/");
        var paymentsId = new CodeHostRepositoryIdentity(issuer, 8711).Key;
        var platformId = new CodeHostRepositoryIdentity(issuer, 8712).Key;
        var manualId = new CodeHostRepositoryIdentity(issuer, 8713).Key;
        var rulePath = $"/api/review-triggers/rules/org/{owner}";
        var teamPath = $"/api/review-triggers/rules/team/{Uri.EscapeDataString(owner + "/payments")}";
        var policy = factory.Services.GetRequiredService<ReviewTriggerSnapshot>();
        var dispatcher = factory.Services.GetRequiredService<ReviewTriggerDispatcher>();
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var originalCapabilities = factory.Host.Capabilities;
        var originalTemplate = factory.Host.TemplateEvidence;
        var originalBranch = factory.Host.RepositoryBranch;
        var heads = new Dictionary<string, string>
        {
            [payments] = new('c', 40), [platform] = new('d', 40), [manual] = new('e', 40),
        };
        factory.Host.Capabilities = originalCapabilities with { CanReadFiles = true };
        factory.Host.TemplateEvidence = (target, kind, _) => heads.ContainsKey(target.Repo) && kind == CodeHostTemplateEvidence.DefaultBranch
            ? ["main"] : originalTemplate?.Invoke(target, kind, "");
        factory.Host.RepositoryBranch = (target, branch) => heads.TryGetValue(target.Repo, out var head) && branch == "main"
            ? new(head, head, 0, 0) : originalBranch!(target, branch);
        // The layer team is the first owner on the catch-all line: payments leads payments-svc; platform leads platform-svc,
        // where payments is only a secondary approver.
        factory.Host.FileContents[(heads[payments], ".github/CODEOWNERS")] = "* @layer-org/payments @layer-org/platform";
        factory.Host.FileContents[(heads[platform], ".github/CODEOWNERS")] = "* @layer-org/platform @layer-org/payments";
        factory.Host.FileContents[(heads[manual], ".github/CODEOWNERS")] = "* @layer-org/payments";
        try
        {
            await store.SetEnrollmentAsync(new(ReviewHost.GitHub, manualId, manual, owner, true, "ops", DateTimeOffset.UtcNow), default);
            foreach (var (name, key) in new[] { (payments, 8711), (platform, 8712) })
                await Send("repository", "edited", new { repository = Repository(name, key) });

            using (var bad = await client.PutAsJsonAsync(rulePath, new { enrollBySelector = true, selector = new { layerTeam = "not a team" } }))
                bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using (var position = await client.PutAsJsonAsync(teamPath, new { ownerPosition = "second", appliesTo = new[] { "owners" } }))
                position.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using (var withoutOwners = await client.PutAsJsonAsync(teamPath, new { ownerPosition = "first" }))
                withoutOwners.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await client.PutAsJsonAsync(teamPath, new { ownerPosition = "first", appliesTo = new[] { "owners" } })).EnsureSuccessStatusCode();
            (await client.DeleteAsync(teamPath)).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync(rulePath, new { start = "command", enrollBySelector = true,
                selector = new { layerTeam = "@Layer-Org/Payments" } })).EnsureSuccessStatusCode();
            (await client.GetFromJsonAsync<JsonElement>(rulePath)).GetProperty("settings").GetProperty("selector")
                .GetProperty("layerTeam").GetString().ShouldBe("layer-org/payments");

            await policy.WarmEnrollmentLayerTeamsAsync(await policy.GetAsync(default), default);
            await policy.ReloadAsync(default);
            var rows = await store.RepositoriesAsync(default);
            rows.Single(row => row.RepositoryId == paymentsId).EnrolledBy.ShouldBe("selector:" + owner);
            rows.Single(row => row.RepositoryId == platformId).Enrolled.ShouldBeFalse();
            rows.Single(row => row.RepositoryId == manualId).EnrolledBy.ShouldBe("ops");
            (await policy.WarmEnrollmentLayerTeamsAsync(await policy.GetAsync(default), default)).ShouldBeFalse();

            var facts = new ReviewTriggerFacts("dana", false, "main", [], "head");
            using (var explain = await client.PostAsJsonAsync("/api/review-triggers/explain", new { repo = payments, facts }))
            {
                explain.EnsureSuccessStatusCode();
                var decision = await explain.Content.ReadFromJsonAsync<JsonElement>();
                decision.GetProperty("effective").GetProperty("start").GetString().ShouldBe("Command");
                var enrollment = decision.GetProperty("enrollment").GetString().ShouldNotBeNull();
                enrollment.ShouldContain($"{owner} org rule's selector: layer team layer-org/payments");
                enrollment.ShouldContain("The repo's layer team is layer-org/payments (.github/CODEOWNERS)");
            }

            heads[payments] = new('f', 40);
            factory.Host.FileContents[(heads[payments], ".github/CODEOWNERS")] = "* @layer-org/platform";
            await Send("push", null, new { @ref = "refs/heads/main", after = heads[payments], repository = Repository(payments, 8711),
                head_commit = new { modified = new[] { ".github/CODEOWNERS" } } });
            rows = await store.RepositoriesAsync(default);
            var handedOver = rows.Single(row => row.RepositoryId == paymentsId);
            handedOver.Enrolled.ShouldBeFalse();
            handedOver.EnrolledBy.ShouldBeNull();
            rows.Single(row => row.RepositoryId == manualId).EnrolledBy.ShouldBe("ops");
        }
        finally
        {
            factory.Host.Capabilities = originalCapabilities;
            factory.Host.TemplateEvidence = originalTemplate;
            factory.Host.RepositoryBranch = originalBranch;
            await client.DeleteAsync(rulePath);
            await client.DeleteAsync(teamPath);
            await store.SetEnrollmentAsync(new(ReviewHost.GitHub, manualId, manual, owner, false, "ops", DateTimeOffset.UtcNow), default);
        }

        static object Repository(string name, int key) => new { id = key, full_name = name, default_branch = "main",
            topics = new[] { "service" } };

        async Task Send(string type, string? action, object payload)
        {
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), Guid.NewGuid().ToString(), false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }
}
