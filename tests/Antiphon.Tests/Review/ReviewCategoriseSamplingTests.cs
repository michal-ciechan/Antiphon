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

    private static ReviewCategoriseSettings Sampled(string question, ReviewCategoriseQuestionSettings policy) =>
        new() { Questions = { [question] = policy } };

    private static async Task<ReviewSamplingResult> RunAsync(ScriptedModel model, ReviewCategoriseSettings settings)
    {
        var (chains, request) = Setup(model);
        var first = await chains.DecideAsync(Chain, request, CancellationToken.None);
        return await ReviewCategoriseSampling.SampleAsync(chains, Chain, request, first, settings, Strict, CancellationToken.None);
    }

    private static (DecisionChain Chains, DecisionRequest Request) Setup(ScriptedModel model)
    {
        var settings = new ReviewDecisionSettings
        {
            Providers =
            {
                ["cheap"] = new ReviewDecisionProvider { Dialect = "scripted", Model = "cheap-1" },
                ["strong"] = new ReviewDecisionProvider { Dialect = "scripted", Model = "strong-1" },
            },
            Chains = { [Chain] = [new() { Provider = "cheap" }, new() { Provider = "strong" }] },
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
