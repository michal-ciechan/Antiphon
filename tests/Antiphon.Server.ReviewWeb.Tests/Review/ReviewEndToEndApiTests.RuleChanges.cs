using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #372: a rule a person writes on a finding goes on the rule changes page with no model call, worded for its file, once, and waits for a
    /// person even where Antiphon merges its own changes. The findings say which disputes the PR's author may settle.
    /// </summary>
    [Test]
    public async Task A_person_suggests_a_rule_on_a_finding_and_it_waits_for_a_person()
    {
        const int number = 20601;
        factory.Host.Open(number, "Release the lease", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Answer = request => request.AssignedChecks.Contains("SEED-0001")
            ? [new ScriptedFinding("SEED-0001", "minor", 0.95, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early.")] : [];
        var settings = EvalSettings;
        var (capabilities, layers, learn) = (factory.Host.Capabilities, settings.Layers, settings.Learn);
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true, CanOpenPullRequests = true };
            settings.Learn = new ReviewLearnSettings { Chain = "completions-cheap", IntervalMinutes = 0, OpenPullRequests = false,
                Eval = new ReviewLearnEvalSettings { Enabled = false, AutoMerge = true } };
            settings.Layers = new ReviewLayerSettings();
            var run = await LiveRunAsync(client, number);
            var finding = Guid.Parse((await FindingsAsync(client, run))["F1"].GetProperty("id").GetString()!);
            Field((await FindingsAsync(client, run))["F1"], "authorMaySettle").ShouldBeNull("nobody disputes it");
            await InDbAsync(async db =>
            {
                await db.ReviewLearnProposals.ExecuteDeleteAsync();
                await db.ReviewFindings.Where(f => f.Id == finding).ExecuteUpdateAsync(u => u.SetProperty(f => f.Status, ReviewFindingStatus.Disputed));
            });
            Flag((await FindingsAsync(client, run))["F1"], "authorMaySettle").ShouldBeTrue("a minor dispute the merge does not wait for");

            Task<HttpResponseMessage> Suggest(string text) => client.PostAsJsonAsync("/api/review-learn/suggestions", new { findingId = finding, text });
            using (var unset = await Suggest("Do not raise this when: the save cannot fail"))
                (await unset.Content.ReadAsStringAsync()).ShouldContain("review_layers_not_configured");
            settings.Layers = new ReviewLayerSettings { RepoBundle = true };
            using (var empty = await Suggest("  "))
                empty.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

            using var response = await Suggest("Do not raise this when: the save cannot fail");
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var made = await response.Content.ReadFromJsonAsync<JsonElement>();
            (Field(made, "status"), Field(made, "trigger"), Field(made, "kind"), Field(made, "checkId")).ShouldBe(("proposed", "suggested", "do-not-flag", "SEED-0001"));
            Field(made, "autoMergeBlock")!.ShouldContain("so a person accepts it");
            var stored = await StoredAsync(Field(made, "id")!);
            stored.PatchText!.ShouldContain("Do not flag: when the save cannot fail");
            (stored.Model, stored.CostUsd).ShouldBe((null, 0m));
            using (var again = await Suggest("Do not raise this when: the save cannot fail."))
                Field(await again.Content.ReadFromJsonAsync<JsonElement>(), "id").ShouldBe(Field(made, "id"), "the same rule is suggested once");
            var change = (await client.GetFromJsonAsync<JsonElement>("/api/review-learn/changes")).GetProperty("changes").EnumerateArray().ShouldHaveSingleItem();
            (Flag(change, "needsPerson"), Flag(change, "mayApprove")).ShouldBe((true, true));
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
            (settings.Layers, settings.Learn) = (layers, learn);
            factory.Reviewer.Answer = null;
        }
    }

    /// <summary>
    /// The rule changes page, from a dispute to a merged rule: dana's reply on a dismissed finding becomes a suggested change that the page lists
    /// with that dispute and the check's counts. A person edits it (a text that would change nothing is refused and leaves it alone), opens its
    /// pull request early and dismisses another whose gate is settled with it; a third is approved, which opens and merges its pull request. A pull
    /// request merged or closed on the code host itself is noticed by the scheduled pass, with who merged it.
    /// </summary>
    [Test]
    public async Task A_suggested_rule_change_is_listed_with_its_disputes_and_a_person_edits_opens_dismisses_and_approves()
    {
        const int number = 20600;
        factory.Host.Open(number, "Release the lease", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Answer = request => request.AssignedChecks.Contains("SEED-0001")
            ? [new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early.")] : [];
        factory.Completions.Prompted = (request, options, _) => request.Instructions != CompletionReviewLearnAgent.Guidance
            ? Task.FromResult<CompletionResult?>(null)
            : Task.FromResult<CompletionResult?>(new CompletionResult(
                $$"""{"kind":"context-note","text":"{{LearnRule}}","summary":"label X needs a documented reason","why":"a standing instruction","normalized":"rule changes page"}""",
                new DecisionUsage(900, 120), 0.01m, "actual", new DecisionServedBy(options.ProviderId, "Http", "learn-scripted")));
        var settings = EvalSettings;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true, CanOpenPullRequests = true };
            settings.Layers = new ReviewLayerSettings { RepoBundle = true };
            // No A/B here, and nothing opens by itself, so every step is a person's.
            settings.Learn = new ReviewLearnSettings { Chain = "completions-cheap", IntervalMinutes = 0, OpenPullRequests = false,
                Eval = new ReviewLearnEvalSettings { Enabled = false } };
            var run = Guid.Parse(await LiveRunAsync(client, number));
            var finding = Guid.Parse((await FindingsAsync(client, run.ToString()))["F1"].GetProperty("id").GetString()!);
            ReviewLearnSignal Signal() => new()
            {
                Id = Guid.NewGuid(), Kind = "reply-intent", RunId = run, FindingId = finding, FindingKey = "F1", Repo = "acme/widgets", PrNumber = number,
                CheckId = "SEED-0001", Outcome = ReviewReplyIntent.WrongDirection, StandingInstruction = true, Instruction = LearnReply,
                Scope = ReviewInstructionScope.Repo, Confidence = 0.9, SourceUrl = $"https://github.com/acme/widgets/pull/{number}#discussion_r1",
                ActorLogin = "dana", Classifier = "model", CreatedAt = DateTime.UtcNow,
            };
            await InDbAsync(async db =>
            {
                await db.ReviewLearnProposals.ExecuteDeleteAsync();
                db.ReviewLearnSignals.Add(Signal());
                await db.ReviewFindings.Where(f => f.Id == finding).ExecuteUpdateAsync(u => u.SetProperty(f => f.Status, ReviewFindingStatus.Dismissed));
            });
            var made = await LearnAsync(client, finding);
            Field(made, "status").ShouldBe("proposed", made.ToString());
            var id = Field(made, "id")!;

            // 1. The list: the change, its dispute, the check's name and counts, and twelve weeks. With no A/B it needs a person.
            var page = await client.GetFromJsonAsync<JsonElement>("/api/review-learn/changes");
            (page.GetProperty("total").GetInt32(), page.GetProperty("mayDecide").GetBoolean(), page.GetProperty("weeks").GetArrayLength()).ShouldBe((1, true, 12));
            page.GetProperty("weeks")[11].GetProperty("dismissed").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
            var change = page.GetProperty("changes").EnumerateArray().Single();
            Field(change, "checkTitle").ShouldNotBeNullOrEmpty();
            (Flag(change, "needsPerson"), Flag(change, "mayApprove"), Flag(change, "mayEdit"), Flag(change, "mayOpenPullRequest"), Flag(change, "mayDismiss"))
                .ShouldBe((true, true, true, true, true));
            change.GetProperty("dismissed").GetInt32().ShouldBeInRange(1, change.GetProperty("raised").GetInt32());
            var dispute = change.GetProperty("disputes").EnumerateArray().ShouldHaveSingleItem();
            (Field(dispute, "login"), Field(dispute, "said"), Field(dispute, "won"), Field(dispute, "title"))
                .ShouldBe(("dana", LearnReply, "person", "Released before the save"));
            (await client.GetFromJsonAsync<JsonElement>("/api/review-learn/changes?repo=acme/none")).GetProperty("total").GetInt32().ShouldBe(0);

            // 2. A person's own text is checked as Antiphon's was: one that changes nothing is refused, a real one replaces it.
            using (var refused = await client.PutAsJsonAsync($"/api/review-learn/proposals/{id}/text", new { text = "# only a comment" }))
                refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
            (await StoredAsync(id)).PatchText.ShouldBe(Field(change, "patchText"));
            var text = Field(change, "patchText")!.Replace("naming the firewall", "naming the firewall and its owner", StringComparison.Ordinal);
            var edited = await ActOnAsync(client, HttpMethod.Put, id, "text", new { text });
            Field(edited.GetProperty("change"), "patchText")!.ShouldContain("and its owner");
            (await StoredAsync(id)).ProvenanceJson!.ShouldContain("edited");

            // 3. Opened early, it can no longer be edited here; merged on the code host, the scheduled pass says when and by whom.
            var opened = await ActOnAsync(client, HttpMethod.Post, id, "pull-request", null);
            (Flag(opened.GetProperty("change"), "mayEdit"), Field(opened.GetProperty("change"), "status")).ShouldBe((false, "awaiting-eval"));
            var mergedNumber = opened.GetProperty("change").GetProperty("pullRequestNumber").GetInt32();
            (factory.Host.Opened(mergedNumber).State, factory.Host.Opened(mergedNumber).MergedBy) = (CodeHostPullRequestState.Merged, "erin");

            // Three more like it: one waits at a gate, one is approved, and one's pull request is closed on the code host.
            var first = await StoredAsync(id);
            var gate = new ReviewGate { Id = Guid.NewGuid(), RunId = run, Kind = ReviewGateKind.LearnProposal, Iteration = 1, Status = ReviewQueueItemStatus.Unassigned, OpenedAt = DateTime.UtcNow };
            ReviewLearnProposal Copy(string status, Guid? gateId = null, int? pullRequest = null) => new()
            {
                Id = Guid.NewGuid(), LearnRunId = first.LearnRunId, Trigger = first.Trigger, Status = status, Kind = first.Kind, Host = first.Host, Repo = first.Repo,
                Repos = first.Repos, RunId = run, LayerKind = first.LayerKind, CheckId = first.CheckId, Layer = first.Layer, LayerRepo = first.LayerRepo, Target = first.Target,
                FilePath = first.FilePath!.Replace(".patch.md", $"-{status}.patch.md", StringComparison.Ordinal), PatchText = first.PatchText, Summary = first.Summary,
                GateId = gateId, PullRequestNumber = pullRequest, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            var (gated, approved) = (Copy("gated", gate.Id), Copy("proposed"));
            await InDbAsync(db =>
            {
                db.ReviewGates.Add(gate);
                db.ReviewLearnProposals.AddRange(gated, approved);
                return Task.CompletedTask;
            });

            var dismissed = await ActOnAsync(client, HttpMethod.Post, gated.Id.ToString(), "decision", new { decision = "dismiss" });
            Field(dismissed.GetProperty("change"), "status").ShouldBe("rejected");
            await InDbAsync(async db => (await db.ReviewGates.SingleAsync(g => g.Id == gate.Id)).ShouldSatisfyAllConditions(
                g => g.Status.ShouldBe(ReviewQueueItemStatus.Done), g => g.Decision.ShouldBe(ReviewGateDecision.Close)));
            using (var again = await client.PostAsJsonAsync($"/api/review-learn/proposals/{gated.Id}/decision", new { decision = "approve" }))
                again.StatusCode.ShouldBe(HttpStatusCode.Conflict, "a dismissed change cannot be approved");

            settings.Learn.OpenPullRequests = true;
            var merged = (await ActOnAsync(client, HttpMethod.Post, approved.Id.ToString(), "decision", new { decision = "approve" })).GetProperty("change");
            Field(merged, "status").ShouldBe("merged", merged.ToString());
            Field(merged, "mergedAt").ShouldNotBeNull();
            Field(merged, "mergedBy").ShouldNotBeNullOrEmpty();
            factory.Host.Opened(merged.GetProperty("pullRequestNumber").GetInt32()).Read(p => p.Merges.Count).ShouldBe(1);

            // 4. The scheduled pass reads the open ones on the code host.
            var closed = Copy("gated", pullRequest: merged.GetProperty("pullRequestNumber").GetInt32());
            factory.Host.Opened(closed.PullRequestNumber!.Value).State = CodeHostPullRequestState.Closed;
            await InDbAsync(db =>
            {
                db.ReviewLearnProposals.Add(closed);
                return Task.CompletedTask;
            });
            await using (var scope = Antiphon.Server.Application.Review.ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), ReviewLearnScheduler.Actor))
            {
                var service = scope.ServiceProvider.GetRequiredService<ReviewRuleChangeService>();
                (await service.SyncPullRequestsAsync(CancellationToken.None)).ShouldBe(2);
                (await service.SyncPullRequestsAsync(CancellationToken.None)).ShouldBe(0, "a second look changes nothing");
            }

            var onHost = await StoredAsync(id);
            (onHost.Status, onHost.MergedBy).ShouldBe((ReviewLearnStatuses.Merged, "erin"));
            onHost.MergedAt.ShouldNotBeNull();
            (await StoredAsync(closed.Id.ToString())).Status.ShouldBe(ReviewLearnStatuses.Rejected);
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            settings.Learn = new ReviewLearnSettings();
            factory.Host.Capabilities = capabilities;
            factory.Completions.Prompted = null;
            factory.Reviewer.Answer = null;
        }
    }

    private static bool Flag(JsonElement e, string name) => e.GetProperty(name).GetBoolean();

    private static async Task<JsonElement> ActOnAsync(HttpClient client, HttpMethod method, string id, string action, object? body)
    {
        using var request = new HttpRequestMessage(method, $"/api/review-learn/proposals/{id}/{action}") { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task InDbAsync(Func<AppDbContext, Task> act)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await act(db);
        await db.SaveChangesAsync();
    }

    private async Task<ReviewLearnProposal> StoredAsync(string id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewLearnProposals.AsNoTracking().SingleAsync(p => p.Id == Guid.Parse(id));
    }
}
