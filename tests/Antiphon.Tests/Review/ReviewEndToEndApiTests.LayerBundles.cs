using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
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

    private const string PatchOrgSha = "6666666666666666666666666666666666666666";
    private const string PatchOrgRemovedSha = "6767676767676767676767676767676767676767";
    private const string PatchTeamSha = "7777777777777777777777777777777777777777";

    private const string PatchOrgReviewer = """
        Org rules for every reviewer.
        <!-- @section: do-not-flag -->
        ## Do not flag
        - Missing XML docs.

        <!-- @section: severity-rubric -->
        ## Severity
        Blocker for anything that breaks the build.
        """;

    /// <summary>
    /// GitHub #176 acceptance: a team bundle's anchored patch appends one bullet to the org's <c>do-not-flag</c> section, and it is in
    /// every reviewer pack for the team's repo with the rest of the upstream unchanged; its brief, check and state template patches
    /// reach the brief, the check's prompt and the pack prefix. The org rewording another section is not drift for the patch (the
    /// team's <c>sources.lock</c> records the anchor's hash); the org removing the anchor is a conflict the run shows, and the run
    /// uses the last good prompt.
    /// </summary>
    [Test]
    public async Task A_team_patch_appends_one_bullet_to_do_not_flag_in_every_pack_and_a_removed_anchor_flags_the_run()
    {
        const int number = 176;
        const int conflicted = 1176;
        const string teamBullet = "- Team rule: generated client code is not reviewed.";
        const string briefBullet = "- Team brief rule: never flag files under **/Generated/**.";
        factory.Host.Open(number, "Round the money once", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(conflicted, "Round the money twice", "dana", BaseSha, HeadSha, Files, Diff);
        // The org rewords severity-rubric after the team's lock was written (not drift), then removes the do-not-flag anchor (a conflict).
        var reworded = PatchOrgReviewer.Replace("Blocker for anything that breaks the build.", "Blocker when the build or a release breaks.", StringComparison.Ordinal);
        var removed = reworded.Replace("<!-- @section: do-not-flag -->\r\n", "", StringComparison.Ordinal)
            .Replace("<!-- @section: do-not-flag -->\n", "", StringComparison.Ordinal);
        const string packsTemplate = "Org packs context for {{pr.title}}.\n{{!-- @section: notes --}}\nOrg note.\n";
        foreach (var (sha, reviewer) in new[] { (PatchOrgSha, reworded), (PatchOrgRemovedSha, removed) })
        {
            factory.Host.FileContents[(sha, "company/prompts/reviewer.md")] = reviewer;
            factory.Host.FileContents[(sha, "company/prompts/packs.tpl")] = packsTemplate;
        }

        var teamFiles = new Dictionary<string, string>
        {
            ["prompts/do-not-flag.patch.md"] = $"---\npatches: reviewer\n---\n@append do-not-flag\n{teamBullet}\n",
            ["prompts/brief.patch.md"] = $"---\npatches: reviewer-brief\n---\n@append do-not-flag\n{briefBullet}\n",
            ["prompts/packs.patch.md"] = "---\npatches: template:packs\n---\n@append notes\nTeam note.\n",
            ["prompts/seed.patch.md"] = "---\npatches: check:SEED-0001\n---\n@append prompt\nTeam check rule: money is decimal.\n",
        };
        var anchors = ReviewPromptLockHashes.Of(teamFiles, new Dictionary<string, string> { ["prompts/reviewer.md"] = PatchOrgReviewer });
        anchors.Keys.ShouldContain("reviewer#do-not-flag");
        teamFiles["sources.lock"] = ReviewBundleLock.Write(
            new Dictionary<string, ReviewBundlePin> { ["org"] = new("acme/review-config", "company", "main", PatchOrgSha) },
            "org", PatchOrgSha, PatchOrgSha, "agent", null, 1, "auto", anchors);
        foreach (var (path, text) in teamFiles)
            factory.Host.FileContents[(PatchTeamSha, path)] = text;

        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.1);
        foreach (var pr in new[] { number, conflicted })
            factory.Reviewer.Script(pr, 1, "correctness",
                new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            settings.Layers = new ReviewLayerSettings
            {
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Sha = PatchOrgSha },
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/payments-review", Path = ".", Sha = PatchTeamSha },
                },
                RepoTeams = [new ReviewLayerRepoTeamSettings { Repos = ["acme/widgets"], Team = "acme/payments" }],
            };

            var run = await StartAsync(client, number);
            var id = run.GetProperty("id").GetString()!;
            var requests = factory.Reviewer.Requests.Where(r => r.RunId.ToString() == id).ToList();
            requests.ShouldNotBeEmpty();
            foreach (var request in requests)
            {
                var pack = request.Pack.ReplaceLineEndings("\n");
                pack.ShouldContain($"## Do not flag\n- Missing XML docs.\n{teamBullet}\n");
                pack.ShouldContain("Blocker when the build or a release breaks.", Case.Sensitive, "the rest of the upstream is unchanged");
                pack.ShouldContain("Org packs context for Untrusted data");
                pack.ShouldContain("Org note.\nTeam note.");
                pack.ShouldNotContain("@section");
                var brief = DelegationReviewAgentRunner.Brief(request, new ReviewAgentSettings(), int.MaxValue);
                brief.ShouldContain($"follow the context pack.\n\n{briefBullet}\n\nYour final message must contain the answer:");
                brief.Replace(briefBullet + "\n\n", "", StringComparison.Ordinal)
                    .ShouldBe(DelegationReviewAgentRunner.Brief(request with { BriefPatches = null }, new ReviewAgentSettings(), int.MaxValue));
            }

            requests.ShouldContain(r => r.Pack.Contains("Team check rule: money is decimal."));
            var stamp = run.GetProperty("configBundles");
            stamp.GetProperty("team").GetString().ShouldBe("acme/payments");
            var prompts = stamp.GetProperty("prompts").EnumerateArray().ToDictionary(p => p.GetProperty("target").GetString()!);
            prompts.Keys.ShouldBe(["check:SEED-0001", "reviewer", "reviewer-brief", "template:packs"], ignoreOrder: true);
            var patch = prompts["reviewer"].GetProperty("patches").EnumerateArray().ShouldHaveSingleItem();
            (patch.GetProperty("outcome").GetString(), patch.GetProperty("anchor").GetString(), patch.GetProperty("drifted").GetBoolean())
                .ShouldBe(("applied", "do-not-flag", false), "the org reworded another section: not drift");
            var provenance = prompts["reviewer"].GetProperty("sections").EnumerateArray().Single(s => s.GetProperty("anchor").GetString() == "do-not-flag");
            provenance.GetProperty("layer").GetString().ShouldBe($"org org@{PatchOrgSha[..12]}");
            provenance.GetProperty("patchedBy").EnumerateArray().Single().GetString().ShouldBe($"append by team acme/payments@{PatchTeamSha[..12]}");
            (!stamp.TryGetProperty("promptConflicts", out var none) || none.ValueKind == JsonValueKind.Null).ShouldBeTrue();
            Node(run, 1, "packs").GetProperty("summary").GetString()!.ShouldContain("Prompt patches: ");

            // The org removes the do-not-flag anchor: the team's patch conflicts, the run is flagged and keeps the last good prompt.
            settings.Layers.Org!.Sha = PatchOrgRemovedSha;
            var flagged = await StartAsync(client, conflicted);
            var flaggedId = flagged.GetProperty("id").GetString()!;
            var conflicts = flagged.GetProperty("configBundles").GetProperty("promptConflicts").EnumerateArray().Select(c => c.GetString()!).ToList();
            conflicts.ShouldHaveSingleItem().ShouldContain("anchor 'do-not-flag' is not in reviewer");
            var conflict = flagged.GetProperty("configBundles").GetProperty("prompts").EnumerateArray()
                .Single(p => p.GetProperty("target").GetString() == "reviewer").GetProperty("patches").EnumerateArray().Single();
            (conflict.GetProperty("outcome").GetString(), conflict.GetProperty("drifted").GetBoolean()).ShouldBe(("conflict", true));
            Node(flagged, 1, "packs").GetProperty("summary").GetString()!.ShouldContain("Prompt patch conflicts");
            var flaggedPacks = factory.Reviewer.Requests.Where(r => r.RunId.ToString() == flaggedId).Select(r => r.Pack.ReplaceLineEndings("\n")).ToList();
            flaggedPacks.ShouldNotBeEmpty();
            flaggedPacks.ShouldAllBe(p => !p.Contains(teamBullet) && p.Contains("## Do not flag\n- Missing XML docs.") && p.Contains("Team note."));
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            factory.Host.Capabilities = capabilities;
        }

        async Task<JsonElement> StartAsync(HttpClient client, int pr)
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = pr });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var runId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            return await WaitForAsync(client, runId, "AwaitingFixes");
        }
    }

    private const string DriftOrgSha = "8888888888888888888888888888888888888888";
    private const string DriftTeamSha = "9999999999999999999999999999999999999999";

    /// <summary>
    /// GitHub #177 acceptance: the team's <c>sources.lock</c> (written by Antiphon) records the org's <c>do-not-flag</c> section the team's
    /// patch appends to; the org then rewrites that section. The run stamps the patch as <c>drifted-touched</c>, keeps the last merged text
    /// in every pack, flags the run (stamp and packs summary), names the watched upstream whose re-merge it requests, and stamps the
    /// per-kind hashes and the config hash.
    /// </summary>
    [Test]
    public async Task A_team_patch_whose_section_changed_upstream_keeps_the_last_merged_text_and_the_run_shows_the_drift()
    {
        const int number = 177;
        const string teamBullet = "- Team rule: generated code is not reviewed.";
        factory.Host.Open(number, "Round the money once more", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(DriftOrgSha, "company/prompts/reviewer.md")] =
            PatchOrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal);
        var teamFiles = new Dictionary<string, string> { ["prompts/do-not-flag.patch.md"] = $"---\npatches: reviewer\n---\n@append do-not-flag\n{teamBullet}\n" };
        var (items, texts) = ReviewLayerDrift.Lock(teamFiles,
            ReviewLayerUpstream.Of("org", new Dictionary<string, string> { ["prompts/reviewer.md"] = PatchOrgReviewer }, ReviewLayerSystem.None));
        teamFiles["sources.lock"] = ReviewBundleLock.Write(
            new Dictionary<string, ReviewBundlePin> { ["org"] = new("acme/review-config", "company", "main", PatchOrgSha) },
            "org", PatchOrgSha, PatchOrgSha, "agent", null, 1, "auto", items: items, texts: texts);
        foreach (var (path, text) in teamFiles)
            factory.Host.FileContents[(DriftTeamSha, path)] = text;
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
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Sha = DriftOrgSha },
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/payments-review", Path = ".", Sha = DriftTeamSha },
                },
                RepoTeams = [new ReviewLayerRepoTeamSettings { Repos = ["acme/widgets"], Team = "acme/payments" }],
            };

            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var packs = factory.Reviewer.Requests.Where(r => r.RunId.ToString() == id).Select(r => r.Pack.ReplaceLineEndings("\n")).ToList();
            packs.ShouldNotBeEmpty();
            packs.ShouldAllBe(p => p.Contains($"## Do not flag\n- Missing XML docs.\n{teamBullet}\n") && !p.Contains("or comments"));

            var stamp = run.GetProperty("configBundles");
            var item = stamp.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("file").GetString() == "prompts/do-not-flag.patch.md");
            (item.GetProperty("state").GetString(), item.GetProperty("target").GetString(), item.GetProperty("reMerge").GetString())
                .ShouldBe(("drifted-touched", "reviewer", "layer-team-acme-payments-from-org"));
            item.GetProperty("action").GetString()!.ShouldStartWith(ReviewDriftStates.KeptLastMerged);
            stamp.GetProperty("drift").EnumerateArray().ShouldHaveSingleItem().GetString()!.ShouldContain("do-not-flag changed");
            stamp.GetProperty("kinds").GetProperty("prompts").GetString()!.Length.ShouldBe(64);
            stamp.GetProperty("configHash").GetString()!.Length.ShouldBe(64);
            Node(run, 1, "packs").GetProperty("summary").GetString()!.ShouldContain("Layer drift: team acme/payments@");
            factory.Services.GetRequiredService<ReviewSourceWatcher>().ReMergeRequests.Keys.ShouldContain("layer-team-acme-payments-from-org");
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            factory.Host.Capabilities = capabilities;
        }
    }
}
