using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #156: multi-sample conservative aggregation for categorise. Off by default (one call, the chain's result unchanged);
/// a sampled question is asked again with its sample index, aggregated by max or majority (ties to the stricter answer), every
/// sample and the aggregate are recorded on its trace, a spread past the variance threshold escalates to the chain's next
/// entry, the sample index is part of the model-call cache key, and eval scores list the flips. A scripted model answers.
/// </summary>
[Category("Unit")]
public sealed class ReviewCategoriseSamplingTests
{
    private const string Chain = "decisions-default";
    private static readonly string[] Strict = ["infra", "migration"];

    [Test]
    public async Task Unsampled_questions_are_asked_once_and_the_result_is_unchanged()
    {
        var model = new ScriptedModel();
        var (chains, request) = Setup(model);
        var first = await chains.DecideAsync(Chain, request, CancellationToken.None);

        var sampled = await ReviewCategoriseSampling.SampleAsync(chains, Chain, request, first, new ReviewCategoriseSettings(), Strict, CancellationToken.None);

        sampled.Result.ShouldBeSameAs(first);
        sampled.Notes.ShouldBeEmpty();
        model.Requests.Count.ShouldBe(1);
        first.AnswerTraces.ShouldAllBe(t => t.Sampling == null);
    }

    [Test]
    public async Task Max_takes_the_highest_reversal_and_records_every_sample_and_the_flip()
    {
        var model = new ScriptedModel { Reversal = (_, sample) => sample == 1 ? "Hard" : "Moderate" };
        var settings = Sampled("reversal_after_months", new() { Samples = 3 });

        var (result, notes) = await RunAsync(model, settings);

        result.Answers["reversal_after_months"].Value.ShouldBe("Hard");
        ReviewCategorisation.Read(result.Answers, out _, settings)!.ReversalAfterMonths.ShouldBe(4);
        var sampling = result.AnswerTraces.Single(t => t.Question == "reversal_after_months").Sampling!;
        sampling.Samples.Select(s => s.Score).ShouldBe(new int?[] { 3, 4, 3 });
        sampling.Samples.Select(s => s.Sample).ShouldBe(new[] { 0, 1, 2 });
        sampling.Aggregate.ShouldBe("max");
        sampling.AggregateValue.ShouldBe("4");
        sampling.Flipped.ShouldBeTrue();
        sampling.HighVariance.ShouldBeFalse();
        notes.ShouldHaveSingleItem().ShouldContain("reversal_after_months samples flipped: 3, 4, 3 → 4 (max)");

        // The extra samples ask only the sampled question, each with its own sample index; other questions stay single.
        model.Requests.Skip(1).Select(r => (r.Sample, string.Join(",", r.Questions.Select(q => q.Name)))).ShouldBe(
            new[] { (1, "reversal_after_months"), (2, "reversal_after_months") });
        result.AnswerTraces.Where(t => t.Question != "reversal_after_months").ShouldAllBe(t => t.Sampling == null);
        result.Calls.Count.ShouldBe(3);
    }

    [Test]
    public async Task Majority_ties_go_to_the_stricter_answer_and_sample_providers_answer_the_extra_samples()
    {
        var model = new ScriptedModel { ContractYes = (provider, _) => provider == "strong" ? 0.8 : 0.3 };
        var settings = Sampled("external_contract", new() { SampleProviders = ["strong"], Aggregate = "majority" });

        var (result, _) = await RunAsync(model, settings);

        // One sample from the chain (cheap, p 0.3 = 2) and one from strong (p 0.8 = 4): a tie, so the stricter 4.
        model.Requests.Last().Sample.ShouldBe(1);
        model.Requests.Last().Questions.ShouldHaveSingleItem().Name.ShouldBe("external_contract");
        model.Providers.Last().ShouldBe("strong");
        var outcome = ReviewCategorisation.Read(result.Answers, out _, settings)!;
        outcome.ExternalContract.ShouldBe(4);
        outcome.Categories.ShouldContain("external-contract");
        var sampling = result.AnswerTraces.Single(t => t.Question == "external_contract").Sampling!;
        sampling.Samples.Select(s => s.Provider).ShouldBe(new string?[] { "cheap", "strong" });
        sampling.Samples.Select(s => s.Score).ShouldBe(new int?[] { 2, 4 });
    }

