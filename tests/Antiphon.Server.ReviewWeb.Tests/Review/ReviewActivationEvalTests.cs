using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Integration")]
public sealed class ReviewActivationEvalTests
{
    private const string CaseYaml = """
        host: Local
        repo: acme/widgets
        baseSha: aaaaaaaa
        headSha: bbbbbbbb
        expect:
          maxPosted: 0
        """;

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
    public Task C2183_An_empty_comparison_rejects_the_stored_draft(CancellationToken ct) =>
        AssertIncompleteComparisonAsync([("removed", null)], currentCase: null, comparedCases: [], ct);

    [Test]
    public Task C2183_Fewer_comparison_rows_than_runs_reject_the_stored_draft(CancellationToken ct) =>
        AssertIncompleteComparisonAsync([("retained", null), ("removed", null)], currentCase: "retained", comparedCases: ["retained"], ct);

    [Test]
    public Task C2183_An_unreadable_snapshot_dropped_from_both_evals_rejects_the_stored_draft(CancellationToken ct) =>
        AssertIncompleteComparisonAsync([("retained", CaseYaml), ("removed", "host: [")], currentCase: null,
            comparedCases: ["retained"], ct);

    private static async Task AssertIncompleteComparisonAsync(
        (string Name, string? Snapshot)[] runs, string? currentCase, string[] comparedCases, CancellationToken ct)
    {
        const string suite = "golden";
        const string key = "acme";
        const string proposedPolicy = """{ "crossCheckDedupeLines": 2 }""";
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var root = Directory.CreateTempSubdirectory("activation-eval-");
        try
        {
            var cases = root.CreateSubdirectory(suite);
            if (currentCase is not null)
                await File.WriteAllTextAsync(Path.Combine(cases.FullName, currentCase + ".yaml"), CaseYaml, ct);

            var review = Options.Create(new ReviewSettings { EvalSuitesPath = root.FullName });
            var dbOptions = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
            var services = new ServiceCollection();
            services.AddScoped(_ => new AppDbContext(dbOptions));
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
            services.AddScoped<IReviewActivationEvalStore, ReviewActivationEvalStore>();
            services.AddScoped<IReviewEvalStore, ReviewEvalStore>();
            services.AddScoped<IReviewPolicyStore, ReviewPolicyStore>();
            services.AddScoped<ReviewSystemViewer>();
            var workflows = new ReviewWorkflowService(Options.Create(new ReviewDecisionSettings()), Options.Create(new ReviewCompletionSettings()),
                Options.Create(new ReviewPolicySettings()), review, NullLogger<ReviewWorkflowService>.Instance);
            services.AddScoped(sp =>
            {
                var db = sp.GetRequiredService<AppDbContext>();
                var store = new ReviewStore(db);
                return new ReviewEvalService(new ReviewEvalScoreStore(db), null!, workflows,
                    sp.GetRequiredService<ReviewSystemViewer>().Viewer!, new ReviewReadScope(store, review, null!), store, review,
                    evalStore: sp.GetRequiredService<IReviewEvalStore>());
            });
            await using var provider = services.BuildServiceProvider();
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var gate = new ReviewActivationEvalGate(scopes, Options.Create(new ReviewActivationEvalSettings { Enabled = true }), review,
                TimeProvider.System, new ReviewExecutorSignal(), NullLogger<ReviewActivationEvalGate>.Instance);
            var hold = (await gate.HoldPolicyAsync("org", key, proposedPolicy, null, "tester", ct)).ShouldNotBeNull();

            string? originalDraft;
            await using (var seed = ReviewSystemViewer.CreateScope(scopes, "tester"))
            {
                var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
                var pending = await db.ReviewSourcePinEvents.SingleAsync(row => row.Id == hold.Id, ct);
                originalDraft = pending.Draft.ShouldNotBeNull();
                // Resume a running comparison with already-finished dry runs on matching revisions.
                pending.Note = "The activation comparison is running.";
                foreach (var evalId in new[] { hold.BaselineEvalId, hold.CandidateEvalId })
                foreach (var (name, snapshot) in runs)
                    db.ReviewRuns.Add(new ReviewRun
                    {
                        Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = "acme/widgets", BaseSha = "aaaaaaaa", HeadSha = "bbbbbbbb" },
                        DryRun = true, Stage = ReviewStage.Done, Status = ReviewRunStatus.Approved,
                        EvalId = evalId, EvalSuite = suite, EvalCase = name, EvalRepeat = 1,
                        EvalCaseSnapshot = snapshot, EvalCaseHash = ReviewEvals.CaseHash(snapshot ?? CaseYaml),
                    });
                await db.SaveChangesAsync(ct);

                var scorer = seed.ServiceProvider.GetRequiredService<ReviewEvalService>();
                var result = await scorer.LayerCandidateAsync(hold.CandidateEvalId, hold.BaselineEvalId, "Activation eval", ct);
                result.Cases.Select(row => row.Case).ShouldBe(comparedCases);
                result.Cases.ShouldAllBe(row => row.BaselineState == "scored" && row.CandidateState == "scored");
            }

            await gate.AdvanceAsync(ct);

            await using var verify = provider.CreateAsyncScope();
            var persisted = await verify.ServiceProvider.GetRequiredService<AppDbContext>().ReviewSourcePinEvents.SingleAsync(row => row.Id == hold.Id, ct);
            var live = await verify.ServiceProvider.GetRequiredService<IReviewPolicyStore>().FindAsync("org", key, ct);
            (persisted.Action, persisted.Note, live?.PolicyJson).ShouldBe(
                (ReviewSourcePins.Rejected, "The activation comparison did not score every suite case.", (string?)null));
            persisted.Draft.ShouldBe(originalDraft);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// GitHub #387: a held policy change of the classifier's option wording is applied when the reply cases read as before, and refused when it
    /// makes one worse. The baseline runs with the live policy, the candidate with the held one; no review run and no code host is involved.
    /// </summary>
    [Test]
    [Arguments("the change is in a commit already", true)]
    [Arguments("the author agrees", false)]
    public async Task GH387_An_option_wording_is_activated_only_when_no_reply_case_reads_worse(string wording, bool admitted, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var root = Directory.CreateTempSubdirectory("activation-reply-eval-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.CreateSubdirectory("golden").FullName, "promise.yaml"), """
                repo: acme/widgets
                replyIntent:
                  finding: { title: Released before the save }
                  replies: [{ author: dana, body: "Sure, that will be in the next push.", outcomeIn: [will_fix] }]
                """, ct);
            var review = Options.Create(new ReviewSettings { EvalSuitesPath = root.FullName });
            var decisions = Options.Create(new ReviewDecisionSettings
            {
                Providers = new() { ["fake"] = new() { Dialect = "fake", Model = "m" } },
                Chains = new() { ["decisions-default"] = [new() { Provider = "fake" }] },
            });
            var policy = Options.Create(new ReviewPolicySettings());
            var model = new ScriptedDecisions
            {
                Answering = (_, q) => q.Kind != DecisionQuestionKind.Choice ? null : new DecisionAnswer(q.Name, q.Kind,
                    q.Options.Any(o => o.Description == "the author agrees") ? "fixed" : "will_fix", 0.9, null, false),
            };
            var dbOptions = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
            var services = new ServiceCollection();
            services.AddScoped(_ => new AppDbContext(dbOptions));
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
            services.AddScoped<IReviewActivationEvalStore, ReviewActivationEvalStore>();
            services.AddScoped<IReviewEvalStore, ReviewEvalStore>();
            services.AddScoped<IReviewReplyIntentEvalStore, ReviewReplyIntentEvalStore>();
            services.AddScoped<IReviewPolicyStore, ReviewPolicyStore>();
            services.AddScoped<ReviewActivationEvalContext>();
            services.AddScoped<ReviewSystemViewer>();
            var workflows = new ReviewWorkflowService(decisions, Options.Create(new ReviewCompletionSettings()), policy, review, NullLogger<ReviewWorkflowService>.Instance);
            services.AddSingleton(workflows);
            services.AddScoped(sp =>
            {
                var db = sp.GetRequiredService<AppDbContext>();
                var store = new ReviewStore(db);
                var inputs = sp.GetRequiredService<ReviewActivationEvalContext>();
                return new ReviewEvalService(new ReviewEvalScoreStore(db), null!, workflows,
                    sp.GetRequiredService<ReviewSystemViewer>().Viewer!, new ReviewReadScope(store, review, null!), store, review,
                    evalStore: sp.GetRequiredService<IReviewEvalStore>(), decisionSettings: decisions, policy: policy,
                    replyStore: sp.GetRequiredService<IReviewReplyIntentEvalStore>(), activationInputs: inputs,
                    policyResolver: new ReviewPolicyResolver(policy, new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())),
                        sp.GetRequiredService<IReviewPolicyStore>(), activation: inputs));
            });
            await using var provider = services.BuildServiceProvider();
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var gate = new ReviewActivationEvalGate(scopes, Options.Create(new ReviewActivationEvalSettings { Enabled = true }), review,
                TimeProvider.System, new ReviewExecutorSignal(), NullLogger<ReviewActivationEvalGate>.Instance);
            var held = $$"""{ "replyIntent": { "options": { "fixed": "{{wording}}" } } }""";
            var hold = (await gate.HoldPolicyAsync("org", "acme", held, null, "tester", ct)).ShouldNotBeNull();

            await gate.AdvanceAsync(ct);
            await gate.AdvanceAsync(ct);
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.ReviewSourcePinEvents.SingleAsync(row => row.Id == hold.Id, ct)).Action.ShouldBe("Pending", "the reply cases have not run yet");
                var runner = new ReviewReplyIntentEvalRunner(scope.ServiceProvider.GetRequiredService<IReviewReplyIntentEvalStore>(),
                    new ReviewWorkflowExecutorStore(db), new DecisionChain([model], decisions, TimeProvider.System, NullLogger<DecisionChain>.Instance),
                    TimeProvider.System, NullLogger<ReviewReplyIntentEvalRunner>.Instance);
                while (await runner.RunNextAsync(ct)) { }
            }

            model.Requests.Select(r => r.Questions[0].Options.Any(o => o.Description == wording)).ShouldBe([false, true], ignoreOrder: true);
            await gate.AdvanceAsync(ct);

            await using var verify = provider.CreateAsyncScope();
            var persisted = await verify.ServiceProvider.GetRequiredService<AppDbContext>().ReviewSourcePinEvents.SingleAsync(row => row.Id == hold.Id, ct);
            var live = await verify.ServiceProvider.GetRequiredService<IReviewPolicyStore>().FindAsync("org", "acme", ct);
            persisted.Action.ShouldBe(admitted ? ReviewSourcePins.Accepted : ReviewSourcePins.Rejected, persisted.Note);
            (live?.PolicyJson is not null).ShouldBe(admitted);
        }
        finally
        {
            root.Delete(recursive: true);
        }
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
