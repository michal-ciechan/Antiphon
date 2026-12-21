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
    private const string ConfigTeamSha = "1781781781781781781781781781781781781781";
    private const string ConfigTeamNextSha = "1782178217821782178217821782178217821782";

    private const string RepoTestsCheck = """
        ---
        id: SEED-0006
        title: New behaviour has a test (repo rules)
        severity: minor
        flags: []
        status: active
        requiresHuman: false
        triggers: {}
        ---
        # @model: Selector
        Does this change add or modify behaviour?
        # @model: Prompt
        Repo rule: every new public method has a test in tests/.
        """;

    /// <summary>
    /// GitHub #178 acceptance: a run whose team bundle patches the reviewer brief's <c>do-not-flag</c> section and whose repo replaces a
    /// check shows, in <c>GET /api/review-runs/{id}/config</c>, the brief's patched section as set by the team layer and the check as
    /// replaced by the repo layer, each with its commit and link; a preview of the same repo, base and paths
    /// (<c>POST /api/review-config/preview</c>) records the same config hash and resolves every kind to the same hash, so the diff of the
    /// run and the preview is empty; a preview with the team bundle at a candidate commit differs in that section, set by the new commit.
    /// </summary>
    [Test]
    public async Task The_effective_config_shows_a_team_brief_patch_and_a_repo_check_override_with_commits_and_a_preview_matches_the_run()
    {
        const int number = 178;
        const string briefBullet = "- Team brief rule: generated code is not flagged.";
        var baseSha = new string('e', 40);
        factory.Host.Open(number, "Round the money in one place", "dana", baseSha, HeadSha, Files, Diff);
        var added = new List<(string, string)>
        {
            (ConfigTeamSha, "prompts/brief.patch.md"),
            (ConfigTeamNextSha, "prompts/brief.patch.md"),
            (baseSha, ".antiphon/review/checks/tests/SEED-0006.md"),
        };
        factory.Host.FileContents[added[0]] = $"---\npatches: reviewer-brief\n---\n@append do-not-flag\n{briefBullet}\n";
        factory.Host.FileContents[added[1]] = "---\npatches: reviewer-brief\n---\n@append do-not-flag\n- Team brief rule: nothing generated.\n";
        factory.Host.FileContents[added[2]] = RepoTestsCheck;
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
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/payments-review", Path = ".", Sha = ConfigTeamSha },
                },
                RepoTeams = [new ReviewLayerRepoTeamSettings { Repos = ["acme/widgets"], Team = "acme/payments" }],
            };

            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");
            run.GetProperty("workflowHash").GetString()!.Length.ShouldBe(64);

            using var response = await client.GetAsync($"/api/review-runs/{id}/config");
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var view = await response.Content.ReadFromJsonAsync<JsonElement>();
            view.GetProperty("mode").GetString().ShouldBe("run");
            var teamLabel = $"team acme/payments@{ConfigTeamSha[..12]}";
            var repoLabel = $"repo@{baseSha[..12]}";
            var layers = view.GetProperty("layers").EnumerateArray().ToDictionary(l => l.GetProperty("label").GetString()!);
            layers[teamLabel].GetProperty("sha").GetString().ShouldBe(ConfigTeamSha);
            layers[teamLabel].GetProperty("link").GetString().ShouldBe($"https://github.com/acme/payments-review/commit/{ConfigTeamSha}");
            layers[repoLabel].GetProperty("sha").GetString().ShouldBe(baseSha);

            // The brief's patched section is set by the team layer, on the built-in brief.
            var brief = view.GetProperty("prompts").EnumerateArray().Single(p => p.GetProperty("target").GetString() == "reviewer-brief");
            brief.GetProperty("text").GetString()!.ShouldContain(briefBullet);
            var section = brief.GetProperty("segments").EnumerateArray().Single(s => s.GetProperty("anchor").GetString() == "do-not-flag");
            (section.GetProperty("layer").GetString(), section.GetProperty("setBy").GetString()).ShouldBe(("built-in", teamLabel));
            section.GetProperty("text").GetString()!.ShouldContain(briefBullet);

            // The repo's SEED-0006 replaces the seed check, field by field, with its file at the base commit.
            var check = view.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "SEED-0006");
            (check.GetProperty("action").GetString(), check.GetProperty("layer").GetString(), check.GetProperty("replaced").GetString())
                .ShouldBe(("replaced", repoLabel, "seed"));
            check.GetProperty("link").GetString().ShouldBe($"https://github.com/acme/widgets/blob/{baseSha}/.antiphon/review/checks/tests/SEED-0006.md");
            var severity = check.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("field").GetString() == "severity");
            (severity.GetProperty("value").GetString(), severity.GetProperty("setBy").GetString()).ShouldBe(("minor", repoLabel));
            view.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "SEED-0001")
                .GetProperty("action").GetString().ShouldBe("default");

            // Every kind is there, with the hashes the run's stamp records.
            var stamp = run.GetProperty("configBundles");
            view.GetProperty("recordedConfigHash").GetString().ShouldBe(stamp.GetProperty("configHash").GetString());
            var kinds = view.GetProperty("hashes").GetProperty("kinds");
            foreach (var kind in new[] { "checks", "prompts", "workflow", "models", "policy" })
                kinds.GetProperty(kind).GetString()!.Length.ShouldBe(64, kind);
            view.GetProperty("workflow").GetProperty("nodes").EnumerateArray().ShouldNotBeEmpty();
            view.GetProperty("models").GetProperty("checks").EnumerateArray()
                .Single(r => r.GetProperty("checkId").GetString() == "SEED-0001").GetProperty("rule").GetString().ShouldNotBeNullOrEmpty();
            view.GetProperty("policy").GetProperty("values").EnumerateArray().ShouldNotBeEmpty();
            view.GetProperty("items").EnumerateArray().ShouldContain(i => i.GetProperty("file").GetString() == "prompts/brief.patch.md");

            // A preview of the same repo, base and paths resolves to what the run recorded, kind by kind.
            var preview = new { repo = "acme/widgets", baseSha, changedPaths = Files.Select(f => f.Path).ToArray() };
            using var previewed = await client.PostAsJsonAsync("/api/review-config/preview", preview);
            previewed.StatusCode.ShouldBe(HttpStatusCode.OK, await previewed.Content.ReadAsStringAsync());
            var previewView = await previewed.Content.ReadFromJsonAsync<JsonElement>();
            previewView.GetProperty("mode").GetString().ShouldBe("preview");
            previewView.GetProperty("recordedConfigHash").GetString().ShouldBe(stamp.GetProperty("configHash").GetString());
            foreach (var kind in new[] { "checks", "prompts", "workflow", "models", "policy" })
                previewView.GetProperty("hashes").GetProperty("kinds").GetProperty(kind).GetString().ShouldBe(kinds.GetProperty(kind).GetString(), kind);

            // The pull request alone gives the same base and paths.
            using var byPr = await client.PostAsJsonAsync("/api/review-config/preview", new { repo = "acme/widgets", prNumber = number });
            byPr.StatusCode.ShouldBe(HttpStatusCode.OK, await byPr.Content.ReadAsStringAsync());
            var byPrView = await byPr.Content.ReadFromJsonAsync<JsonElement>();
            (byPrView.GetProperty("baseSha").GetString(), byPrView.GetProperty("hashes").GetProperty("configHash").GetString())
                .ShouldBe((baseSha, view.GetProperty("hashes").GetProperty("configHash").GetString()));

            using var same = await client.PostAsJsonAsync("/api/review-config/diff", new { left = new { runId = id }, right = new { preview } });
            same.StatusCode.ShouldBe(HttpStatusCode.OK, await same.Content.ReadAsStringAsync());
            var sameDiff = await same.Content.ReadFromJsonAsync<JsonElement>();
            sameDiff.GetProperty("same").GetBoolean().ShouldBeTrue(sameDiff.ToString());

            // A candidate commit of the team bundle (an eval variant's bundles) changes the brief section, set by the new commit.
            var candidate = new
            {
                repo = "acme/widgets", baseSha, changedPaths = Files.Select(f => f.Path).ToArray(),
                bundles = new[] { new { layer = "team", sha = ConfigTeamNextSha } },
            };
            using var changed = await client.PostAsJsonAsync("/api/review-config/diff", new { left = new { runId = id }, right = new { preview = candidate } });
            changed.StatusCode.ShouldBe(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync());
            var diff = await changed.Content.ReadFromJsonAsync<JsonElement>();
            diff.GetProperty("same").GetBoolean().ShouldBeFalse();
            diff.GetProperty("kinds").EnumerateArray().Where(k => k.GetProperty("changed").GetBoolean()).Select(k => k.GetProperty("kind").GetString())
                .ShouldBe(["prompts", "layers"], ignoreOrder: true);
            var change = diff.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("key").GetString() == "reviewer-brief#do-not-flag");
            (change.GetProperty("change").GetString(), change.GetProperty("leftSetBy").GetString(), change.GetProperty("rightSetBy").GetString())
                .ShouldBe(("changed", teamLabel, $"team acme/payments@{ConfigTeamNextSha[..12]}"));
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            factory.Host.Capabilities = capabilities;
            foreach (var key in added)
                factory.Host.FileContents.TryRemove(key, out _);
        }
    }
}
