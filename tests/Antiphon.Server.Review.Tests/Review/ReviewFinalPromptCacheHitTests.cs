using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #181 follow-up: executions answered from the model cache (#118) on the final prompts view. A later run's categorise and
/// reviewer executions were cache hits (no call made, no call record): each is listed as <c>cache-hit</c> with the prompt of the call
/// that first made the answer, read from the origin run's stored request (the System One body decoded field by field; the api
/// reviewer's #162 layout, its shared prefix the second system block) and matching it byte for byte, naming the origin run and call. A
/// hit whose entry is gone, or whose origin run the viewer cannot read, is still listed as a cache hit, with what is known.
/// </summary>
[Category("Unit")]
public sealed class ReviewFinalPromptCacheHitTests
{
    private const string RepoLabel = "repo@eeeeeeeeeeee";
    private static readonly string BaseSha = new('e', 40);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Test]
    public async Task Cache_hits_show_the_prompt_of_the_call_that_first_made_the_answer_and_are_never_left_out()
    {
        var runs = new InMemoryReviewStore();
        var artifacts = new MemoryArtifacts();
        var caches = new FakeCaches();
        var origin = Run(runs);
        var later = Run(runs);

        // The origin run's categorise made two calls (the answer and a sample); its entry names the first.
        const string state = "Title: Use `Math.Round` + don't round twice\n\nDescription:\nline two\n";
        var decision = new DecisionRequest(state, [ReviewCategorisation.Questions[0], ReviewCategorisation.Questions[3]]);
        var categorise = Node(origin, "categorise", null, 1);
        var answered = Guid.NewGuid();
        var sampled = Guid.NewGuid();
        var jevBody = JevSystemOneClient.BuildBody(decision, "jev-model").ToJsonString();
        Call(artifacts, origin, categorise, answered, 0, "decision", "Http", jevBody);
        Call(artifacts, origin, categorise, sampled, 1, "decision", "Http", JevSystemOneClient.BuildBody(decision with { State = "other" }, "jev-model").ToJsonString());
        artifacts.Write(categorise, 1, ReviewArtifactParts.TemplateRender,
            ReviewWalk.ToJson(new ReviewTemplateRender("categorise", "h", "repo", state, new Dictionary<string, int>(), [])));
        caches.Entries["k-categorise"] = new ReviewModelCacheOrigin(origin.Id, categorise.Id, "categorise", null, 1, answered);

        // The origin run's api reviewer: its Messages API body as #162 lays it out (system prompt, shared prefix as a cached second system block).
        var reviewer = Node(origin, "reviewer", "correctness", 2);
        var check = ReviewCheckParser.Parse("---\nid: REPO-0001\ntitle: Money is rounded once\nseverity: major\nflags: []\nstatus: active\n"
            + "requiresHuman: false\ntriggers: {}\n---\n# @model: Prompt\nRound money in one place only.\n", ".antiphon/review/checks/correctness/REPO-0001.md",
            "correctness").Check!;
        var group = new ReviewGroup("correctness", [check.Id], false, ReviewGrouping.DeepTier, 100);
        var shared = "# Pull request\nTitle: Round the money in one place\n\n## Diff\n+total = Math.Round(total, 2);\n\n";
        var suffix = ReviewSelectionSteps.Suffix(group, new Dictionary<string, ReviewCheck> { [check.Id] = check });
        var request = new ReviewAgentRequest(origin.Id, 1, 1, group.Key, shared + suffix + "Repo rule.\n", "abcdef0123456789", group.CheckIds, "acme/widgets", 7,
            new string('b', 40), 1, PackSpans: [new ReviewPromptSpan("diff", shared.IndexOf("+total", StringComparison.Ordinal), 31),
                new ReviewPromptSpan("checks", shared.Length, suffix.Length), new ReviewPromptSpan("policy", shared.Length + suffix.Length, "Repo rule.\n".Length)]);
        var prompt = ApiReviewAgentRunner.Prompt(request, new ReviewAgentSettings(), tools: false);
        var apiBody = ReviewApiHttpModel.AnthropicBody(new ReviewApiRequest(new ReviewApiEndpoint("review-api", "anthropic-messages", null, "claude-test", null),
            prompt.System, prompt.Segments, [], [])).ToJsonString();
        var reviewerCall = Guid.NewGuid();
        Call(artifacts, origin, reviewer, reviewerCall, 0, "reviewer", "api", apiBody);
        caches.Entries["k-reviewer"] = new ReviewModelCacheOrigin(origin.Id, reviewer.Id, null, "correctness", 1);

        // The later run: every execution a hit; one entry is gone, one names a run the viewer cannot read.
        caches.Entries["k-elsewhere"] = new ReviewModelCacheOrigin(Guid.NewGuid(), Guid.NewGuid(), "verify", null, 1, Guid.NewGuid());
        var hits = new[]
        {
            Node(later, "categorise", null, 1, "k-categorise"), Node(later, "reviewer", "correctness", 2, "k-reviewer"),
            Node(later, "verify", null, 3, "k-gone"), Node(later, "select", null, 4, "k-elsewhere"),
        };

        var view = await Service(runs, artifacts, caches).RunPromptsAsync(View(), later, CancellationToken.None);

        view.Prompts.Select(p => (p.Key, p.Source)).ShouldBe([
            ("categorise", "cache-hit"), ("reviewer/correctness", "cache-hit"), ("verify", "cache-hit"), ("select", "cache-hit"),
        ], "every hit is listed, the categorise hit included");
        view.Prompts.Select(p => p.ExecutionId).ShouldBe(hits.Select(h => (Guid?)h.Id));

        // Categorise: the origin call's System One body, decoded and labelled, byte for byte, naming the origin run and call.
        var decided = view.Prompts[0];
        decided.CacheOrigin.ShouldNotBeNull();
        (decided.CacheOrigin.PromptFrom, decided.CacheOrigin.RunId, decided.CacheOrigin.ExecutionId, decided.CacheOrigin.CallId, decided.CacheOrigin.Key)
            .ShouldBe(("origin-call", origin.Id, categorise.Id, answered, "k-categorise"));
        (decided.Dialect, decided.MatchesRequest, decided.CallId).ShouldBe(("system-one", true, answered));
        decided.RequestUrl.ShouldBe($"/api/review-runs/{origin.Id}/executions/{categorise.Id}/artifacts/{ReviewArtifactParts.CallRequest(answered)}?attempt=1");
        decided.Parts[0].Text.ShouldBe(state);
        decided.Parts[0].Sections.Single().Source.ShouldStartWith("categorise state template (repo)");
        decided.Parts.Select(p => p.Part).ShouldBe(["state", "question", "criteria", "question", "criteria"]);
        decided.Parts.Single(p => p.Part == "question" && p.Name == "change_kind").Sections.Single().Kind.ShouldBe("built-in");
        decided.Problems.ShouldHaveSingleItem().ShouldContain($"in run {origin.Id}");
        decided.Usage.ShouldBeNull();

        // The reviewer: the origin call's request in the #162 layout, joined back byte for byte.
        var reviewed = view.Prompts[1];
        (reviewed.CacheOrigin!.PromptFrom, reviewed.CacheOrigin.RunId, reviewed.CacheOrigin.ExecutionId).ShouldBe(("origin-call", origin.Id, reviewer.Id));
        reviewed.MatchesRequest.ShouldBe(true);
        reviewed.Parts.Select(p => (p.Part, p.RequestPath)).ShouldBe([
            ("system", "system[0].text"), ("shared-prefix", "system[1].text"), ("group-tail", "messages[0].content[0].text"),
            ("user-message", "messages[0].content[1].text"),
        ]);
        string.Concat(reviewed.Parts.Skip(1).Select(p => p.Text)).ShouldBe(prompt.Text);
        foreach (var part in reviewed.Parts)
            string.Concat(part.Sections.Select(s => s.Text)).ShouldBe(part.Text);

        // An entry that is gone, and an origin run the viewer cannot read: still listed, with no run named.
        var gone = view.Prompts[2];
        (gone.CacheOrigin!.PromptFrom, gone.CacheOrigin.RunId, gone.Parts.Count).ShouldBe(("none", null, 0));
        gone.Problems.ShouldHaveSingleItem().ShouldContain("no longer stored");
        var elsewhere = view.Prompts[3];
        (elsewhere.CacheOrigin!.PromptFrom, elsewhere.CacheOrigin.RunId, elsewhere.CacheOrigin.CallId).ShouldBe(("none", null, null));
        elsewhere.Problems.ShouldHaveSingleItem().ShouldContain("gone or that you cannot read");
    }

    private static ReviewRun Run(InMemoryReviewStore runs)
    {
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), StartedAt = new DateTime(2026, 12, 7, 8, 0, 0, DateTimeKind.Utc),
            Subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7 },
        };
        runs.Runs.Add(run);
        return run;
    }

    private static ReviewNodeExecution Node(ReviewRun run, string nodeId, string? item, int sequence, string? hitKey = null)
    {
        var node = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = nodeId, ItemKey = item, Iteration = 1, Sequence = sequence, StartedAt = run.StartedAt,
            CacheStatus = hitKey is null ? null : ReviewModelCacheOutcome.Hit, CacheKey = hitKey,
        };
        run.Nodes.Add(node);
        return node;
    }

    /// <summary>One call's #171 record and request, as the chain's call capture writes them.</summary>
    private static void Call(MemoryArtifacts artifacts, ReviewRun run, ReviewNodeExecution node, Guid callId, int sequence, string kind, string transport,
        string body)
    {
        var record = new ReviewModelCallRecord(ReviewModelCallRecord.SchemaName, callId, run.Id, 1, node.Id, node.NodeId, 1, sequence, "chain", 0, kind,
            "provider", transport, "model", "model-resolved", ReviewArtifactParts.CallRequest(callId), null, null, 0.01m, "actual", null, null, "ok",
            "completed", null, null, null, null, run.StartedAt, 10, null, false);
        artifacts.Write(node, 1, ReviewArtifactParts.CallRecord(callId), JsonSerializer.Serialize(record, Web));
        artifacts.Write(node, 1, ReviewArtifactParts.CallRequest(callId), body);
    }

    private static ReviewFinalPromptService Service(InMemoryReviewStore runs, MemoryArtifacts artifacts, FakeCaches caches)
    {
        var reads = new ReviewReadScope(runs, Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.None } }),
            new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())));
        return new ReviewFinalPromptService(new EmptyStore(), runs, reads, new ReviewViewer("admin", null, []), null!,
            Options.Create(new ReviewAgentSettings()), null, artifacts, caches, Options.Create(new ReviewDecisionSettings()));
    }

    private static ReviewEffectiveConfigDto View() => new()
    {
        Mode = ReviewEffectiveConfig.RunMode, Host = ReviewHost.GitHub, Repo = "acme/widgets", BaseSha = BaseSha,
        Layers =
        [
            new("system", "system"), new("instance", "instance"),
            new(RepoLabel, "repo") { Repo = "acme/widgets", Path = ".antiphon/review", Sha = BaseSha, Link = $"https://github.com/acme/widgets/commit/{BaseSha}" },
        ],
        Hashes = new ReviewEffectiveHashes("h", new Dictionary<string, string>()),
        Checks = [],
        Prompts = [],
        Workflow = new ReviewEffectiveWorkflow("pr-review", "h", null, [], [], []),
        Models = new ReviewEffectiveModels([], [], [], []),
        Policy = new ReviewEffectiveConfigPolicy("h", "default", false, new JsonObject(), [], [], []),
    };

    private sealed class EmptyStore : IReviewFinalPromptStore
    {
        public Task<List<ReviewContextPack>> ContextPacksAsync(Guid runId, CancellationToken ct) => Task.FromResult(new List<ReviewContextPack>());

        public Task<List<ReviewPromptChangeRequest>> ChangeRequestsAsync(Guid? runId, string? repo, CancellationToken ct) =>
            Task.FromResult(new List<ReviewPromptChangeRequest>());
    }

    /// <summary>Cache entries by key, each stamped with the origin that made it (#136).</summary>
    private sealed class FakeCaches : IReviewModelCacheReadStore
    {
        public Dictionary<string, ReviewModelCacheOrigin> Entries { get; } = [];

        public Task<ReviewModelCacheOriginEntryRow?> EntryAsync(string key, CancellationToken ct) => Task.FromResult(Entries.TryGetValue(key, out var made)
            ? new ReviewModelCacheOriginEntryRow(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc), 1, ReviewModelCacheRecord.Stamp("{}", null, made))
            : null);

        public Task<IReadOnlyList<ReviewModelCachePeer>> PeersAsync(ReviewHost host, string repo, int? prNumber, Guid executionId, string nodeId,
            string? itemKey, DateTime before, CancellationToken ct) => throw new NotSupportedException();

        public Task<DateTime?> CachedAtAsync(ReviewModelCacheLookup primary, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<string?>> MissOutputsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReviewModelCacheExecutionRow?> ExecutionAsync(Guid runId, Guid executionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReviewModelCacheSubjectRow> SubjectAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<string>> StoredKeysAsync(List<string> keys, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<ReviewModelCacheEntryRow>> EntriesAsync(IReadOnlyCollection<string> keys, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReviewModelCacheOriginExecutionRow?> OriginExecutionAsync(Guid id, ReviewModelCacheOrigin made, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>Artifacts by execution, attempt and part.</summary>
    private sealed class MemoryArtifacts : IReviewArtifactStore
    {
        private readonly ConcurrentDictionary<(Guid Execution, int Attempt, string Part), string> _parts = new();

        public bool Enabled => true;
        public int MaxBytes => int.MaxValue;

        public void Write(ReviewNodeExecution node, int attempt, string part, string text) => _parts[(node.Id, attempt, part)] = text;

        public Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct)
        {
            _parts[(location.ExecutionId, attempt, part)] = text;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewArtifactPart>>(_parts.Keys.Where(k => k.Execution == location.ExecutionId)
                .Select(k => new ReviewArtifactPart(k.Attempt, k.Part)).ToArray());

        public Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            Task.FromResult(_parts.GetValueOrDefault((location.ExecutionId, attempt, part)));

        public Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct) => throw new NotSupportedException();
    }
}
