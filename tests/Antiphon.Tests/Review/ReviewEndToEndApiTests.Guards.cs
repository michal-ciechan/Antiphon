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
    private const string GuardOrgSha = "8888888888888888888888888888888888888888";

    /// <summary>
    /// GitHub #179 acceptance: the org bundle's <c>layer.yaml</c> locks SEED-0006 (<c>lockChecks</c>) and bounds a policy value; the repo's
    /// <c>.antiphon/review/checks.patch.yaml</c> disables SEED-0006 and SEED-0004. The run refuses the one change (SEED-0006 stays active,
    /// SEED-0004 is disabled), its select summary and stamp say why (the guard, the layer that set it and the layer that tried), the
    /// effective configuration view lists the guard and the decision, and run overrides outside the org's policy guard are a 400.
    /// </summary>
    [Test]
    public async Task A_repo_layer_disabling_a_check_the_org_locks_is_refused_and_the_run_shows_why()
    {
        const int number = 179;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(GuardOrgSha, "company/layer.yaml")] =
            "name: company\nguards:\n  lockChecks: [SEED-0006]\n  policy:\n    - { path: approval.blockMinConfidence, max: 0.8 }\n";
        factory.Host.FileContents[(BaseSha, ".antiphon/review/checks.patch.yaml")] = "disable: [SEED-0006, SEED-0004]\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.1);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            settings.Layers = new ReviewLayerSettings
            {
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Sha = GuardOrgSha },
            };

            // An API write outside the org's policy guard is refused with the guard and the layer that set it.
            using var refused = await client.PostAsJsonAsync("/api/review-runs", new
            {
                host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true,
                policyOverrides = new { approval = new { blockMinConfidence = 0.95 } },
            });
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            var body = await refused.Content.ReadAsStringAsync();
            body.ShouldContain("approval.blockMinConfidence = 0.95 is above org org@888888888888");
            body.ShouldContain("maximum 0.8 (layer.yaml guards.policy[0])");

            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var select = Node(run, 1, "select").GetProperty("summary").GetString()!;
            select.ShouldContain("Guards: repo@aaaaaaaaaaaa: checks.patch.yaml disables check SEED-0006, which is locked by org org@888888888888 (lockChecks SEED-0006)");
            select.ShouldContain("1 patched by layers (1 disabled)");
            var decision = run.GetProperty("configBundles").GetProperty("guards").EnumerateArray().ShouldHaveSingleItem();
            (decision.GetProperty("target").GetString(), decision.GetProperty("change").GetString(), decision.GetProperty("outcome").GetString(),
                decision.GetProperty("layer").GetString(), decision.GetProperty("guardLayer").GetString())
                .ShouldBe(("SEED-0006", "disable", "refused", "repo@aaaaaaaaaaaa", "org org@888888888888"));

            var config = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/config");
            var guards = config.GetProperty("guards");
            guards.GetProperty("rules").EnumerateArray().ShouldContain(r => r.GetProperty("description").GetString() == "lockChecks SEED-0006"
                && r.GetProperty("layer").GetString() == "org org@888888888888");
            guards.GetProperty("decisions").EnumerateArray().ShouldContain(d => d.GetProperty("target").GetString() == "SEED-0006");
            var check = config.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "SEED-0006");
            (check.GetProperty("status").GetString(), check.GetProperty("guard").GetString()).ShouldBe(("active", "lockChecks SEED-0006 by org org@888888888888"));
            config.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "SEED-0004").GetProperty("status").GetString()
                .ShouldBe("disabled");
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            factory.Host.Capabilities = capabilities;
            factory.Host.FileContents.TryRemove((BaseSha, ".antiphon/review/checks.patch.yaml"), out _);
        }
    }
}
