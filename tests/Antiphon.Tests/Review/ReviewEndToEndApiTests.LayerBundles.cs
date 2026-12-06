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
    private const string OrgBundleSha = "4444444444444444444444444444444444444444";

    /// <summary>
    /// GitHub #174: with an org bundle configured, intake stamps the bundle (repo, folder, pinned commit, hash) on the run, the
    /// bundle's reviewer prompt reaches every pack after the instance layers, and its checks.patch.yaml disables an inherited check.
    /// </summary>
    [Test]
    public async Task An_org_bundle_is_stamped_on_the_run_and_its_prompt_and_check_patch_reach_the_review()
    {
        const int number = 174;
        factory.Host.Open(number, "Round the money once", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(OrgBundleSha, "company/prompts/reviewer.md")] = "Org layer rule: money is never a float.";
        factory.Host.FileContents[(OrgBundleSha, "company/checks.patch.yaml")] = "disable: [SEED-0006]\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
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
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Sha = OrgBundleSha },
            };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var bundle = run.GetProperty("configBundles").GetProperty("bundles").EnumerateArray().ShouldHaveSingleItem();
            (bundle.GetProperty("kind").GetString(), bundle.GetProperty("repo").GetString(), bundle.GetProperty("path").GetString(),
                bundle.GetProperty("sha").GetString(), bundle.GetProperty("pinned").GetBoolean())
                .ShouldBe(("org", "acme/review-config", "company", OrgBundleSha, true));
            bundle.GetProperty("hash").GetString()!.Length.ShouldBe(64);

            var packs = factory.Reviewer.Requests.Where(r => r.RunId.ToString() == id).Select(r => r.Pack).ToList();
            packs.ShouldNotBeEmpty();
            packs.ShouldAllBe(p => p.Contains("Org layer rule: money is never a float."));
            Node(run, 1, "packs").GetProperty("summary").GetString()!.ShouldContain("layer org org@444444444444");
            var select = Node(run, 1, "select").GetProperty("summary").GetString()!;
            select.ShouldContain("1 patched by layers (1 disabled)");
            select.ShouldNotContain("SEED-0006 (");
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            factory.Host.Capabilities = capabilities;
        }
    }

    private const string FacetBundleSha = "5555555555555555555555555555555555555555";

    /// <summary>
    /// GitHub #175: a PR touching only C# (and its tests) gets the csharp facet and not the k8s facet; the run's stamp and intake
    /// step show both decisions with their file counts, and the facet's reviewer prompt reaches every pack. A layer selection that
    /// names no org/team is refused before the run exists.
    /// </summary>
    [Test]
    public async Task A_csharp_pr_gets_the_csharp_facet_not_the_k8s_facet_and_the_run_shows_both_decisions()
    {
        const int number = 175;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(FacetBundleSha, "facets/csharp/layer.yaml")] = "name: csharp\nselectors: { languages: [csharp] }\n";
        factory.Host.FileContents[(FacetBundleSha, "facets/csharp/prompts/reviewer.md")] = "C# facet rule: never async void.";
        factory.Host.FileContents[(FacetBundleSha, "facets/k8s/layer.yaml")] = "name: k8s\nselectors: { globs: [\"**/kustomization.yaml\"] }\n";
        factory.Host.FileContents[(FacetBundleSha, "facets/k8s/prompts/reviewer.md")] = "K8s facet rule.";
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
                Facets = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "facets/{facet}", Sha = FacetBundleSha },
            };

            using var refused = await client.PostAsJsonAsync("/api/review-runs",
                new { host = "GitHub", repo = "acme/widgets", prNumber = number, layerSelection = new { facets = new[] { "../k8s" } } });
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await refused.Content.ReadAsStringAsync());

            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var stamp = run.GetProperty("configBundles");
            var facet = stamp.GetProperty("facets").EnumerateArray().ShouldHaveSingleItem();
            (facet.GetProperty("name").GetString(), facet.GetProperty("files").GetInt32(), facet.GetProperty("of").GetInt32()).ShouldBe(("csharp", 1, 1));
            var skipped = stamp.GetProperty("skippedFacets").EnumerateArray().ShouldHaveSingleItem();
            (skipped.GetProperty("name").GetString(), skipped.GetProperty("selected").GetBoolean()).ShouldBe(("k8s", false));
            skipped.GetProperty("reason").GetString().ShouldBe("0 of 1 production files match globs **/kustomization.yaml");
            var bundle = stamp.GetProperty("bundles").EnumerateArray().ShouldHaveSingleItem();
            (bundle.GetProperty("kind").GetString(), bundle.GetProperty("path").GetString(), bundle.GetProperty("sha").GetString())
                .ShouldBe(("facet", "facets/csharp", FacetBundleSha));
            Node(run, 1, "intake").GetProperty("summary").GetString()!
                .ShouldContain("Layers: facet csharp (1 of 1 production files match languages csharp); not k8s (0 of 1 production files match");

            var packs = factory.Reviewer.Requests.Where(r => r.RunId.ToString() == id).Select(r => r.Pack).ToList();
            packs.ShouldNotBeEmpty();
            packs.ShouldAllBe(p => p.Contains("C# facet rule: never async void.") && !p.Contains("K8s facet rule."));
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            factory.Host.Capabilities = capabilities;
        }
    }
}
