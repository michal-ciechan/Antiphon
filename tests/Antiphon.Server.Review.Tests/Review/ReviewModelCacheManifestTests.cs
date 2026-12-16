using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #136: the model-cache key manifest (named components, short hashes, labels that never hold prompt text, diff
/// text or credentials, stable for the same inputs), the diff between two manifests and its one-line reason, the
/// nearest-entry explanation of a miss and its bounds, what an execution keeps beside its output, and the eval's miss
/// reasons by component. Pure: no database, no model.
/// </summary>
[Category("Unit")]
public class ReviewModelCacheManifestTests
{
    private const string Secret = "sk-secret-never-hashed";
    private const string StateText = "diff: +1 -1 the very private change";

    private static readonly DecisionRequest Ask = new(StateText,
        [DecisionQuestion.Noul("external_contract", "Does it change a public contract?"),
         new DecisionQuestion("reach", DecisionQuestionKind.Score, "How far does it reach?", [new("Few"), new("Many")])]);

    private static ReviewDecisionProvider Jev(string baseUrl = "https://llm.example/v1") => new()
    {
        Dialect = JevDialects.LiteLlmSystemOne, BaseUrl = baseUrl, Model = "jev-latest", ApiKey = Secret,
    };

    private static ReviewDecisionProvider Cli() => new() { Dialect = ReviewDecisionSettings.ClaudeCliDialect, Model = "haiku", ApiKey = Secret };

    private static IReadOnlyList<ReviewModelCacheComponent> Decision(ReviewDecisionProvider? provider = null, string? cliVersion = null,
        DecisionRequest? request = null) =>
        ReviewModelCacheManifest.Build(ReviewModelCacheKey.Decision("7", "jev", provider ?? Jev(), null, cliVersion, request ?? Ask));

    private static string Names(IReadOnlyList<ReviewModelCacheComponent> manifest) => string.Join(",", manifest.Select(c => c.Name));

    [Test]
    public void A_decision_manifest_names_every_key_component_and_is_stable()
    {
        var manifest = Decision();
        Names(manifest).ShouldBe("epoch,kind,provider.dialect,provider.endpoint,provider.id,provider.model,provider.transport,"
            + "request.questions,request.state,schema");
        Decision().ShouldBe(manifest, "the same inputs give the same manifest");
        manifest.ShouldAllBe(c => c.Hash.Length == ReviewModelCacheManifest.HashLength);

        var label = manifest.ToDictionary(c => c.Name, c => c.Label);
        label["kind"].ShouldBe("decision");
        label["epoch"].ShouldBe("7");
        label["schema"].ShouldBe(ReviewModelCacheKey.SchemaVersion.ToString());
        label["provider.model"].ShouldBe("jev-latest");
        label["request.state"].ShouldBe($"{StateText.Length} chars");
        label["request.questions"].ShouldBe("2 questions: external_contract, reach");

        var cli = Decision(Cli(), "2.1.327");
        Names(cli).ShouldContain("cli.flags,cli.name,cli.tools,cli.version");
        cli.Single(c => c.Name == "cli.version").Label.ShouldBe("2.1.327");
        cli.Single(c => c.Name == "cli.name").Label.ShouldBe("claude-code");
        cli.Single(c => c.Name == "cli.flags").Label!.ShouldContain("strictMcpConfig=true");
    }

    [Test]
    public void A_manifest_never_holds_a_credential_prompt_text_or_an_endpoint_secret()
    {
        var manifest = Decision(Jev("https://user:pw@llm.example/v1?token=abc#frag"));
        var text = string.Join("\n", manifest.Select(c => $"{c.Name} {c.Hash} {c.Label}"));
        text.ShouldNotContain(Secret);
        text.ShouldNotContain("very private change");
        text.ShouldNotContain("public contract");
        text.ShouldNotContain("pw");
        text.ShouldNotContain("token=abc");
        manifest.Single(c => c.Name == "provider.endpoint").Label.ShouldBe("https://llm.example/v1");
    }

