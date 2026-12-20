using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private static ReviewNodeExecution DeckCategorise() => Producer("categorise", ReviewNodeKind.Decision, 1,
        new CategorisationOutcome("feature", 4, 2, 1, 2, 1, 2, ["concurrency"]));

    private static ReviewNodeExecution DeckSelect() => Producer("select", ReviewNodeKind.Decision, 2,
        new SelectOutput("seed", [], [new("SEED-0004", "Check lease ownership", "concurrency", ReviewSeverity.Major, 0.9, true, "applies")]));

    // The publish fixtures start just before publish, after both decisions for this iteration.
    private static List<ReviewNodeExecution> DeckPublishRows(FindingCandidate candidate) =>
    [
        DeckCategorise(), DeckSelect(),
        Producer("collate", ReviewNodeKind.Join, 3, new CollateOutput([candidate], [], [])),
        Producer("verify", ReviewNodeKind.Completion, 4, new VerifyOutput([candidate.Cid], [], true)),
    ];

    private Guid? _runningDeckFixture;

    // Recovery tests on this host advance the lease clock. Retire only the synthetic run owned by this test,
    // even if its request timed out or an assertion failed.
    [After(Test)]
    public async Task RetireDeckFixtureAsync()
    {
        if (_runningDeckFixture is not { } id)
            return;
        using var deadline = new CancellationTokenSource(StepTimeout);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.SingleOrDefaultAsync(r => r.Id == id, deadline.Token);
        if (run is { Status: ReviewRunStatus.Running })
        {
            ReviewWorkflowExecutor.Finish(run, ReviewRunStatus.Closed, DateTime.UtcNow);
            await db.SaveChangesAsync(deadline.Token);
        }
    }

    private async Task<Guid> SeedDeckAsync(int number, ReviewStage stage, List<ReviewNodeExecution> nodes, CancellationToken ct,
        WorkflowDefinition? workflow = null)
    {
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
        var run = await SeedPublishAsync(number, workflow ?? PublishGraph(new Dictionary<string, object?>()), nodes, true, r =>
        {
            _runningDeckFixture = r.Id;
            r.Status = ReviewRunStatus.Running;
            r.Stage = stage;
            r.DryRun = true;
        }, ct);
        return run.Id;
    }

    private static async Task AssertPendingAsync(HttpResponseMessage response, int iteration, string stage, params string[] missing)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("code").GetString().ShouldBe("review_deck_inputs_pending");
        problem.GetProperty("headSha").GetString().ShouldBe(HeadSha);
        problem.GetProperty("iteration").GetInt32().ShouldBe(iteration);
        problem.GetProperty("stage").GetString().ShouldBe(stage);
        problem.GetProperty("missingInputs").EnumerateArray().Select(x => x.GetString()).ShouldBe(missing);
        problem.GetProperty("detail").GetString()!.ToLowerInvariant().ShouldContain("retry");
    }

    private void AnswerDeckRequests() =>
        factory.Completions.Prompted = (request, options, _) => Task.FromResult<CompletionResult?>(
            new CompletionResult(request.Instructions.Contains(ReviewDeckBuilder.OutlineRequestMarker) ? OutlineAnswer :
                request.Instructions.Contains(ReviewDeckBuilder.WriteSlideRequestMarker) || request.Instructions.Contains(ReviewDeckBuilder.SlideRequestMarker)
                    ? SlideAnswer : DeckAnswer,
                new DecisionUsage(900, 300), 0.002m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model)));

    [Test]
    public async Task C2561_Intake_refuses_without_spending_then_same_head_retry_uses_both_inputs_and_only_then_caches()
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var id = await SeedDeckAsync(25611, ReviewStage.Intake, [], ct);
        using var client = factory.CreateClient();
        var path = $"/api/review-runs/{id}/decks";
        var calls = factory.Completions.Requests.Count;
        AnswerDeckRequests();
        try
        {
            using (var early = await client.PostAsync($"{path}/open", null, ct))
                await AssertPendingAsync(early, 1, "Intake", "categorise", "select");
            factory.Completions.Requests.Count.ShouldBe(calls);
            (await client.GetFromJsonAsync<JsonElement>(path, ct)).GetProperty("decks").GetArrayLength().ShouldBe(0);

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var row in new[] { DeckCategorise(), DeckSelect() })
            {
                row.RunId = id;
                db.ReviewNodeExecutions.Add(row);
            }
            await db.SaveChangesAsync(ct);

            var first = await OpenAsync(client, id, null);
            first.GetProperty("cached").GetBoolean().ShouldBeFalse();
            var deck = first.GetProperty("deck");
            deck.GetProperty("headSha").GetString().ShouldBe(HeadSha);
            deck.GetProperty("focusFile").GetString().ShouldBe("src/Lease.cs");
            var request = factory.Completions.Requests.Skip(calls).ShouldHaveSingleItem();
            request.Inputs.Single(i => i.Name == "deck.categorise").Body.ShouldContain("reach 4");
            request.Inputs.Single(i => i.Name == "deck.seeded-questions").Body.ShouldContain("Check lease ownership");
            var detail = await client.GetFromJsonAsync<JsonElement>($"{path}/{deck.GetProperty("id").GetString()}", ct);
            var chips = detail.GetProperty("story").GetProperty("pr").GetProperty("chips").EnumerateArray()
                .Select(c => c.GetProperty("label").GetString()).ToList();
            chips.ShouldContain("feature");
            chips.ShouldContain("concurrency");
            (await OpenAsync(client, id, "lee")).GetProperty("cached").GetBoolean().ShouldBeTrue();

            // A recheck at the same head must not borrow either the first iteration's decisions or its cache hit.
            var deckId = deck.GetProperty("id").GetGuid();
            var stored = await db.ReviewDecks.AsNoTracking().Where(d => d.Id == deckId).Select(d => d.StoryJson).SingleAsync(ct);
            stored.ShouldContain("findingEvidence");
            db.ReviewIterations.Add(new ReviewIteration
            {
                Id = Guid.NewGuid(), RunId = id, Iteration = 2, Round = 2, Trigger = "recheck", BaseSha = BaseSha,
                HeadSha = HeadSha, StartedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
            using var recheck = await client.PostAsync($"{path}/open", null, ct);
            await AssertPendingAsync(recheck, 2, "Intake", "categorise", "select");
            factory.Completions.Requests.Count.ShouldBe(calls + 1);
            var list = await client.GetFromJsonAsync<JsonElement>(path, ct);
            list.GetProperty("decks").GetArrayLength().ShouldBe(1);
            var prior = list.GetProperty("decks")[0];
            prior.GetProperty("id").GetGuid().ShouldBe(deck.GetProperty("id").GetGuid());
            var history = await client.GetFromJsonAsync<JsonElement>($"{path}/{prior.GetProperty("id").GetString()}", ct);
            (await db.ReviewDecks.AsNoTracking().Where(d => d.Id == deckId).Select(d => d.StoryJson).SingleAsync(ct)).ShouldBe(stored);
            var projected = history.GetProperty("story");
            history.GetProperty("deck").GetProperty("stale").GetBoolean().ShouldBeTrue();
            projected.TryGetProperty("findingEvidence", out _).ShouldBeFalse();
            projected.GetProperty("pr").GetProperty("chips").EnumerateArray().Select(c => c.GetProperty("label").GetString())
                .ShouldBe(["Review evidence unverified. Open a new deck for current findings.", "feature", "concurrency"]);
            var summary = projected.GetProperty("slides")[0].GetProperty("columns")[0][0];
            summary.GetProperty("type").GetString().ShouldBe("card");
            summary.GetProperty("title").GetString().ShouldBe("Release the lease after the save");
            projected.GetRawText().ShouldNotContain("highest blast-radius score");
            projected.GetProperty("pending").GetRawText().ShouldBe(detail.GetProperty("story").GetProperty("pending").GetRawText());
            var reviewer = list.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "reviewer");
            foreach (var state in new[] { list, reviewer })
            {
                state.GetProperty("state").GetString().ShouldBe("stale");
                (state.TryGetProperty("currentDeckId", out var current) && current.ValueKind != JsonValueKind.Null).ShouldBeFalse();
            }
            prior.GetProperty("stale").GetBoolean().ShouldBeTrue();
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    [Test]
    [Arguments(25612, "categorise", "open")]
    [Arguments(25613, "select", "generate")]
    [Arguments(25614, "select", "rebuild")]
    [Arguments(25615, "select", "open")]
    public async Task C2561_Each_decision_must_be_finished_with_output_before_writing_a_deck(int number, string missing, string action)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        List<ReviewNodeExecution> rows = missing == "categorise" ? [DeckSelect()] : [DeckCategorise()];
        if (action == "rebuild")
        {
            var empty = DeckSelect();
            empty.OutputJson = null;
            rows.Add(empty);
        }
        if (missing == "select" && action == "open")
        {
            rows.Add(DeckSelect());
            var latest = DeckSelect();
            latest.Sequence = 3;
            latest.Status = ReviewNodeStatus.Running;
            latest.CompletedAt = null;
            rows.Add(latest);
        }

        var id = await SeedDeckAsync(number, ReviewStage.Select, rows, ct);
        using var client = factory.CreateClient();
        var path = $"/api/review-runs/{id}/decks";
        var calls = factory.Completions.Requests.Count;
        AnswerDeckRequests();
        try
        {
            using var response = action == "open" ? await client.PostAsync($"{path}/open?kind=release", null, ct)
                : await client.PostAsJsonAsync(path, new { rebuild = action == "rebuild" }, ct);
            await AssertPendingAsync(response, 1, "Select", missing);
            factory.Completions.Requests.Count.ShouldBe(calls);
            (await client.GetFromJsonAsync<JsonElement>(path, ct)).GetProperty("decks").GetArrayLength().ShouldBe(0);
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    [Test]
    [Arguments(25617, "open")]
    [Arguments(25618, "regenerate")]
    public async Task C2561Repair_Slide_writes_wait_for_the_current_iteration_and_leave_history_intact(int number, string action)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
        var id = await WalkPublishAsync(number, PublishGraph(new Dictionary<string, object?>()),
            DeckPublishRows(PublishCandidate("A", "Lock released too early", 13)));
        using var client = factory.CreateClient();
        AnswerDeckRequests();
        try
        {
            var opened = await OpenAsync(client, id, null);
            opened.GetProperty("pendingSlides").EnumerateArray().Select(s => s.GetInt32()).ShouldContain(1);
            var deckId = opened.GetProperty("deck").GetProperty("id").GetGuid();
            var path = $"/api/review-runs/{id}/decks/{deckId}";
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var store = scope.ServiceProvider.GetRequiredService<IReviewDeckStore>();
            var before = (await store.FindAsync(deckId, ct)).ShouldNotBeNull();
            var run = await db.ReviewRuns.SingleAsync(r => r.Id == id, ct);
            run.Stage = ReviewStage.Intake;
            db.ReviewIterations.Add(new ReviewIteration
            {
                Id = Guid.NewGuid(), RunId = id, Iteration = 2, Round = 2, Trigger = "recheck", BaseSha = BaseSha,
                HeadSha = HeadSha, StartedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);

            var calls = factory.Completions.Requests.Count;
            using var response = await client.PostAsync($"{path}/slides/1/{action}", null, ct);
            await AssertPendingAsync(response, 2, "Intake", "categorise", "select");
            factory.Completions.Requests.Count.ShouldBe(calls);
            var after = (await store.FindAsync(deckId, ct)).ShouldNotBeNull();
            after.StoryJson.ShouldBe(before.StoryJson);
            after.SlideVersionsJson.ShouldBe(before.SlideVersionsJson);
            (after.CostUsd, after.RegenerationCostUsd, after.InputTokens, after.OutputTokens)
                .ShouldBe((before.CostUsd, before.RegenerationCostUsd, before.InputTokens, before.OutputTokens));
            using var history = await client.GetAsync(path, ct);
            history.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    [Test]
    [Arguments(25623, "open")]
    [Arguments(25624, "regenerate")]
    [Arguments(25625, "legacy")]
    public async Task C2561Round_Same_head_revision_switch_keeps_slide_inputs_bound_to_their_own_graph(int number, string action)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var simple = Producer("simple-change", ReviewNodeKind.Code, 1, new SimpleChangeOutput(true, "repo", ["lease-rule"], [], null));
        simple.Outcome = "simple";
        var id = await SeedDeckAsync(number, ReviewStage.Approval, [simple], ct);
        using var client = factory.CreateClient();
        AnswerDeckRequests();
        try
        {
            var path = $"/api/review-runs/{id}/decks";
            var before = factory.Completions.Requests.Count;
            var opened = await OpenAsync(client, id, null);
            var original = factory.Completions.Requests.Skip(before).ShouldHaveSingleItem();
            original.Inputs.Single(i => i.Name == "deck.categorise").Body.ShouldBe("[Unavailable]");
            original.Inputs.Single(i => i.Name == "deck.checks").Body.ShouldBe("[Unavailable]");
            opened.GetProperty("pendingSlides").EnumerateArray().Select(s => s.GetInt32()).ShouldContain(1);
            var deckId = opened.GetProperty("deck").GetProperty("id").GetGuid();

            // Persist the state immediately after a NextRound switch, before the new decisions finish.
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = await db.ReviewRuns.SingleAsync(r => r.Id == id, ct);
            var originalRevision = run.WorkflowRevisionId;
            var graph = ReviewWorkflowYaml.LoadDefault();
            var next = graph with
            {
                Edges = graph.Edges.Select(e => e.From == "simple-change" && e.Label == "simple" ? e with { To = "categorise" } : e).ToList(),
            };
            var revision = new ReviewWorkflowRevision
            {
                Id = Guid.NewGuid(), Name = next.Name, Hash = next.Hash(), Scope = ReviewWorkflowScope.NextRound, CreatedAt = DateTime.UtcNow,
            };
            revision.GraphJson = JsonSerializer.Serialize(ReviewWorkflowService.ToDto(next, revision.Id), ReviewWorkflowService.GraphJsonOptions);
            db.ReviewWorkflowRevisions.Add(revision);
            (run.WorkflowRevisionId, run.WorkflowName, run.WorkflowHash) = (revision.Id, revision.Name, revision.Hash);
            run.Stage = ReviewStage.Intake;
            db.ReviewIterations.Add(new ReviewIteration
            {
                Id = Guid.NewGuid(), RunId = id, Iteration = 2, Round = 2, Trigger = "recheck", BaseSha = BaseSha,
                HeadSha = HeadSha, StartedAt = DateTime.UtcNow,
            });
            var second = Producer("simple-change", ReviewNodeKind.Code, 2, new SimpleChangeOutput(true, "repo", ["lease-rule"], [], null));
            (second.RunId, second.Iteration, second.Outcome) = (id, 2, "simple");
            db.ReviewNodeExecutions.Add(second);
            if (action == "legacy")
            {
                var outline = await db.ReviewDecks.SingleAsync(d => d.Id == deckId, ct);
                var story = System.Text.Json.Nodes.JsonNode.Parse(outline.StoryJson)!.AsObject();
                story.Remove("workflowRevisionId");
                outline.StoryJson = story.ToJsonString();
            }
            await db.SaveChangesAsync(ct);
            var calls = factory.Completions.Requests.Count;
            var slide = $"{path}/{deckId}/slides/1/{(action == "legacy" ? "open" : action)}";
            using (var early = await client.PostAsync(slide, null, ct))
                await AssertPendingAsync(early, 2, "Intake", "categorise", "select");
            factory.Completions.Requests.Count.ShouldBe(calls);

            foreach (var row in new[] { DeckCategorise(), DeckSelect() })
            {
                (row.RunId, row.Iteration, row.Sequence) = (id, 2, row.Sequence + 2);
                db.ReviewNodeExecutions.Add(row);
            }
            await db.SaveChangesAsync(ct);
            var list = await client.GetFromJsonAsync<JsonElement>(path, ct);
            var history = await client.GetFromJsonAsync<JsonElement>($"{path}/{deckId}", ct);
            history.GetProperty("story").GetProperty("pending").EnumerateArray().Select(p => p.GetInt32()).ShouldContain(0);
            // Revision 4 binds the outline to the decisions even when the head did not move.
            list.GetProperty("state").GetString().ShouldBe("stale");
            list.GetProperty("currentDeckId").ValueKind.ShouldBe(JsonValueKind.Null);
            list.GetProperty("decks")[0].GetProperty("id").GetGuid().ShouldBe(deckId);
            list.GetProperty("decks")[0].GetProperty("stale").GetBoolean().ShouldBeTrue();
            history.GetProperty("deck").GetProperty("stale").GetBoolean().ShouldBeTrue();
            factory.Completions.Requests.Count.ShouldBe(calls);

            var replacement = await OpenAsync(client, id, null);
            replacement.GetProperty("cached").GetBoolean().ShouldBeFalse();
            replacement.GetProperty("modelCalls").GetInt32().ShouldBe(1);
            replacement.GetProperty("deck").GetProperty("iteration").GetInt32().ShouldBe(2);
            var current = replacement.GetProperty("deck").GetProperty("id").GetGuid();
            current.ShouldNotBe(deckId);
            var outlineRequest = factory.Completions.Requests.Skip(calls).ShouldHaveSingleItem();
            outlineRequest.Inputs.Single(i => i.Name == "deck.categorise").Body.ShouldContain("reach 4");
            outlineRequest.Inputs.Single(i => i.Name == "deck.checks").Body.ShouldBe("SEED-0004 [Major] Check lease ownership");
            outlineRequest.Inputs.Single(i => i.Name == "deck.seeded-questions").Body.ShouldContain("Check lease ownership");

            // A historical slide still needs its own workflow, independent of the new current deck.
            if (action == "legacy")
            {
                using var refused = await client.PostAsync(slide, null, ct);
                refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
                var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(ct);
                problem.GetProperty("code").GetString().ShouldBe("review_deck_no_iteration");
                factory.Completions.Requests.Count.ShouldBe(calls + 1);
            }
            else
            {
                using var written = await client.PostAsync(slide, null, ct);
                written.StatusCode.ShouldBe(HttpStatusCode.OK, await written.Content.ReadAsStringAsync(ct));
                var result = await written.Content.ReadFromJsonAsync<JsonElement>(ct);
                var writer = factory.Completions.Requests.Skip(calls + 1).ShouldHaveSingleItem();
                writer.Inputs.Single(i => i.Name == "deck.checks").Body.ShouldBe("[Unavailable]");
                writer.Inputs.Single(i => i.Name == "deck.seeded-questions").Body.ShouldBe("none");
                var context = JsonSerializer.Deserialize<JsonElement>(writer.Inputs.Single(i => i.Name == "deck.story").Body);
                context.GetProperty("workflowRevisionId").GetGuid().ShouldBe(originalRevision!.Value);
                context.GetProperty("pr").GetProperty("chips").EnumerateArray()
                    .Select(c => c.GetProperty("label").GetString()).ShouldNotContain("concurrency");
                var source = result.GetProperty("deck").GetProperty("deck");
                source.GetProperty("id").GetGuid().ShouldBe(deckId);
                source.GetProperty("iteration").GetInt32().ShouldBe(1);
                source.GetProperty("stale").GetBoolean().ShouldBeTrue();
                result.GetProperty("deck").GetProperty("story").GetProperty("slides")[0].GetRawText()
                    .ShouldContain("The lock is released even when the save throws");
                if (action == "regenerate")
                {
                    result.GetProperty("version").GetProperty("version").GetInt32().ShouldBe(2);
                    result.GetProperty("deck").GetProperty("slideVersions").EnumerateArray()
                        .Select(v => v.GetProperty("version").GetInt32()).ShouldBe([1, 2]);
                }
                else
                {
                    result.GetProperty("cached").GetBoolean().ShouldBeFalse();
                    result.GetProperty("modelCalls").GetInt32().ShouldBe(1);
                    result.GetProperty("deck").GetProperty("slideVersions").GetArrayLength().ShouldBe(0);
                }
            }
            (await client.GetFromJsonAsync<JsonElement>(path, ct)).GetProperty("currentDeckId").GetGuid().ShouldBe(current);
            var cached = await OpenAsync(client, id, null);
            cached.GetProperty("cached").GetBoolean().ShouldBeTrue();
            cached.GetProperty("modelCalls").GetInt32().ShouldBe(0);
            cached.GetProperty("deck").GetProperty("id").GetGuid().ShouldBe(current);
            factory.Completions.Requests.Count.ShouldBe(calls + (action == "legacy" ? 1 : 2));
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    [Test]
    [Arguments(25619, true)]
    [Arguments(25620, false)]
    public async Task C2561Repair_A_degraded_decision_skips_deck_writes_without_failing_publish(int number, bool node)
    {
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var original = policy.Deck;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
        var rows = DeckPublishRows(PublishCandidate("A", "Lock released too early", 13));
        rows[0].Status = ReviewNodeStatus.FailedContinued;
        rows[0].OutputJson = null;
        AnswerDeckRequests();
        try
        {
            policy.Deck = new ReviewDeckPolicySettings { Generation = ReviewDeckGenerationMode.Auto };
            var calls = factory.Completions.Requests.Count;
            var id = await WalkPublishAsync(number, node ? DeckGraph() : PublishGraph(new Dictionary<string, object?>()), rows);
            using var deadline = new CancellationTokenSource(StepTimeout);
            var run = await ReadRecoveryRunAsync(id, deadline.Token);
            run.Nodes.Single(n => n.NodeId == "publish").Status.ShouldBe(ReviewNodeStatus.Succeeded);
            if (node)
                run.Nodes.Single(n => n.NodeId == "deck").Status.ShouldBe(ReviewNodeStatus.Succeeded);
            factory.Completions.Requests.Count.ShouldBe(calls);
            run.CostUsd.ShouldBe(0m);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.ReviewDecks.AnyAsync(d => d.RunId == id, deadline.Token)).ShouldBeFalse();
        }
        finally
        {
            policy.Deck = original;
            factory.Completions.Prompted = null;
        }
    }

    [Test]
    [Arguments(25621, "categorise")]
    [Arguments(25622, "select")]
    public async Task C2561Repair_Simple_outcome_waits_for_decisions_on_the_pinned_route(int number, string successor)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var graph = PublishGraph(new Dictionary<string, object?>());
        var custom = graph with
        {
            Edges = graph.Edges.Select(e => e.From == "simple-change" && e.Label == "simple" ? e with { To = successor } : e).ToList(),
        };
        var simple = Producer("simple-change", ReviewNodeKind.Code, 1, new SimpleChangeOutput(true, "repo", ["lease-rule"], [], null));
        simple.Outcome = "simple";
        var id = await SeedDeckAsync(number, ReviewStage.Intake, [simple], ct, custom);
        using var client = factory.CreateClient();
        AnswerDeckRequests();
        try
        {
            var calls = factory.Completions.Requests.Count;
            using var response = await client.PostAsync($"/api/review-runs/{id}/decks/open", null, ct);
            await AssertPendingAsync(response, 1, "Intake", successor == "select" ? ["select"] : ["categorise", "select"]);
            factory.Completions.Requests.Count.ShouldBe(calls);
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    [Test]
    [Arguments(25626, "yes")]
    [Arguments(25627, "no")]
    [Arguments(25628, "pending")]
    public async Task C2561Round_Simple_route_follows_the_downstream_choice_only_when_resolved(int number, string outcome)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var graph = PublishGraph(new Dictionary<string, object?>());
        var custom = graph with
        {
            Edges = graph.Edges.Select(e => e.From == "needs-human-approval" && e.Label == "no" ? e with { To = "categorise" } : e).ToList(),
        };
        var simple = Producer("simple-change", ReviewNodeKind.Code, 1, new SimpleChangeOutput(true, "repo", ["lease-rule"], [], null));
        simple.Outcome = "simple";
        var choice = Producer("needs-human-approval", ReviewNodeKind.Code, 2, new { needsHumanApproval = outcome == "yes" });
        if (outcome == "pending")
        {
            choice.Status = ReviewNodeStatus.Running;
            choice.CompletedAt = null;
            choice.OutputJson = null;
        }
        else
            choice.Outcome = outcome;
        var id = await SeedDeckAsync(number, ReviewStage.Approval, [simple, choice], ct, custom);
        using var client = factory.CreateClient();
        AnswerDeckRequests();
        try
        {
            var calls = factory.Completions.Requests.Count;
            if (outcome == "yes")
            {
                (await OpenAsync(client, id, null)).GetProperty("modelCalls").GetInt32().ShouldBe(1);
                factory.Completions.Requests.Count.ShouldBe(calls + 1);
                (await OpenAsync(client, id, null)).GetProperty("cached").GetBoolean().ShouldBeTrue();
                return;
            }
            using var response = await client.PostAsync($"/api/review-runs/{id}/decks/open", null, ct);
            await AssertPendingAsync(response, 1, "Approval", "categorise", "select");
            factory.Completions.Requests.Count.ShouldBe(calls);
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    [Test]
    public async Task C2561_A_simple_change_that_bypasses_both_decisions_can_still_open_a_deck()
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var simple = Producer("simple-change", ReviewNodeKind.Code, 1, new SimpleChangeOutput(true, "repo", ["lease-rule"], [], null));
        simple.Outcome = "simple";
        var id = await SeedDeckAsync(25616, ReviewStage.Approval, [simple], deadline.Token);
        using var client = factory.CreateClient();
        AnswerDeckRequests();
        try
        {
            (await OpenAsync(client, id, null)).GetProperty("modelCalls").GetInt32().ShouldBe(1);
            var seeded = (await ReadRecoveryRunAsync(id, deadline.Token)).Nodes.Single(n => n.NodeId == "simple-change");
            ReviewWalk.Output<SimpleChangeOutput>(seeded).ShouldNotBeNull().RuleIds.ShouldContain("lease-rule");
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    private string OpenSimpleDeckPr(int number)
    {
        var (baseSha, headSha) = ShasFor(number);
        factory.Host.Open(number, "Bump web to 7.1.287", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)], BumpDiff(ValuesPath, "7.1.275", "7.1.287"));
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\n  tag: 7.1.287\n";
        return headSha;
    }

    [Test]
    public async Task C2561Availability_Dry_run_stopped_at_human_approval_can_open_its_deck()
    {
        const int number = 25629;
        var head = OpenSimpleDeckPr(number);
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = LargeDeploymentsRepo, prNumber = number, dryRun = true });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var run = await WaitForAsync(client, id.ToString(), "Closed");
        var route = Outcomes(run, 1);
        route.ShouldContain(("simple-change", "Succeeded", "simple"));
        route.ShouldContain(("needs-human-approval", "Succeeded", "yes"));
        route.Last().ShouldBe(("human-approve", "Succeeded", "would-wait"));
        route.ShouldNotContain(n => n.Node == "categorise" || n.Node == "select");

        AnswerDeckRequests();
        try
        {
            var opened = await OpenAsync(client, id, null);
            opened.GetProperty("modelCalls").GetInt32().ShouldBe(1);
            opened.GetProperty("deck").GetProperty("headSha").GetString().ShouldBe(head);
            (await OpenAsync(client, id, null)).GetProperty("cached").GetBoolean().ShouldBeTrue();
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    [Test]
    [Arguments(25630, "reuse")]
    [Arguments(25631, "open")]
    [Arguments(25632, "regenerate")]
    public async Task C2561Availability_Superseded_checks_wait_keeps_the_original_outline_usable(int number, string action)
    {
        var head = OpenSimpleDeckPr(number);
        using var client = factory.CreateClient();
        var required = factory.Host.RequiredChecks;
        string? id = null;
        try
        {
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[head] = [new CodeHostCheck("build", CodeHostCheckState.Pending)];
            id = await StartAsync(client, DeploymentsRepo, number);
            var runId = Guid.Parse(id);
            var first = await WaitForAsync(client, id, "AwaitingChecks");
            var route = Outcomes(first, 1);
            route.ShouldContain(("simple-change", "Succeeded", "simple"));
            route.ShouldContain(("await-checks", "Waiting", null));
            route.ShouldNotContain(n => n.Node == "categorise" || n.Node == "select");
            AnswerDeckRequests();
            var outline = await OpenAsync(client, runId, null);
            outline.GetProperty("pendingSlides").EnumerateArray().Select(s => s.GetInt32()).ShouldContain(1);
            var deckId = outline.GetProperty("deck").GetProperty("id").GetGuid();

            using var round = await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { });
            round.StatusCode.ShouldBe(HttpStatusCode.OK, await round.Content.ReadAsStringAsync());
            var second = await WaitForAsync(client, id, "AwaitingChecks");
            second.GetProperty("iterations").EnumerateArray().Select(i => i.GetProperty("headSha").GetString())
                .ShouldBe([head, head]);
            Outcomes(second, 1).ShouldContain(("await-checks", "Skipped", null));
            Outcomes(second, 2).ShouldContain(("simple-change", "Succeeded", "simple"));
            Outcomes(second, 2).ShouldContain(("await-checks", "Waiting", null));

            var path = $"/api/review-runs/{id}/decks";
            var calls = factory.Completions.Requests.Count;
            if (action == "reuse")
            {
                var list = await client.GetFromJsonAsync<JsonElement>(path);
                list.GetProperty("state").GetString().ShouldBe("ready");
                list.GetProperty("currentDeckId").GetGuid().ShouldBe(deckId);
                var hit = await OpenAsync(client, runId, null);
                hit.GetProperty("cached").GetBoolean().ShouldBeTrue();
                hit.GetProperty("deck").GetProperty("id").GetGuid().ShouldBe(deckId);
                factory.Completions.Requests.Count.ShouldBe(calls);
                return;
            }

            using var written = await client.PostAsync($"{path}/{deckId}/slides/1/{action}", null);
            written.StatusCode.ShouldBe(HttpStatusCode.OK, await written.Content.ReadAsStringAsync());
            var result = await written.Content.ReadFromJsonAsync<JsonElement>();
            var detail = result.GetProperty("deck");
            detail.GetProperty("deck").GetProperty("id").GetGuid().ShouldBe(deckId);
            detail.GetProperty("deck").GetProperty("iteration").GetInt32().ShouldBe(1);
            detail.GetProperty("story").GetProperty("slides")[0].GetRawText()
                .ShouldContain("The lock is released even when the save throws");
            if (action == "regenerate")
                result.GetProperty("version").GetProperty("version").GetInt32().ShouldBe(2);
            else
                result.GetProperty("cached").GetBoolean().ShouldBeFalse();
            factory.Completions.Requests.Count.ShouldBe(calls + 1);
        }
        finally
        {
            factory.Completions.Prompted = null;
            factory.Host.Checks.TryRemove(head, out _);
            factory.Host.RequiredChecks = required;
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }
    }
}
