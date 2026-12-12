using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewActivationEvalTests
{
    [Test]
    public async Task C2183_A_regression_does_not_admit()
    {
        ReviewActivationEval.Allows(enabled: true, decision: ReviewLayerCandidateEvals.Regressed, pending: 0, skipped: 0, liveHash: "aa", candidateHash: "bb", holdLiveHash: "aa", holdCandidateHash: "bb").ShouldBeFalse();

        const string clean = ReviewLayerCandidateEvals.NoRegression;
        ReviewActivationEval.Allows(true, clean, 1, 0, "aa", "bb", "aa", "bb").ShouldBeFalse();
        ReviewActivationEval.Allows(true, clean, 0, 1, "aa", "bb", "aa", "bb").ShouldBeFalse();
        ReviewActivationEval.Allows(true, clean, 0, 0, "aa", "bb", "aa", "bb").ShouldBeTrue();
        ReviewActivationEval.Allows(true, null, 0, 0, "aa", "bb", "aa", "bb").ShouldBeFalse();

        const string evalIds = "111111111111:222222222222";
        var refused = new ReviewSourcePinEvent { Action = "Pending", FromSha = "aa", ConfigSha = "bb", ToSha = evalIds };
        var accepted = new ReviewSourcePinEvent { Action = "Pending", FromSha = "aa", ConfigSha = "bb", ToSha = evalIds };
        var writes = 0;
        Task WriteDraft() { writes++; return Task.CompletedTask; }
        await ReviewActivationEvalGate.CompleteAsync(refused, new(ReviewLayerCandidateEvals.Regressed), "aa", "bb", WriteDraft);
        refused.Action.ShouldBe(ReviewSourcePins.Rejected);
        writes.ShouldBe(0);

        await ReviewActivationEvalGate.CompleteAsync(accepted, new(clean), "aa", "bb", WriteDraft);
        accepted.Action.ShouldBe(ReviewSourcePins.Accepted);
        writes.ShouldBe(1);
        await ReviewActivationEvalGate.CompleteAsync(accepted, new(clean), "aa", "bb", WriteDraft);
        writes.ShouldBe(1);
        ReviewActivationEvalGate.Pair(accepted.ToSha, out var baseline, out var candidate).ShouldBeTrue();
        accepted.ToSha.ShouldBe(baseline + ":" + candidate);
        accepted.ToSha.Length.ShouldBeLessThan(64);
    }

    [Test]
    public async Task C2183_The_switch_off_admits_without_an_eval()
    {
        ReviewActivationEval.Allows(false, ReviewLayerCandidateEvals.Regressed, 1, 1, "live", "candidate", "old", "other").ShouldBeTrue();

        var parked = new ReviewSourcePinEvent { Action = "Pending", Draft = "proposed" };
        var scopes = new UnusedScopes(parked);
        var gate = new ReviewActivationEvalGate(scopes, Options.Create(new ReviewActivationEvalSettings()), Options.Create(new ReviewSettings()),
            TimeProvider.System, new ReviewExecutorSignal(), NullLogger<ReviewActivationEvalGate>.Instance);
        await gate.AdvanceAsync(CancellationToken.None);
        scopes.Reads.ShouldBe(0);
        parked.Action.ShouldBe("Pending");

        var settings = new ReviewActivationEvalSettings();
        settings.Enabled.ShouldBeFalse();
        settings.Suite.ShouldBeNull();
        settings.Problems().ShouldBeEmpty();
        settings.Suite = "../golden";
        settings.Problems().ShouldContain(problem => problem.Contains("Review:ActivationEval:Suite", StringComparison.Ordinal));
        settings.Suite = "golden-v2";
        settings.Problems().ShouldBeEmpty();

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Antiphon.sln")))
            root = root.Parent;
        root.ShouldNotBeNull();
        var guide = File.ReadAllText(Path.Combine(root!.FullName, "docs", "features", "012-review-engine", "getting-started.md"));
        guide.ShouldContain("Review:ActivationEval:Enabled");
        guide.ShouldContain("no-bundle policy write");
        guide.ShouldContain("non-layer `check:` source accept");
        guide.ShouldContain("instance workflow overlay persist");
        guide.ShouldContain("A hand edit of the instance checks folder and a bundle policy pull request are not gated.");
        guide.ShouldContain("`MergeEvidence` stays the upstream-merge gate.");
    }

    [Test]
    public void C2183_A_stale_live_hash_does_not_admit()
    {
        const string clean = ReviewLayerCandidateEvals.NoRegression;
        ReviewActivationEval.Allows(true, clean, 0, 0, "zz", "bb", "aa", "bb").ShouldBeFalse();
        ReviewActivationEval.Allows(true, clean, 0, 0, "aa", "bb", "aa", "cc").ShouldBeFalse();
        ReviewActivationEval.Allows(true, clean, 0, 0, "", "bb", "", "bb").ShouldBeFalse();
    }

    [Test]
    public async Task C2183_Policy_eval_replaces_or_removes_the_stored_layer_at_its_original_precedence()
    {
        var stored = new ReviewPolicyLayer
        {
            Scope = "org", Key = "acme", Revision = 1,
            PolicyJson = """{ "crossCheckDedupeLines": 4, "costLayout": "table" }""",
        };
        var inputs = new ReviewActivationEvalContext
        {
            Policy = new ReviewActivationPolicyLayer("org", "acme", """{ "crossCheckDedupeLines": 2 }"""),
        };
        var instance = new ReviewPolicySettings { CostLayout = "compact" };
        var router = new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings()));
        var resolver = new ReviewPolicyResolver(Options.Create(instance), router, new PolicyStore(stored), activation: inputs);
        var context = new ReviewPolicyResolver.Context(ReviewHost.GitHub, "acme/widgets",
            RepoFileContent: "policy:\n  crossCheckDedupeLines: 9");
        var candidate = ReviewPolicyLayering.ToSettings((await resolver.ResolveAsync(context, CancellationToken.None)).Policy);
        (candidate.CrossCheckDedupeLines, candidate.CostLayout).ShouldBe((9, "compact"));

        inputs.Policy = new("org", "acme", null);
        var deletion = await resolver.ResolveAsync(context, CancellationToken.None);
        deletion.Layers.ShouldNotContain(layer => layer.Layer == "org");

        inputs.Policy = null;
        var live = ReviewPolicyLayering.ToSettings((await resolver.ResolveAsync(context, CancellationToken.None)).Policy);
        (live.CrossCheckDedupeLines, live.CostLayout).ShouldBe((9, "table"));
    }

    [Test]
    public async Task C2183_Check_eval_uses_the_proposed_pin_without_moving_the_live_pin()
    {
        var source = new ReviewSourceSettings { Name = "checks", Sha = "aaaaaaa", Repo = "acme/checks", Path = "checks" };
        var live = new ReviewSourcePinEvent { SourceName = source.Name, ConfigSha = source.Sha, ToSha = "bbbbbbb", Action = ReviewSourcePins.Accepted };
        var inputs = new ReviewActivationEvalContext { Pin = new(source.Name, source.Sha, "ccccccc") };
        var store = new ReviewActivationPinStore(new PinStore(live), inputs);
        var candidate = await ReviewSourcePins.EffectiveAsync(store, [source], CancellationToken.None);
        candidate[source.Name].ShouldBe("ccccccc");

        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.FileContents[("bbbbbbb", "checks/old.md")] =
            "---\nid: OLD\ntitle: Old check\nseverity: minor\n---\n# @reviewer: Check\nCheck the old behavior.\n";
        host.FileContents[("ccccccc", "checks/new.md")] =
            "---\nid: NEW\ntitle: New check\nseverity: minor\n---\n# @reviewer: Check\nCheck the new behavior.\n";
        var options = Options.Create(new ReviewSettings { Sources = [source], IncludeSeeds = false });
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        var router = new CodeHostRouter([host], Options.Create(hosts));
        var catalogue = new ReviewCheckCatalogue(options, NullLogger<ReviewCheckCatalogue>.Instance, router, store);
        var binding = router.Resolve(ReviewHost.GitHub, "acme/widgets", null, null, null);
        var proposedChecks = await catalogue.LoadAsync(binding, "", CancellationToken.None);
        proposedChecks.Checks.Select(check => check.Id).ShouldBe(["NEW"]);

        inputs.Pin = null;
        var actual = await ReviewSourcePins.EffectiveAsync(store, [source], CancellationToken.None);
        actual[source.Name].ShouldBe("bbbbbbb");
        var liveChecks = await catalogue.LoadAsync(binding, "", CancellationToken.None);
        liveChecks.Checks.Select(check => check.Id).ShouldBe(["OLD"]);
    }

    private sealed class UnusedScopes(ReviewSourcePinEvent parked) : IServiceScopeFactory
    {
        public int Reads { get; private set; }
        public IServiceScope CreateScope()
        {
            Reads++;
            throw new InvalidOperationException($"Disabled advance opened a store scope for hold {parked.Id}.");
        }
    }

    private sealed class PolicyStore(ReviewPolicyLayer layer) : IReviewPolicyStore
    {
        public Task<IReadOnlyList<ReviewPolicyLayer>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ReviewPolicyLayer>>([layer]);
        public Task<ReviewPolicyLayer?> FindAsync(string scope, string key, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewPolicyLayer?> WriteAsync(string scope, string key, string? policyJson, string actor, string? reason, DateTime now,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ReviewPolicyLayerRevision>> RevisionsAsync(string scope, string key, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class PinStore(ReviewSourcePinEvent pin) : IReviewSourcePinStore
    {
        public Task<IReadOnlyList<ReviewSourcePinEvent>> EventsForAsync(IReadOnlyCollection<string> sourceNames, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewSourcePinEvent>>(sourceNames.Contains(pin.SourceName) ? [pin] : []);
        public Task<IReadOnlyList<ReviewSourcePinEvent>> HistoryAsync(string sourceName, CancellationToken ct) => throw new NotSupportedException();
        public Task AddAsync(ReviewSourcePinEvent pinEvent, CancellationToken ct) => throw new NotSupportedException();
    }
}