    [Test]
    public void A_completion_manifest_names_each_input_and_the_sampling_parameters()
    {
        var provider = new ReviewCompletionProvider
        {
            Dialect = ReviewCompletionDialects.AnthropicMessages, Model = "claude-haiku-5-5", MaxOutputTokens = 4000, ApiKey = Secret,
        };
        var request = new CompletionRequest("Verify each finding.",
            [new CompletionInput("finding", "F1 body", "F1"), new CompletionInput("finding", "F2 body", "F2"), new CompletionInput("diff", "+x")],
            "decision-response/1.0");
        var manifest = ReviewModelCacheManifest.Build(ReviewModelCacheKey.Completion("1", "anthropic", provider, null, null, request));

        Names(manifest).ShouldBe("epoch,input.diff,input.finding,input.finding#2,kind,provider.agentKind,provider.apiVersion,provider.dialect,"
            + "provider.endpoint,provider.id,provider.model,provider.modelLevel,provider.transport,request.expect,request.instructions,"
            + "sampling.effort,sampling.maxOutputTokens,schema");
        manifest.Single(c => c.Name == "sampling.maxOutputTokens").Label.ShouldBe("4000");
        manifest.Single(c => c.Name == "input.finding").Label.ShouldBe("7 chars");

        var changed = ReviewModelCacheManifest.Build(ReviewModelCacheKey.Completion("1", "anthropic", provider, null, null,
            request with { Inputs = [request.Inputs[0], request.Inputs[1], new CompletionInput("diff", "+y")] }));
        ReviewModelCacheManifest.Diff(changed, manifest).Select(d => d.Name).ShouldBe(["input.diff"]);
    }

    [Test]
    public void A_reviewer_manifest_splits_the_pack_at_the_group_heading_and_keeps_the_brief_apart_from_the_pack()
    {
        var settings = new ReviewAgentSettings { Transport = ReviewAgentTransports.Cli };
        var agent = new ReviewerAgent(new ReviewerCliAgent("claude-code", "2.1.327", "sonnet"), HasCheckout: true);
        const string prefix = "# Pack\nfiles: a.cs\n```diff\n+secret diff line\n```\n";
        var request = Reviewer(prefix + "\n# Reviewer group: correctness (standard tier)\n## Check SEED-0001 [major]: Leases\nOld text\n", "aaaa1111bbbb2222");
        IReadOnlyList<ReviewModelCacheComponent> Manifest(ReviewAgentRequest r, ReviewerAgent? a = null) =>
            ReviewModelCacheManifest.Build(ReviewModelCacheKey.Reviewer("1", settings, r, a ?? agent));
        var manifest = Manifest(request);

        var names = manifest.Select(c => c.Name).ToList();
        names.ShouldContain("pack.prefix");
        names.ShouldContain("pack.suffix");
        names.ShouldContain("request.brief");
        names.ShouldContain("repository.commit");
        names.ShouldContain("agent.model");
        names.ShouldContain("cli.version");
        names.ShouldNotContain("request.pack");
        names.ShouldNotContain("request.packHash");
        string.Join("\n", manifest.Select(c => c.Label)).ShouldNotContain("secret diff line");

        Manifest(request with { RunId = Guid.NewGuid(), Iteration = 3, Attempt = 2, NodeExecutionId = Guid.NewGuid() })
            .ShouldBe(manifest, "the run identity is not an input");

        // A check's text changed: only the pack suffix differs, not the brief that inlines the pack.
        var edited = request with { Pack = request.Pack.Replace("Old text", "New text"), PackHash = "cccc3333dddd4444" };
        var changes = ReviewModelCacheManifest.Diff(Manifest(edited), manifest);
        changes.Select(c => c.Name).ShouldBe(["pack.suffix"]);
        ReviewModelCacheManifest.Describe(changes).ShouldBe("miss: pack.suffix changed; everything else equal");

        var upgraded = ReviewModelCacheManifest.Diff(Manifest(request, agent with { Cli = agent.Cli! with { Version = "2.1.330" } }), manifest);
        ReviewModelCacheManifest.Describe(upgraded).ShouldBe("miss: cli.version 2.1.327 → 2.1.330; everything else equal");
    }

    [Test]
    public void A_diff_reports_changed_added_and_removed_components_and_the_reason_caps_the_list()
    {
        var before = Decision(Cli(), "2.1.327");
        var after = Decision(Cli(), "2.1.330", Ask with { State = "diff: +2 -2" });
        var changes = ReviewModelCacheManifest.Diff(after, before);
        changes.ShouldBe([
            new ReviewModelCacheChange("cli.version", ReviewModelCacheChange.Changed, "2.1.327", "2.1.330"),
            new ReviewModelCacheChange("request.state", ReviewModelCacheChange.Changed, $"{StateText.Length} chars", "11 chars"),
        ]);
        ReviewModelCacheManifest.Describe(changes).ShouldBe("miss: cli.version 2.1.327 → 2.1.330; request.state changed; everything else equal");

        var http = Decision();
        var kinds = ReviewModelCacheManifest.Diff(http, before);
        kinds.Where(c => c.Change == ReviewModelCacheChange.Removed).Select(c => c.Name).ShouldBe(["cli.flags", "cli.name", "cli.tools", "cli.version"]);
        ReviewModelCacheManifest.Diff(before, http).Where(c => c.Change == ReviewModelCacheChange.Added).Count().ShouldBe(4);

        var many = Enumerable.Range(1, 6).Select(i => new ReviewModelCacheChange($"c{i}", ReviewModelCacheChange.Changed, null, null)).ToList();
        ReviewModelCacheManifest.Describe(many).ShouldBe("miss: c1 changed; c2 changed; c3 changed; c4 changed; 2 more changed; everything else equal");
    }

