using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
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
    private const string FinalTeamSha = "1818181818181818181818181818181818181818";
    private const string FinalBaseSha = "1811811811811811811811811811811811811811";

    /// <summary>
    /// GitHub #181 acceptance over HTTP: a run whose team bundle patches the brief's <c>do-not-flag</c> section and whose repo adds reviewer
    /// instructions. <c>GET /api/review-runs/{id}/prompts</c> shows the reviewer's final prompt as its transport built it (here rebuilt
    /// from the stored pack: the scripted reviewer keeps no call record), byte for byte the brief the reviewer received, section by section
    /// with each source, layer and commit; the preview of the repo now with the run's groups has the same sections (the prompts diff lists
    /// no section change). A plain-language change request on the repo layer's section produces an anchored patch and the final-prompt
    /// diff, and on confirmation a pull request against the repo through the code host; a request on the locked answer format is refused,
    /// naming the guard. Both are recorded on the run's prompts view.
    /// </summary>
    [Test]
    public async Task Final_prompts_show_each_source_a_preview_matches_and_a_change_request_becomes_a_repo_pull_request_or_is_refused_by_a_guard()
    {
        const int number = 18100;
        const string fixtures = "tell the security reviewer to ignore test-only secrets in fixtures";
        const string fixturesRule = "- Test-only secrets in fixtures are not flagged.";
        factory.Host.OpenedPullRequests.Clear();
        factory.Host.Open(number, "Round the money in one place", "dana", FinalBaseSha, HeadSha, Files, Diff);
        var added = new List<(string, string)>
        {
            (FinalTeamSha, "prompts/brief.patch.md"),
            (FinalBaseSha, ".antiphon/review/prompts/reviewer.md"),
        };
        factory.Host.FileContents[added[0]] = "---\npatches: reviewer-brief\n---\n@append do-not-flag\n- Team brief rule: generated code is not flagged.\n";
        factory.Host.FileContents[added[1]] = "Repo rule: name the lock you release.\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.1);
        // The change agent, through the completion chain: an append for the fixtures request, a replace of the locked answer format otherwise.
        factory.Completions.Prompted = (request, options, _) =>
        {
            if (request.Instructions != CompletionReviewPromptChangeAgent.Guidance)
                return Task.FromResult<CompletionResult?>(null);
            var words = request.Inputs.Single(i => i.Name == "request").Body;
            var answer = words == fixtures
                ? $$"""{"layer":"repo","why":"a rule about this repo's own fixtures","ops":[{"op":"append","anchor":"do-not-flag","text":"{{fixturesRule}}"}],"summary":"ignore test-only secrets in fixtures"}"""
                : """{"layer":"repo","why":"the repo wants JSON","ops":[{"op":"replace","anchor":"answer-format","text":"Answer in JSON."}],"summary":"answer in JSON"}""";
            return Task.FromResult<CompletionResult?>(new CompletionResult(answer, new DecisionUsage(400, 60), 0.002m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "change-scripted")));
        };
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var agents = factory.Services.GetRequiredService<IOptions<ReviewAgentSettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true, CanOpenPullRequests = true };
            settings.Layers = new ReviewLayerSettings
            {
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/payments-review", Path = ".", Sha = FinalTeamSha },
                },
                RepoTeams = [new ReviewLayerRepoTeamSettings { Repos = ["acme/widgets"], Team = "acme/payments" }],
                PromptChangeChain = "completions-cheap",
            };

            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            // The reviewer passes every check: the run reaches the merge gate.
            await WaitForAsync(client, id, "AtGate");

            // The run's final prompt of the reviewer group, section by section.
            using var response = await client.GetAsync($"/api/review-runs/{id}/prompts");
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var view = await response.Content.ReadFromJsonAsync<JsonElement>();
            view.GetProperty("mode").GetString().ShouldBe("run");
            var reviewer = factory.Reviewer.Requests.Single(r => r.RunId == Guid.Parse(id));
            var prompt = view.GetProperty("prompts").EnumerateArray().Single(p => p.GetProperty("key").GetString() == $"reviewer/{reviewer.GroupKey}");
            prompt.GetProperty("source").GetString().ShouldBe("reconstructed");
            var parts = prompt.GetProperty("parts").EnumerateArray().ToList();
            var text = string.Concat(parts.Select(p => p.GetProperty("text").GetString()));
            text.ShouldBe(DelegationReviewAgentRunner.Brief(reviewer, agents), "the reviewer's prompt as its transport sends it, byte for byte");
            foreach (var part in parts)
                string.Concat(part.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("text").GetString()))
                    .ShouldBe(part.GetProperty("text").GetString());
            parts.Select(p => p.GetProperty("part").GetString()).ShouldBe(["shared-prefix", "group-tail", "user-message"]);
            var sections = parts.SelectMany(p => p.GetProperty("sections").EnumerateArray()).ToList();
            string? Field(JsonElement s, string name) => s.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var teamLabel = $"team acme/payments@{FinalTeamSha[..12]}";
            var patched = sections.Single(s => Field(s, "anchor") == "do-not-flag");
            (Field(patched, "kind"), Field(patched, "setBy"), Field(patched, "commit")).ShouldBe(("patch", teamLabel, FinalTeamSha));
            Field(patched, "file").ShouldBe("acme/payments-review:prompts/brief.patch.md");
            var repoRule = sections.Single(s => Field(s, "kind") == "repo" && Field(s, "target") == "reviewer");
            Field(repoRule, "link").ShouldBe($"https://github.com/acme/widgets/blob/{FinalBaseSha}/.antiphon/review/prompts/reviewer.md");
            Field(sections.Single(s => Field(s, "target") == "check:SEED-0001"), "kind").ShouldBe("built-in");
            sections.Any(s => Field(s, "kind") == "generated").ShouldBeTrue();
            Field(sections.Single(s => Field(s, "anchor") == "answer-format"), "guard").ShouldNotBeNull();

            // A preview of the repo now with the run's groups: the same sections as the run sent.
            var preview = new { repo = "acme/widgets", baseSha = FinalBaseSha, changedPaths = Files.Select(f => f.Path).ToArray() };
            using var previewed = await client.PostAsJsonAsync("/api/review-config/prompts", new { preview, runId = id });
            previewed.StatusCode.ShouldBe(HttpStatusCode.OK, await previewed.Content.ReadAsStringAsync());
            var previewView = await previewed.Content.ReadFromJsonAsync<JsonElement>();
            previewView.GetProperty("mode").GetString().ShouldBe("preview");
            previewView.GetProperty("prompts").EnumerateArray().Single().GetProperty("key").GetString().ShouldBe($"reviewer/{reviewer.GroupKey}");
            using var compared = await client.PostAsJsonAsync("/api/review-config/prompts/diff",
                new { left = new { runId = id }, right = new { preview, groupsFromRun = id } });
            compared.StatusCode.ShouldBe(HttpStatusCode.OK, await compared.Content.ReadAsStringAsync());
            var diff = await compared.Content.ReadFromJsonAsync<JsonElement>();
            diff.GetProperty("changes").EnumerateArray().ShouldBeEmpty(diff.ToString());

            // Change by prompt on the repo layer: an anchored patch, the final prompt before and after, then a pull request on the repo.
            using var asked = await client.PostAsJsonAsync("/api/review-prompt-changes", new
            {
                runId = id, target = "reviewer-brief", anchor = "do-not-flag", request = fixtures, promptKey = $"reviewer/{reviewer.GroupKey}",
            });
            asked.StatusCode.ShouldBe(HttpStatusCode.OK, await asked.Content.ReadAsStringAsync());
            var proposal = await asked.Content.ReadFromJsonAsync<JsonElement>();
            (Field(proposal, "status"), Field(proposal, "layerKind"), Field(proposal, "layerRepo")).ShouldBe(("proposed", "repo", "acme/widgets"), proposal.ToString());
            Field(proposal, "filePath")!.ShouldStartWith(".antiphon/review/prompts/request-");
            Field(proposal, "patchText")!.ShouldContain($"patches: reviewer-brief\n---\n@append do-not-flag\n{fixturesRule}");
            Field(proposal, "promptDiff")!.ShouldContain($"+{fixturesRule}");
            Field(proposal, "beforePrompt")!.ShouldNotContain(fixturesRule);
            Field(proposal, "afterPrompt")!.ShouldContain(fixturesRule);
            var change = proposal.GetProperty("changes").EnumerateArray().Single(c => Field(c, "key") == "reviewer-brief#do-not-flag");
            (Field(change, "leftSetBy"), Field(change, "rightSetBy")).ShouldBe((teamLabel, $"repo@{FinalBaseSha[..12]}"));
            factory.Host.OpenedPullRequests.ShouldBeEmpty();

            var changeId = Field(proposal, "id")!;
            using var confirmed = await client.PostAsJsonAsync($"/api/review-prompt-changes/{changeId}/confirm", new { });
            confirmed.StatusCode.ShouldBe(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync());
            var opened = await confirmed.Content.ReadFromJsonAsync<JsonElement>();
            Field(opened, "status").ShouldBe("opened");
            var (target, draft) = factory.Host.OpenedPullRequests.ShouldHaveSingleItem();
            target.Repo.ShouldBe("acme/widgets");
            Field(opened, "pullRequestUrl").ShouldBe($"https://github.com/acme/widgets/pull/{opened.GetProperty("pullRequestNumber").GetInt32()}");
            draft.Files.ShouldHaveSingleItem().Key.ShouldBe(Field(proposal, "filePath"));
            draft.Files.Single().Value.ShouldBe(Field(proposal, "patchText"));
            draft.Body.ShouldContain(fixtures);
            draft.Body.ShouldContain("**Layer:** repo");
            draft.Body.ShouldContain("a rule about this repo's own fixtures");
            draft.Body.ShouldContain($"+{fixturesRule}");

            // A request on the locked answer format is refused, naming the guard; nothing is opened.
            using var locked = await client.PostAsJsonAsync("/api/review-prompt-changes",
                new { runId = id, target = "reviewer-brief", anchor = "answer-format", request = "answer in JSON" });
            locked.StatusCode.ShouldBe(HttpStatusCode.OK, await locked.Content.ReadAsStringAsync());
            var refused = await locked.Content.ReadFromJsonAsync<JsonElement>();
            Field(refused, "status").ShouldBe("refused", refused.ToString());
            Field(refused, "guard")!.ShouldContain("answer-format");
            using var refusedConfirm = await client.PostAsJsonAsync($"/api/review-prompt-changes/{Field(refused, "id")}/confirm", new { });
            refusedConfirm.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            factory.Host.OpenedPullRequests.Count.ShouldBe(1);

            // Both are recorded and shown on the run's prompts view.
            var recorded = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/prompts")).GetProperty("changeRequests").EnumerateArray()
                .ToDictionary(c => Field(c, "id")!, c => Field(c, "status"));
            recorded.ShouldBe(new Dictionary<string, string?> { [changeId] = "opened", [Field(refused, "id")!] = "refused" }, ignoreOrder: true);
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-prompt-changes?runId={id}")).GetArrayLength().ShouldBe(2);
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            factory.Host.Capabilities = capabilities;
            factory.Completions.Prompted = null;
            foreach (var key in added)
                factory.Host.FileContents.TryRemove(key, out _);
        }
    }
}