    [Test]
    public void A_change_kind_aggregate_prefers_a_human_required_category()
    {
        var question = ReviewCategorisation.Questions.Single(q => q.Name == "change_kind");
        List<(int, DecisionAnswer?)> Kinds(params string[] kinds) =>
            kinds.Select((k, i) => (i, (DecisionAnswer?)new DecisionAnswer("change_kind", DecisionQuestionKind.Choice, k, 0.9, null, false))).ToList();

        var max = ReviewCategoriseSampling.Aggregate(question, Kinds("feature", "feature", "infra"), new() { Samples = 3 }, null, Strict);
        max.Chosen!.Value.ShouldBe("infra");
        max.Sampling.Flipped.ShouldBeTrue();
        max.Sampling.Spread.ShouldBe(1);

        var majority = ReviewCategoriseSampling.Aggregate(question, Kinds("feature", "feature", "infra"), new() { Aggregate = "majority" }, null, Strict);
        majority.Chosen!.Value.ShouldBe("feature");

        var tie = ReviewCategoriseSampling.Aggregate(question, Kinds("feature", "infra"), new() { Aggregate = "majority" }, null, Strict);
        tie.Chosen!.Value.ShouldBe("infra");

        var agreed = ReviewCategoriseSampling.Aggregate(question, Kinds("bugfix", "bugfix"), new() { Samples = 2 }, null, Strict);
        agreed.Sampling.Flipped.ShouldBeFalse();
        agreed.Sampling.Spread.ShouldBe(0);
    }

    [Test]
    public async Task Samples_that_spread_past_the_threshold_escalate_to_the_next_chain_entry()
    {
        var model = new ScriptedModel { Reversal = (provider, sample) => provider == "strong" ? "Hard" : sample == 0 ? "Trivial" : "One-way door" };
        var settings = Sampled("reversal_after_months", new() { Samples = 2, VarianceThreshold = 1 });

        var (result, notes) = await RunAsync(model, settings);

        result.Answers["reversal_after_months"].Value.ShouldBe("Hard");
        result.Answers["reversal_after_months"].ServedBy!.Provider.ShouldBe("strong");
        var trace = result.AnswerTraces.Single(t => t.Question == "reversal_after_months");
        trace.Escalated.ShouldBeTrue();
        trace.Provider.ShouldBe("strong");
        var handOff = trace.Escalations.Last();
        (handOff.FromProvider, handOff.ToProvider).ShouldBe(("cheap", "strong"));
        handOff.Reason!.ShouldContain("spread 4 > 1");
        trace.Sampling!.HighVariance.ShouldBeTrue();
        trace.Sampling.AggregateValue.ShouldBe("5");
        notes.ShouldContain(n => n.Contains("escalated to strong"));
        model.Requests.Last().Sample.ShouldBe(0);
        model.Providers.Last().ShouldBe("strong");
        ReviewCategoriseSampling.Flips("categorise", result.AnswerTraces)
            .ShouldBe(new[] { "categorise reversal_after_months: 1, 5 → 5 (max), escalated to strong" });
    }

    [Test]
    public void The_sample_index_is_part_of_the_cache_key_and_the_first_sample_keeps_its_key()
    {
        var provider = new ReviewDecisionProvider { Dialect = JevDialects.LiteLlmSystemOne, BaseUrl = "https://llm.example/v1", Model = "jev" };
        var request = new DecisionRequest("state", [DecisionQuestion.Noul("external_contract", "?")]);
        string Key(DecisionRequest r) => ReviewModelCacheKey.Hash(ReviewModelCacheKey.Decision("1", "jev", provider, null, null, r));

        Key(request with { Sample = 0 }).ShouldBe(Key(request));
        Key(request with { Sample = 1 }).ShouldNotBe(Key(request));
        Key(request with { Sample = 2 }).ShouldNotBe(Key(request with { Sample = 1 }));
        ReviewModelCacheManifest.Build(ReviewModelCacheKey.Decision("1", "jev", provider, null, null, request with { Sample = 2 }))
            .ShouldContain(c => c.Name == "sample" && c.Label == "2");
    }