    [Test]
    public void A_miss_is_explained_against_the_nearest_earlier_entry()
    {
        var current = Lookup(Decision(Cli(), "2.1.330"));
        ReviewModelCacheExplainer.Explain(current, []).Reason.ShouldBe("miss: no prior entry for this call");
        ReviewModelCacheExplainer.Explain(current, []).Reasons.ShouldBe([ReviewModelCacheRecord.ReasonNoPriorEntry]);
        ReviewModelCacheExplainer.Explain(null, [Peer(Decision())]).Reasons.ShouldBe([ReviewModelCacheRecord.ReasonNoManifest]);

        var far = Peer(Decision(Cli(), "2.1.100", Ask with { State = "other" }), minutesAgo: 1);
        var near = Peer(Decision(Cli(), "2.1.327"), minutesAgo: 5);
        var legacy = new ReviewModelCachePeer(Guid.NewGuid(), Guid.NewGuid(), 1, DateTime.UtcNow, "miss", "k-old", "{\"selected\":[]}");
        var explained = ReviewModelCacheExplainer.Explain(current, [far, legacy, near]);
        explained.Nearest!.ExecutionId.ShouldBe(near.ExecutionId, "the fewest differing components wins over the newest");
        explained.Reason.ShouldBe("miss: cli.version 2.1.327 → 2.1.330; everything else equal");
        explained.Reasons.ShouldBe(["cli.version"]);
        explained.Candidates.Count.ShouldBe(3);
        explained.Candidates.Single(c => c.ExecutionId == legacy.ExecutionId).HasManifest.ShouldBeFalse();

        ReviewModelCacheExplainer.Explain(current, [legacy]).Reasons.ShouldBe([ReviewModelCacheRecord.ReasonUnexplained]);

        // The same key was cached before: its entry expired, was pruned or rejected.
        var gone = ReviewModelCacheExplainer.Explain(current, [Peer(current.Manifest, key: current.Key)]);
        gone.Reasons.ShouldBe([ReviewModelCacheRecord.ReasonEntryGone]);
        gone.Reason.ShouldStartWith("miss: the same key was cached on ");
    }

    [Test]
    public void At_most_the_bounded_number_of_earlier_entries_is_compared()
    {
        var current = Lookup(Decision(Cli(), "2.1.330"));
        var peers = Enumerable.Range(0, ReviewModelCacheExplainer.MaxPeers + 4).Select(i => Peer(Decision(Cli(), $"2.0.{i}"), minutesAgo: i)).ToList();
        var explained = ReviewModelCacheExplainer.Explain(current, peers);
        explained.Candidates.Count.ShouldBe(ReviewModelCacheExplainer.MaxPeers);
        explained.Candidates.Select(c => c.ExecutionId).ShouldBe(peers.Take(ReviewModelCacheExplainer.MaxPeers).Select(p => p.ExecutionId));
        explained.Nearest!.ExecutionId.ShouldBe(peers[0].ExecutionId, "on a tie the newest wins");
        ReviewModelCacheExplainer.MaxPeers.ShouldBeLessThanOrEqualTo(5);
        ReviewModelCacheExplainer.MaxRuns.ShouldBeLessThanOrEqualTo(20);
    }

