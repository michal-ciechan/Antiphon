using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewActivationEvalTests
{
    [Test]
    public void C2183_A_regression_does_not_admit()
    {
        ReviewActivationEval.Allows(enabled: true, decision: ReviewLayerCandidateEvals.Regressed, pending: 0, skipped: 0, liveHash: "aa", candidateHash: "bb", holdLiveHash: "aa", holdCandidateHash: "bb").ShouldBeFalse();

        const string clean = ReviewLayerCandidateEvals.NoRegression;
        ReviewActivationEval.Allows(true, clean, 1, 0, "aa", "bb", "aa", "bb").ShouldBeFalse();
        ReviewActivationEval.Allows(true, clean, 0, 1, "aa", "bb", "aa", "bb").ShouldBeFalse();
        ReviewActivationEval.Allows(true, clean, 0, 0, "aa", "bb", "aa", "bb").ShouldBeTrue();
        ReviewActivationEval.Allows(true, null, 0, 0, "aa", "bb", "aa", "bb").ShouldBeFalse();
    }

    [Test]
    public void C2183_The_switch_off_admits_without_an_eval()
    {
        ReviewActivationEval.Allows(false, ReviewLayerCandidateEvals.Regressed, 1, 1, "live", "candidate", "old", "other").ShouldBeTrue();

        var settings = new ReviewActivationEvalSettings();
        settings.Enabled.ShouldBeFalse();
        settings.Suite.ShouldBeNull();
        settings.Problems().ShouldBeEmpty();
        settings.Suite = "../golden";
        settings.Problems().ShouldContain(problem => problem.Contains("Review:ActivationEval:Suite", StringComparison.Ordinal));
        settings.Suite = "golden-v2";
        settings.Problems().ShouldBeEmpty();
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
        var source = new ReviewSourceSettings { Name = "checks", Sha = "aaaaaaa" };
        var live = new ReviewSourcePinEvent { SourceName = source.Name, ConfigSha = source.Sha, ToSha = "bbbbbbb", Action = ReviewSourcePins.Accepted };
        var inputs = new ReviewActivationEvalContext { Pin = new(source.Name, source.Sha, "ccccccc") };
        var store = new ReviewActivationPinStore(new PinStore(live), inputs);
        var candidate = await ReviewSourcePins.EffectiveAsync(store, [source], CancellationToken.None);
        candidate[source.Name].ShouldBe("ccccccc");

        inputs.Pin = null;
        var actual = await ReviewSourcePins.EffectiveAsync(store, [source], CancellationToken.None);
        actual[source.Name].ShouldBe("bbbbbbb");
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