    [Test]
    public void Sampling_settings_merge_from_the_repo_policy_and_bad_values_are_refused()
    {
        var instance = Sampled("reversal_after_months", new() { Samples = 3, VarianceThreshold = 1 });
        var effective = ReviewCategorisation.ApplyRepoPolicy(instance, """{ "questions": { "reversal_after_months": { "aggregate": "majority" } } }""");
        var question = effective.Questions["reversal_after_months"];
        question.SampleCount.ShouldBe(3);
        question.AggregateOrDefault.ShouldBe("majority");
        question.VarianceThreshold.ShouldBe(1.0);

        foreach (var bad in new[] { """{ "samples": 20 }""", """{ "aggregate": "min" }""", """{ "varianceThreshold": -1 }""", """{ "samples": 0 }""" })
            Should.Throw<FormatException>(() => ReviewCategorisation.ApplyRepoPolicy(new(), $$"""{ "questions": { "reach": {{bad}} } }"""));

        Sampled("reach", new() { Samples = 10 }).SamplingProblems().ShouldHaveSingleItem().ShouldContain("Categorise:Questions:reach:Samples");
        new ReviewCategoriseSettings().SamplingProblems().ShouldBeEmpty();
    }

    [Test]
    public void Eval_scores_list_each_cases_flips_and_count_them()
    {
        var run = new ReviewEvalRunState(Guid.NewGuid(), ReviewRunStatus.Approved, [], [], [], 0m)
        {
            ScoreFlips = ["categorise reversal_after_months: 3, 4 → 4 (max)"],
        };
        var score = ReviewEvals.Score(new ReviewEvalCase { Name = "pv-resize" }, run);
        score.Flips!.ShouldBe(new[] { "categorise reversal_after_months: 3, 4 → 4 (max)" });
        ReviewEvals.Score(new ReviewEvalCase { Name = "quiet" }, run with { ScoreFlips = [] }).Flips.ShouldBeNull();
        ReviewEvals.Summarise("e1", "suite", [score, score]).Flips.ShouldBe(2);
    }

    // GitHub #156 follow-up (measured: flips sit at the gate's cut-off, and every sample went through confidence escalation).

    [Test]
    public async Task First_entry_sampling_takes_every_sample_from_the_first_entry_without_its_confidence_escalation()
    {
        var model = new ScriptedModel();
        var settings = Sampled("external_contract", new() { Samples = 3, SampleFirstEntry = true });
        var (chains, request) = Setup(model, cheapThreshold: 0.95);

        var first = await chains.DecideAsync(Chain, request, ReviewCategoriseSampling.FirstEntryQuestions(settings), CancellationToken.None);
        var (result, _) = await ReviewCategoriseSampling.SampleAsync(chains, Chain, request, first, settings, Strict, CancellationToken.None);

        // The other questions are below cheap's threshold and escalate as before; the sampled one stays on cheap for every sample.
        first.AnswerTraces.Single(t => t.Question == "reach").Provider.ShouldBe("strong");
        var trace = result.AnswerTraces.Single(t => t.Question == "external_contract");
        trace.Escalated.ShouldBeFalse();
        trace.Sampling!.FirstEntry.ShouldBe(true);
        trace.Sampling.Samples.Select(s => s.Provider).ShouldBe(new string?[] { "cheap", "cheap", "cheap" });
        model.Providers.ShouldBe(new[] { "cheap", "strong", "cheap", "cheap" });
        ReviewCategoriseSampling.FirstEntryQuestions(Sampled("external_contract", new() { SampleFirstEntry = true })).ShouldBeEmpty();
    }

