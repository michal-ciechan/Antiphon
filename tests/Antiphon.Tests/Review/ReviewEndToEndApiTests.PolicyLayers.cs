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
    /// <summary>
    /// GitHub #160 end to end: a run's <c>policyOverrides</c> are stamped on it and drive its steps (the approval bar lets the bot
    /// approve over a minor); <c>GET /api/review-runs/{id}/policy</c> names each value's layer; an override below an instance guard
    /// is a 400; and a workflow graph layer written through the API applies to the next run with no restart, with its revisions.
    /// </summary>
    [Test]
    public async Task Run_overrides_and_a_graph_layer_are_stamped_on_the_run_and_drive_its_approval_bar()
    {
        var instance = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();

        var pr = OpenMinorPr(16001);
        var id = await StartWithOverridesAsync(client, 16001, new { approval = new { blockAtLeast = "major" } });
        var run = await WaitForGateAsync(client, id, "MergeGate");
        Node(run, 1, "bot-approve").GetProperty("summary").GetString()!.ShouldContain("approved over advice: F1 minor");
        pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
        var policy = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/policy");
        policy.GetProperty("stamped").GetBoolean().ShouldBeTrue();
        policy.GetProperty("hash").GetString()!.Length.ShouldBe(64);
        PolicyValue(policy, "approval.blockAtLeast").ShouldBe(("run", "\"major\""));
        PolicyValue(policy, "post[round=2].minConfidence").ShouldBe(("default", "0.65"));

        OpenMinorPr(16002);
        instance.Guards.Add(new ReviewPolicyGuard { Path = "post[*].minConfidence", Min = 0.3 });
        try
        {
            using var refused = await client.PostAsJsonAsync("/api/review-runs", new
            {
                host = "GitHub", repo = "acme/widgets", prNumber = 16002, policyOverrides = new { post = new[] { new { round = 1, minConfidence = 0.1 } } },
            });
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await refused.Content.ReadAsStringAsync()).ShouldContain("below the instance minimum 0.3");
        }
        finally
        {
            instance.Guards.Clear();
        }

        var graph = run.GetProperty("workflowRevisionId").GetString()!;
        try
        {
            using var written = await client.PutAsJsonAsync($"/api/review-policy/layers/graph/{graph}",
                new { policy = new { approval = new { blockAtLeast = "major" } }, reason = "advice below major" });
            written.StatusCode.ShouldBe(HttpStatusCode.OK, await written.Content.ReadAsStringAsync());

            var next = OpenMinorPr(16003);
            var nextId = await StartAsync(client, "acme/widgets", 16003);
            var nextRun = await WaitForGateAsync(client, nextId, "MergeGate");
            Node(nextRun, 1, "bot-approve").GetProperty("summary").GetString()!.ShouldContain("approved over advice: F1 minor");
            next.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            var nextPolicy = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{nextId}/policy");
            PolicyValue(nextPolicy, "approval.blockAtLeast").ShouldBe(("graph", "\"major\""));
        }
        finally
        {
            (await client.DeleteAsync($"/api/review-policy/layers/graph/{graph}?reason=done")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        var revisions = await client.GetFromJsonAsync<JsonElement>($"/api/review-policy/layers/graph/{graph}/revisions");
        revisions.EnumerateArray().Select(r => (r.GetProperty("revision").GetInt32(), r.GetProperty("deleted").GetBoolean(),
            r.GetProperty("updatedBy").GetString())).ShouldBe([(2, true, "ops"), (1, false, "ops")]);
        var diff = await client.GetFromJsonAsync<JsonElement>($"/api/review-policy/layers/graph/{graph}/diff?from=1&to=2");
        diff.EnumerateArray().Single().GetProperty("path").GetString().ShouldBe("approval.blockAtLeast");
    }

    private static async Task<string> StartWithOverridesAsync(HttpClient client, int number, object overrides)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = "acme/widgets", prNumber = number, policyOverrides = overrides });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static (string Source, string Value) PolicyValue(JsonElement policy, string path)
    {
        var value = policy.GetProperty("values").EnumerateArray().Single(v => v.GetProperty("path").GetString() == path);
        return (value.GetProperty("source").GetString()!, value.GetProperty("value").GetRawText());
    }

    private const string PolicyOrgSha = "2602602602602602602602602602602602602602";

    /// <summary>
    /// GitHub #260: an org bundle's <c>policy.yaml</c> sets <c>proxyAnchor</c>. The policy preview reports the bundle value, set by
    /// the org layer, and agrees with the config preview on every policy key (the same hash).
    /// </summary>
    [Test]
    public async Task The_policy_preview_applies_an_org_bundle_policy_and_agrees_with_the_config_preview()
    {
        factory.Host.FileContents[(PolicyOrgSha, "policy.yaml")] = "policy:\n  proxyAnchor: any-file\n";
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var layersBefore = settings.Layers;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            settings.Layers = new ReviewLayerSettings
            {
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-org", Path = ".", Sha = PolicyOrgSha },
            };

            using var policyResponse = await client.PostAsJsonAsync("/api/review-policy/preview", new { repo = "acme/widgets" });
            policyResponse.StatusCode.ShouldBe(HttpStatusCode.OK, await policyResponse.Content.ReadAsStringAsync());
            var policy = await policyResponse.Content.ReadFromJsonAsync<JsonElement>();
            PolicyValue(policy, "proxyAnchor").ShouldBe(("org", "\"any-file\""));
            policy.GetProperty("layers").EnumerateArray()
                .ShouldContain(l => l.GetProperty("layer").GetString() == "org" && l.GetProperty("applied").GetBoolean());

            using var configResponse = await client.PostAsJsonAsync("/api/review-config/preview", new { repo = "acme/widgets" });
            configResponse.StatusCode.ShouldBe(HttpStatusCode.OK, await configResponse.Content.ReadAsStringAsync());
            var config = (await configResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("policy");
            policy.GetProperty("hash").GetString().ShouldBe(config.GetProperty("hash").GetString());
            foreach (var value in config.GetProperty("values").EnumerateArray())
            {
                var path = value.GetProperty("path").GetString()!;
                PolicyValue(policy, path).ShouldBe((value.GetProperty("source").GetString()!, value.GetProperty("value").GetRawText()), path);
            }
        }
        finally
        {
            settings.Layers = layersBefore;
            factory.Host.Capabilities = capabilities;
        }
    }
}