    [Test]
    public void An_execution_keeps_its_lookups_beside_an_object_output_only_and_the_entry_stamp_reads_back()
    {
        var lookups = new List<ReviewModelCacheLookup>
        {
            new("decision", "hit", "k1", Decision()),
            new("decision", "miss", "k2", Decision(Cli(), "2.1.330")),
        };
        var stored = ReviewModelCacheRecord.Create("miss", lookups, "miss: cli.version changed", ["cli.version"]);
        stored.Key.ShouldBe("k2", "a miss keeps the manifest of its first missed call");
        stored.Lookups.Count.ShouldBe(2);

        var output = ReviewModelCacheRecord.Attach("{\"changeKind\":\"feature\"}", stored)!;
        output.ShouldContain("\"changeKind\":\"feature\"");
        var read = ReviewModelCacheRecord.Read(output)!;
        read.Reason.ShouldBe("miss: cli.version changed");
        read.Reasons.ShouldBe(["cli.version"]);
        read.Manifest.ShouldBe(lookups[1].Manifest);
        ReviewModelCacheRecord.Attach(null, stored).ShouldBeNull("an execution with no output keeps none");
        ReviewModelCacheRecord.Attach("[1,2]", stored).ShouldBe("[1,2]");
        ReviewModelCacheRecord.Read("{\"changeKind\":\"feature\"}").ShouldBeNull();

        // The run detail's cacheReason: the kept reason, a fixed one for a bypass, none when the cache was not in play.
        ReviewService.CacheReason(new() { CacheStatus = "miss", OutputJson = output }).ShouldBe("miss: cli.version changed");
        ReviewService.CacheReason(new() { CacheStatus = "bypassed" }).ShouldBe(ReviewModelCacheExplainer.BypassedReason);
        ReviewService.CacheReason(new() { OutputJson = output }).ShouldBeNull();

        var many = Enumerable.Range(0, ReviewModelCacheRecord.MaxStoredLookups + 3).Select(i => new ReviewModelCacheLookup("completion", "miss", $"k{i}", [])).ToList();
        var bounded = ReviewModelCacheRecord.Create("miss", many, null, []);
        bounded.Lookups.Count.ShouldBe(ReviewModelCacheRecord.MaxStoredLookups);
        bounded.LookupsOmitted.ShouldBe(3);

        var origin = new ReviewModelCacheOrigin(Guid.NewGuid(), Guid.NewGuid(), "categorise", null, 1);
        var response = ReviewModelCacheRecord.Stamp("{\"text\":\"answer\"}", lookups[0].Manifest, origin);
        response.ShouldContain("\"text\":\"answer\"");
        var (manifest, made) = ReviewModelCacheRecord.ReadEntry(response);
        manifest.ShouldBe(lookups[0].Manifest);
        made.ShouldBe(origin);
        ReviewModelCacheRecord.ReadEntry("{\"text\":\"answer\"}").ShouldBe((null, null));
    }

    [Test]
    public void An_eval_counts_its_misses_by_reason()
    {
        var misses = ReviewModelCacheExplainer.Aggregate([
            ["pack.suffix"], ["pack.suffix"], ["pack.suffix", "cli.version"], ["cli.version"], [ReviewModelCacheRecord.ReasonNoPriorEntry], null,
        ]);
        misses.Misses.ShouldBe(6);
        misses.Reasons.ShouldBe([
            new ReviewEvalCacheMissReason("pack.suffix", 3), new ReviewEvalCacheMissReason("cli.version", 2),
            new ReviewEvalCacheMissReason(ReviewModelCacheRecord.ReasonNoPriorEntry, 1), new ReviewEvalCacheMissReason(ReviewModelCacheRecord.ReasonUnexplained, 1),
        ]);
        misses.Summary.ShouldBe("6 misses: 3 pack.suffix, 2 cli.version, 1 no-prior-entry, 1 unexplained");
        ReviewModelCacheExplainer.Aggregate([]).Summary.ShouldBe("no cache misses");
        ReviewModelCacheExplainer.Aggregate([["cli.version"]]).Summary.ShouldBe("1 miss: 1 cli.version");
    }

    private static ReviewModelCacheLookup Lookup(IReadOnlyList<ReviewModelCacheComponent> manifest, string key = "current") =>
        new(ReviewModelCacheKey.DecisionKind, ReviewModelCacheOutcome.Miss, key, manifest);

    private static ReviewModelCachePeer Peer(IReadOnlyList<ReviewModelCacheComponent> manifest, int minutesAgo = 1, string? key = null)
    {
        var lookup = Lookup(manifest, key ?? Guid.NewGuid().ToString("N"));
        var output = ReviewModelCacheRecord.Attach("{}", ReviewModelCacheRecord.Create(ReviewModelCacheOutcome.Miss, [lookup], null, []));
        return new ReviewModelCachePeer(Guid.NewGuid(), Guid.NewGuid(), 1, DateTime.UtcNow.AddMinutes(-minutesAgo), ReviewModelCacheOutcome.Miss,
            lookup.Key, output);
    }

    private static ReviewAgentRequest Reviewer(string pack, string packHash) => new(Guid.NewGuid(), 1, 1, "correctness", pack, packHash,
        ["SEED-0001"], "acme/widgets", 41, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 1, Tier: "standard", NodeExecutionId: Guid.NewGuid());
}