    [Test]
    public async Task A_high_variance_answer_from_the_last_entry_says_so_and_can_route_to_a_person_or_a_named_chain()
    {
        // As measured: cheap escalates on confidence, so every sample is the fallback's and the spread has nowhere to go.
        var model = new ScriptedModel { Reversal = (provider, sample) => provider == "strong" ? sample == 0 ? "Moderate" : "Hard" : "Trivial" };
        async Task<ReviewSamplingResult> Run(string? route)
        {
            var (chains, request) = Setup(model, cheapThreshold: 0.95);
            var first = await chains.DecideAsync(Chain, request, CancellationToken.None);
            var settings = Sampled("reversal_after_months", new() { Samples = 2, VarianceThreshold = 0, VarianceRoute = route });
            return await ReviewCategoriseSampling.SampleAsync(chains, Chain, request, first, settings, Strict, CancellationToken.None);
        }

        var stands = await Run(null);
        stands.Result.Answers["reversal_after_months"].Value.ShouldBe("Hard");
        stands.Notes.ShouldContain(n => n.Contains("already came from the chain's last entry (strong)") && n.EndsWith("the aggregate stands"));
        stands.NeedsPerson.ShouldBeEmpty();
        ReviewCategoriseSampling.Flips("categorise", stands.Result.AnswerTraces).ShouldHaveSingleItem()
            .ShouldContain("3, 4 → 4 (max), the answer already came from the chain's last entry (strong)");

        var person = await Run("human");
        person.NeedsPerson.ShouldHaveSingleItem().ShouldContain("reversal_after_months samples disagree: spread 1 > 0");
        person.Result.AnswerTraces.Single(t => t.Question == "reversal_after_months").Sampling!.Route.ShouldBe("human");

        var chained = await Run("chain:decisions-strong");
        var trace = chained.Result.AnswerTraces.Single(t => t.Question == "reversal_after_months");
        chained.Result.Answers["reversal_after_months"].Value.ShouldBe("Moderate");
        trace.Escalations.Last().Reason!.ShouldContain("spread 1 > 0");
        trace.Sampling!.RouteOutcome.ShouldBe("escalated to strong (chain decisions-strong)");
        chained.Result.Calls.Last().Chain.ShouldBe("decisions-strong");
    }

    [Test]
    public async Task An_answer_within_the_cutoff_margin_records_its_margin_and_needs_a_person()
    {
        var model = new ScriptedModel { ContractYes = (_, _) => 0.6 };
        var (chains, request) = Setup(model);
        var first = await chains.DecideAsync(Chain, request, CancellationToken.None);

        // No margin configured: the distance is recorded and nothing is routed.
        var plain = await ReviewCategoriseCutoff.ApplyAsync(chains, Chain, request, first, new ReviewCategoriseSettings(), new ReviewPolicySettings(), CancellationToken.None);
        var recorded = plain.Result.AnswerTraces.Single(t => t.Question == "external_contract").Margin!;
        (recorded.Gate, recorded.Probability, recorded.Cutoff, recorded.Distance, recorded.Uncertain)
            .ShouldBe(("HumanRequiredExternalContractAtLeast 4", 0.6, 0.625, -0.025, false));
        plain.NeedsPerson.ShouldBeEmpty();
        plain.Result.AnswerTraces.Single(t => t.Question == "persistent_data").Margin.ShouldBeNull();

        var settings = Sampled("external_contract", new() { CutoffMargin = 0.05 });
        var gated = await ReviewCategoriseCutoff.ApplyAsync(chains, Chain, request, first, settings, new ReviewPolicySettings(), CancellationToken.None);
        var margin = gated.Result.AnswerTraces.Single(t => t.Question == "external_contract").Margin!;
        margin.Uncertain.ShouldBeTrue();
        margin.Route.ShouldBe("human");
        gated.NeedsPerson.ShouldHaveSingleItem().ShouldBe(
            "uncertain categorise answer: external_contract p 0.6 vs cut-off 0.625 (HumanRequiredExternalContractAtLeast 4) is within 0.05 of the cut-off (CutoffMargin)");
        gated.Result.Answers["external_contract"].ShouldBeSameAs(first.Answers["external_contract"]);
        model.Requests.Count.ShouldBe(1);
        ReviewCategoriseCutoff.Checks(settings).ShouldBeTrue();
        ReviewCategoriseCutoff.Checks(new ReviewCategoriseSettings()).ShouldBeFalse();
    }

    [Test]
    public async Task An_uncertain_answer_routed_to_a_stronger_chain_uses_its_answer_and_still_uncertain_goes_to_a_person()
    {
        async Task<ReviewCutoffResult> Run(double strongYes)
        {
            var model = new ScriptedModel { ContractYes = (provider, _) => provider == "strong" ? strongYes : 0.6 };
            var (chains, request) = Setup(model);
            var first = await chains.DecideAsync(Chain, request, CancellationToken.None);
            var settings = Sampled("external_contract", new() { CutoffMargin = 0.05, UncertainRoute = "chain:decisions-strong" });
            return await ReviewCategoriseCutoff.ApplyAsync(chains, Chain, request, first, settings, new ReviewPolicySettings(), CancellationToken.None);
        }

        var settled = await Run(0.9);
        settled.Result.Answers["external_contract"].ServedBy!.Provider.ShouldBe("strong");
        var trace = settled.Result.AnswerTraces.Single(t => t.Question == "external_contract");
        trace.Escalations.Last().Reason.ShouldBe("near the gate's cut-off: p 0.6 vs cut-off 0.625 (HumanRequiredExternalContractAtLeast 4)");
        (trace.Margin!.Uncertain, trace.Margin.Distance, trace.Margin.Route).ShouldBe((false, 0.275, "chain:decisions-strong"));
        settled.NeedsPerson.ShouldBeEmpty();

        var still = await Run(0.64);
        still.NeedsPerson.ShouldHaveSingleItem().ShouldContain("and still after strong (chain decisions-strong): p 0.64 vs cut-off 0.625");
        still.Result.AnswerTraces.Single(t => t.Question == "external_contract").Margin!.Outcome!.ShouldEndWith("a person decides");
    }

    [Test]
    public void Score_and_choice_margins_read_the_gated_mass_and_the_settings_are_validated()
    {
        var policy = new ReviewPolicySettings();
        var reversal = ReviewCategorisation.Questions.Single(q => q.Name == "reversal_after_months");
        var split = new DecisionAnswer(reversal.Name, reversal.Kind, "Moderate", 0.5,
            new Dictionary<string, double> { ["Moderate"] = 0.5, ["Hard"] = 0.45, ["One-way door"] = 0.05 }, false);
        var margin = ReviewCategoriseCutoff.MarginOf(reversal, split, null, policy, 0.05)!;
        (margin.Gate, margin.Probability, margin.Distance, margin.Uncertain).ShouldBe(("HumanRequiredReversalAtLeast 4", 0.5, 0.0, true));

        var kind = ReviewCategorisation.Questions.Single(q => q.Name == "change_kind");
        var feature = new DecisionAnswer(kind.Name, kind.Kind, "feature", 0.55, new Dictionary<string, double> { ["feature"] = 0.55, ["infra"] = 0.45 }, false);
        var choice = ReviewCategoriseCutoff.MarginOf(kind, feature, null, policy, null)!;
        (choice.Gate, choice.Probability, choice.Distance, choice.Uncertain).ShouldBe(("HumanRequiredCategories infra", 0.45, -0.05, false));
        ReviewCategoriseCutoff.MarginOf(kind, feature with { Probabilities = null }, null, policy, 0.05).ShouldBeNull();

        var merged = ReviewCategorisation.ApplyRepoPolicy(new(),
            """{ "questions": { "external_contract": { "cutoffMargin": 0.05, "uncertainRoute": "chain:strong", "varianceRoute": "human", "sampleFirstEntry": true } } }""");
        var question = merged.Questions["external_contract"];
        (question.CutoffMargin, question.UncertainRouteOrDefault, question.VarianceRouteOrDefault, question.SampleFirstEntry)
            .ShouldBe(((double?)0.05, "chain:strong", "human", (bool?)true));
        new ReviewCategoriseQuestionSettings().UncertainRouteOrDefault.ShouldBe("human");
        new ReviewCategoriseQuestionSettings().VarianceRouteOrDefault.ShouldBe("next-entry");

        foreach (var bad in new[] { """{ "cutoffMargin": 0.7 }""", """{ "varianceRoute": "elsewhere" }""", """{ "uncertainRoute": "chain:" }""" })
            Should.Throw<FormatException>(() => ReviewCategorisation.ApplyRepoPolicy(new(), $$"""{ "questions": { "reach": {{bad}} } }"""));
        merged.RouteChainProblems(["decisions-default"]).ShouldHaveSingleItem().ShouldContain("UncertainRoute names chain 'strong'");
        merged.RouteChainProblems(["strong"]).ShouldBeEmpty();
    }

    [Test]
    public void The_needs_a_person_reasons_round_trip_on_the_categorise_output_and_stay_absent_by_default()
    {
        var outcome = new CategorisationOutcome("feature", 1, 3, 1, 1, 3, 1, ["feature"]);
        System.Text.Json.JsonSerializer.Serialize(outcome, Antiphon.Server.Application.Review.Execution.ReviewWalk.Json).ShouldNotContain("needsPerson");

        var json = System.Text.Json.JsonSerializer.Serialize(outcome with { NeedsPerson = ["uncertain categorise answer: external_contract"] },
            Antiphon.Server.Application.Review.Execution.ReviewWalk.Json);
        System.Text.Json.JsonSerializer.Deserialize<CategorisationOutcome>(json, Antiphon.Server.Application.Review.Execution.ReviewWalk.Json)!
            .NeedsPerson.ShouldBe(new[] { "uncertain categorise answer: external_contract" });
    }

    private static ReviewCategoriseSettings Sampled(string question, ReviewCategoriseQuestionSettings policy) =>
        new() { Questions = { [question] = policy } };

    private static async Task<ReviewSamplingResult> RunAsync(ScriptedModel model, ReviewCategoriseSettings settings)
    {
        var (chains, request) = Setup(model);
        var first = await chains.DecideAsync(Chain, request, CancellationToken.None);
        return await ReviewCategoriseSampling.SampleAsync(chains, Chain, request, first, settings, Strict, CancellationToken.None);
    }

    private static (DecisionChain Chains, DecisionRequest Request) Setup(ScriptedModel model, double cheapThreshold = 0)
    {
        var settings = new ReviewDecisionSettings
        {
            Providers =
            {
                ["cheap"] = new ReviewDecisionProvider { Dialect = "scripted", Model = "cheap-1", ConfidenceThreshold = cheapThreshold },
                ["strong"] = new ReviewDecisionProvider { Dialect = "scripted", Model = "strong-1" },
            },
            Chains =
            {
                [Chain] = [new() { Provider = "cheap" }, new() { Provider = "strong" }],
                ["decisions-strong"] = [new() { Provider = "strong" }],
            },
        };
        var chains = new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
        return (chains, new DecisionRequest("state", ReviewCategorisation.Questions));
    }

    /// <summary>Answers every categorise question confidently; reversal and the contract probability follow the script.</summary>
    private sealed class ScriptedModel : IDecisionModel
    {
        public Func<string, int, string> Reversal { get; init; } = (_, _) => "Moderate";
        public Func<string, int, double> ContractYes { get; init; } = (_, _) => 0.1;
        public List<DecisionRequest> Requests { get; } = [];
        public List<string> Providers { get; } = [];

        public bool Serves(string dialect) => dialect == "scripted";

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Requests.Add(request);
            Providers.Add(options.ProviderId);
            var answers = request.Questions.ToDictionary(q => q.Name, q => q.Name switch
            {
                "change_kind" => new DecisionAnswer(q.Name, q.Kind, "bugfix", 0.9, null, false),
                "external_contract" => Noul(q.Name, ContractYes(options.ProviderId, request.Sample)),
                "persistent_data" => Noul(q.Name, 0.1),
                "reversal_after_months" => new DecisionAnswer(q.Name, q.Kind, Reversal(options.ProviderId, request.Sample), 0.9, null, false),
                _ => new DecisionAnswer(q.Name, q.Kind, q.Options[1].Value, 0.9, null, false),
            });
            return Task.FromResult(new DecisionResult(answers, new DecisionUsage(10, 2), 0.001m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.Model ?? "m")));
        }

        private static DecisionAnswer Noul(string name, double yes) =>
            new(name, DecisionQuestionKind.Noul, yes >= 0.5 ? "yes" : "no", 0.9, new Dictionary<string, double> { ["yes"] = yes, ["no"] = 1 - yes }, false);
    }
}
