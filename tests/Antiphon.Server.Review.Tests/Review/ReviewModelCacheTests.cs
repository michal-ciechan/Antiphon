using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #118: the content-addressed model-call cache. The key builder (each answer-changing input changes the key,
/// run identity and credentials never do), mode gating (off reads and writes nothing), the use, refresh and bypass
/// directives, failed, refused and rejected answers never stored, epoch and schema invalidation, TTL, the size caps, and
/// what an execution records (hit, miss, bypassed, saved cost). The store is in memory; no model is called.
/// </summary>
[Category("Unit")]
public class ReviewModelCacheTests
{
    private static readonly DecisionRequest Ask = new("diff: +1 -1",
        [DecisionQuestion.Noul("external_contract", "Does it change a public contract?"),
         new DecisionQuestion("reach", DecisionQuestionKind.Score, "How far does it reach?", [new("Few", "a few callers"), new("Many")])]);

    private static ReviewDecisionProvider Jev() => new()
    {
        Dialect = JevDialects.LiteLlmSystemOne,
        BaseUrl = "https://llm.example/v1",
        Model = "jev-latest",
        ApiKeyConfigKey = "Review:Secrets:JevApiKey",
        ApiKey = "sk-secret-never-hashed",
        ConfidenceThreshold = 0.7,
        TimeoutSeconds = 30,
    };

    private static string DecisionKey(ReviewDecisionProvider? provider = null, DecisionRequest? request = null, string epoch = "1",
        string id = "jev", string? model = null, string? cliVersion = null) =>
        ReviewModelCacheKey.Hash(ReviewModelCacheKey.Decision(epoch, id, provider ?? Jev(), model, cliVersion, request ?? Ask));

    [Test]
    public void A_decision_key_changes_with_every_answer_changing_input_and_never_holds_the_api_key()
    {
        var baseline = DecisionKey();
        DecisionKey().ShouldBe(baseline, "the key is deterministic");

        var changed = new Dictionary<string, string>
        {
            ["provider id"] = DecisionKey(id: "jev-2"),
            ["dialect"] = DecisionKey(With(Jev(), p => p.Dialect = JevDialects.TypeSafeNative)),
            ["endpoint"] = DecisionKey(With(Jev(), p => p.BaseUrl = "https://other.example/v1")),
            ["configured model"] = DecisionKey(With(Jev(), p => p.Model = "jev-pinned-7")),
            ["requested model"] = DecisionKey(model: "jev-pinned-8"),
            ["epoch"] = DecisionKey(epoch: "2"),
            ["state"] = DecisionKey(request: Ask with { State = "diff: +2 -1" }),
            ["question name"] = DecisionKey(request: Ask with { Questions = [DecisionQuestion.Noul("persistent_data", "Does it change a public contract?"), Ask.Questions[1]] }),
            ["question instructions"] = DecisionKey(request: Ask with { Questions = [DecisionQuestion.Noul("external_contract", "Is it public?"), Ask.Questions[1]] }),
            ["question option"] = DecisionKey(request: Ask with { Questions = [Ask.Questions[0], Ask.Questions[1] with { Options = [new("Few"), new("Many")] }] }),
            ["question order"] = DecisionKey(request: Ask with { Questions = [Ask.Questions[1], Ask.Questions[0]] }),
            // GitHub #388 follow-up: an HTTP provider's reasoning effort changes the answer.
            ["reasoning effort"] = DecisionKey(With(Jev(), p => p.ReasoningEffort = "low")),
        };
        foreach (var (input, key) in changed)
            key.ShouldNotBe(baseline, $"{input} must change the key");
        changed.Values.Distinct().Count().ShouldBe(changed.Count);

        // Timeouts, thresholds, prices, retry policy and the key's value do not change the answer.
        DecisionKey(With(Jev(), p =>
        {
            p.TimeoutSeconds = 99;
            p.ConfidenceThreshold = 0.2;
            p.InputPricePerMillionUsd = 9m;
            p.ProxyManagedRetry = true;
            p.ApiKey = "sk-another-secret";
            p.ReasoningEffort = " ";
        })).ShouldBe(baseline);
        DecisionKey(With(Jev(), p => p.ReasoningEffort = "LOW")).ShouldBe(DecisionKey(With(Jev(), p => p.ReasoningEffort = "low")), "sent lower-cased");
        ReviewModelCacheKey.Canonical(ReviewModelCacheKey.Decision("1", "chat",
                new ReviewDecisionProvider { Dialect = ReviewCompletionDialects.OpenAiChat, Model = "m", UseTokenLogprobs = true }, null, null, Ask))
            .ShouldContain("\"logprobs\":\"per-answer\"", Case.Sensitive, "GitHub #388 follow-up: answers capped the old way are not served again");
        var material = ReviewModelCacheKey.Canonical(ReviewModelCacheKey.Decision("1", "jev", Jev(), null, null, Ask));
        material.ShouldNotContain("sk-secret");
        material.ShouldContain($"\"schema\":{ReviewModelCacheKey.SchemaVersion}");
    }

    [Test]
    public void A_cli_decision_key_holds_the_profile_and_the_cli_version()
    {
        static ReviewDecisionProvider Cli() => new() { Dialect = ReviewDecisionSettings.ClaudeCliDialect, Model = "haiku" };
        var baseline = DecisionKey(Cli(), cliVersion: "2.1.0");
        DecisionKey(Cli(), cliVersion: "2.1.1").ShouldNotBe(baseline, "a CLI upgrade changes the key");
        DecisionKey(With(Cli(), p => p.CliProfile = "codex"), cliVersion: "2.1.0").ShouldNotBe(baseline, "the profile changes the key");
        DecisionKey(With(Cli(), p => p.PriceMultiplier = 3), cliVersion: "2.1.0").ShouldBe(baseline, "a price is not an input");
        var material = ReviewModelCacheKey.Canonical(ReviewModelCacheKey.Decision("1", "cli", Cli(), null, "2.1.0", Ask));
        material.ShouldContain("\"settingSources\":\"\"");
        material.ShouldContain("\"tools\":[]");
    }

    [Test]
    public void A_completion_key_changes_with_its_request_and_sampling_but_not_its_timeout_or_key()
    {
        static ReviewCompletionProvider Provider() => new()
        {
            Dialect = ReviewCompletionDialects.AnthropicMessages, Model = "claude-haiku-5-5", MaxOutputTokens = 4000, ApiKey = "sk-ant-secret",
        };
        var request = new CompletionRequest("Verify each finding.", [new CompletionInput("finding", "F1 body", "F1")], "decision-response/1.0");
        string Key(ReviewCompletionProvider p, CompletionRequest r) =>
            ReviewModelCacheKey.Hash(ReviewModelCacheKey.Completion("1", "anthropic", p, null, null, r));
        var baseline = Key(Provider(), request);

        Key(With(Provider(), p => p.MaxOutputTokens = 8000), request).ShouldNotBe(baseline, "max tokens");
        Key(With(Provider(), p => p.Effort = "high"), request).ShouldNotBe(baseline, "effort");
        Key(With(Provider(), p => p.ReasoningEffort = "low"), request).ShouldNotBe(baseline, "reasoning effort");
        Key(With(Provider(), p => p.ReasoningEffort = " "), request).ShouldBe(baseline, "no reasoning effort keeps the key it always had");
        Key(With(Provider(), p => p.ApiVersion = "2027-01-01"), request).ShouldNotBe(baseline, "api version");
        Key(Provider(), request with { Instructions = "Verify." }).ShouldNotBe(baseline, "instructions");
        Key(Provider(), request with { Inputs = [new CompletionInput("finding", "F1 changed", "F1")] }).ShouldNotBe(baseline, "input body");
        Key(Provider(), request with { Expect = "text" }).ShouldNotBe(baseline, "expected answer");
        Key(With(Provider(), p => { p.TimeoutSeconds = 5; p.ApiKey = "sk-other"; p.OutputPricePerMillionUsd = 4m; }), request).ShouldBe(baseline);
        ReviewModelCacheKey.Canonical(ReviewModelCacheKey.Completion("1", "anthropic", Provider(), null, null, request)).ShouldNotContain("sk-ant");
    }

    [Test]
    public void A_reviewer_key_holds_the_pack_commit_and_agent_but_not_the_run_identity()
    {
        var settings = new ReviewAgentSettings { Transport = ReviewAgentTransports.Cli };
        var request = Reviewer();
        var cli = new ReviewerAgent(new ReviewerCliAgent("claude-code", "2.1.0", "sonnet"), HasCheckout: true);
        string Key(ReviewAgentRequest r, ReviewerAgent? agent = null, ReviewAgentSettings? s = null) =>
            ReviewModelCacheKey.Hash(ReviewModelCacheKey.Reviewer("1", s ?? settings, r, agent ?? cli));
        var baseline = Key(request);

        Key(request with { RunId = Guid.NewGuid(), Iteration = 4, Round = 3, Attempt = 2, Handle = "cli:abc", NodeExecutionId = Guid.NewGuid() })
            .ShouldBe(baseline, "the same reviewer input in another run is the same call");

        var changed = new Dictionary<string, string>
        {
            ["pack"] = Key(request with { Pack = request.Pack + "\nmore", PackHash = "f00d" }),
            ["commit"] = Key(request with { HeadSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }),
            ["checks"] = Key(request with { AssignedChecks = ["SEED-0001", "SEED-0009"] }),
            ["group"] = Key(request with { GroupKey = "security" }),
            ["repo"] = Key(request with { Repo = "acme/gadgets" }),
            ["cli version"] = Key(request, cli with { Cli = cli.Cli! with { Version = "2.2.0" } }),
            ["cli profile"] = Key(request, cli with { Cli = cli.Cli! with { Profile = "codex" } }),
            ["model"] = Key(request, cli with { Cli = cli.Cli! with { Model = "opus" } }),
            ["checkout"] = Key(request, cli with { HasCheckout = false }),
            ["transport"] = Key(request, new ReviewerAgent(null, true), new ReviewAgentSettings()),
        };
        foreach (var (input, key) in changed)
            key.ShouldNotBe(baseline, $"{input} must change the key");
        changed.Values.Distinct().Count().ShouldBe(changed.Count);
    }

    [Test]
    public async Task Off_mode_reads_and_writes_nothing_and_records_nothing()
    {
        var harness = new Harness(ReviewModelCacheModes.Off);
        var context = new ReviewModelCacheContext(Guid.NewGuid(), dryRun: true, null);
        using (ReviewModelCacheScope.Enter(context))
        {
            await harness.DecideAsync();
            await harness.DecideAsync();
        }

        await harness.Cache.CommitAsync(context, CancellationToken.None);
        harness.Decisions.Calls.ShouldBe(2);
        harness.Store.Operations.ShouldBe(0);
        context.Summary().ShouldBeNull();
    }

    [Test]
    public async Task Eval_mode_covers_dry_runs_only_and_always_covers_live_runs_and_no_step_is_never_cached()
    {
        var eval = new Harness(ReviewModelCacheModes.Eval);
        var live = await eval.TwoStepsAsync(dryRun: false);
        live.Second.ShouldBeNull();
        eval.Store.Operations.ShouldBe(0);
        var dry = await eval.TwoStepsAsync(dryRun: true);
        dry.Second!.Status.ShouldBe(ReviewModelCacheOutcome.Hit);

        var always = new Harness(ReviewModelCacheModes.Always);
        (await always.TwoStepsAsync(dryRun: false)).Second!.Status.ShouldBe(ReviewModelCacheOutcome.Hit);
        await always.DecideAsync(); // outside a node step: straight through
        always.Decisions.Calls.ShouldBe(2);
    }

    [Test]
    public async Task Use_serves_a_hit_at_no_cost_and_reports_what_it_saved()
    {
        var harness = new Harness(ReviewModelCacheModes.Always);
        var (first, second) = await harness.TwoStepsAsync(dryRun: false);

        first!.Status.ShouldBe(ReviewModelCacheOutcome.Miss);
        first.SavedUsd.ShouldBe(0m);
        second!.Status.ShouldBe(ReviewModelCacheOutcome.Hit);
        second.Key.ShouldBe(first.Key);
        second.SavedUsd.ShouldBe(ScriptedModel.Cost);
        harness.Decisions.Calls.ShouldBe(1);
        harness.LastResult!.CostUsd.ShouldBe(0m);
        harness.LastResult.Usage.ShouldBe(new DecisionUsage(0, 0));
        harness.LastResult.Answers["yes_or_no"].Value.ShouldBe("yes");
        harness.Store.Entries[first.Key!].Hits.ShouldBe(1);
    }

    [Test]
    public async Task Refresh_calls_again_and_replaces_the_entry_and_bypass_neither_reads_nor_writes()
    {
        var harness = new Harness(ReviewModelCacheModes.Always);
        var (first, _) = await harness.TwoStepsAsync(dryRun: false);
        harness.Decisions.Answer = "no";

        var refreshed = await harness.StepAsync(dryRun: false, ReviewModelCacheDirectives.Refresh);
        refreshed!.Status.ShouldBe(ReviewModelCacheOutcome.Miss);
        harness.Decisions.Calls.ShouldBe(2);
        (await harness.StepAsync(dryRun: false))!.Status.ShouldBe(ReviewModelCacheOutcome.Hit);
        harness.LastResult!.Answers["yes_or_no"].Value.ShouldBe("no", "refresh replaced the stored answer");

        var writes = harness.Store.Puts;
        var bypassed = await harness.StepAsync(dryRun: false, ReviewModelCacheDirectives.Bypass);
        bypassed.ShouldBe(new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Bypassed, null, 0m));
        harness.Decisions.Calls.ShouldBe(3);
        harness.Store.Puts.ShouldBe(writes);
        harness.Store.Entries[first!.Key!].Response.ShouldContain("\"no\"");
    }

    [Test]
    public async Task Failed_and_refused_decisions_are_never_stored()
    {
        var harness = new Harness(ReviewModelCacheModes.Always);
        harness.Decisions.Failure = new DecisionProviderException(DecisionFailureKind.Timeout, "No answer within 30s.");
        await Should.ThrowAsync<DecisionProviderException>(() => harness.StepAsync(dryRun: false));
        harness.Store.Entries.ShouldBeEmpty();

        harness.Decisions.Failure = null;
        harness.Decisions.Refuse = true;
        await harness.StepAsync(dryRun: false);
        await harness.StepAsync(dryRun: false);
        harness.Store.Entries.ShouldBeEmpty("a refused answer is asked again");
        harness.Decisions.Calls.ShouldBe(3);
    }

    [Test]
    public async Task A_completion_the_chain_rejects_as_wrong_shaped_is_not_stored_and_a_good_one_is()
    {
        var harness = new Harness(ReviewModelCacheModes.Always);
        var settings = Options.Create(new ReviewCompletionSettings
        {
            Providers = { ["scripted"] = new ReviewCompletionProvider { Dialect = "scripted", Model = "m1" } },
            Chains = { ["c"] = [new ReviewDecisionChainEntry { Provider = "scripted" }] },
        });
        var model = new ScriptedCompletionModel();
        var cache = harness.CacheFor(completions: settings.Value);
        var chain = new CompletionChain([model], settings, NullLogger<CompletionChain>.Instance, cache);
        var request = new CompletionRequest("Answer.", [new CompletionInput("x", "y")], "text");

        var context = new ReviewModelCacheContext(Guid.NewGuid(), false, null);
        using (ReviewModelCacheScope.Enter(context))
            await Should.ThrowAsync<DecisionChainException>(() => chain.CompleteAsync("c", request, text => text == "good", CancellationToken.None));
        await cache.CommitAsync(context, CancellationToken.None);
        harness.Store.Entries.ShouldBeEmpty("the schema failure was discarded before the commit");

        model.Text = "good";
        context = new ReviewModelCacheContext(Guid.NewGuid(), false, null);
        using (ReviewModelCacheScope.Enter(context))
            (await chain.CompleteAsync("c", request, text => text == "good", CancellationToken.None)).Text.ShouldBe("good");
        await cache.CommitAsync(context, CancellationToken.None);
        harness.Store.Entries.Count.ShouldBe(1);

        context = new ReviewModelCacheContext(Guid.NewGuid(), false, null);
        using (ReviewModelCacheScope.Enter(context))
        {
            var served = await chain.CompleteAsync("c", request, text => text == "good", CancellationToken.None);
            served.Text.ShouldBe("good");
            served.CostUsd.ShouldBe(0m);
        }

        context.Summary()!.Status.ShouldBe(ReviewModelCacheOutcome.Hit);
        model.Calls.ShouldBe(2);
    }

    [Test]
    public async Task A_reviewer_session_is_cached_whole_and_an_answer_that_does_not_parse_is_dropped()
    {
        var harness = new Harness(ReviewModelCacheModes.Always);
        var inner = new ScriptedRunner();
        var runner = harness.Cache.Wrap(inner);
        var request = Reviewer();

        // A miss starts the reviewer; its poll completes and the answer is queued, then stored at the commit.
        var context = new ReviewModelCacheContext(Guid.NewGuid(), false, null);
        using (ReviewModelCacheScope.Enter(context))
        {
            (await runner.RunAsync(request, CancellationToken.None)).Status.ShouldBe(ReviewAgentStatus.Pending);
            var done = await runner.RunAsync(request with { Handle = "h1" }, CancellationToken.None);
            done.Status.ShouldBe(ReviewAgentStatus.Completed);
            done.Cache!.Status.ShouldBe(ReviewModelCacheOutcome.Miss);
        }

        await harness.Cache.CommitAsync(context, CancellationToken.None);
        harness.Store.Entries.Count.ShouldBe(1);

        // Another run with the same input completes at once from the cache, at no cost.
        context = new ReviewModelCacheContext(Guid.NewGuid(), false, null);
        ReviewAgentResult hit;
        using (ReviewModelCacheScope.Enter(context))
            hit = await runner.RunAsync(request with { RunId = Guid.NewGuid(), Attempt = 1 }, CancellationToken.None);
        hit.Status.ShouldBe(ReviewAgentStatus.Completed);
        hit.Text.ShouldBe(ScriptedRunner.Answer);
        hit.Usage!.CostUsd.ShouldBe(0m);
        hit.Usage.Provider.ShouldBe("scripted-reviewer");
        hit.Cache.ShouldBe(new ReviewModelCacheOutcome(ReviewModelCacheOutcome.Hit, hit.Cache!.Key, 0.02m));
        inner.Starts.ShouldBe(1);

        // The step rejects the cached answer: it is not served again in the step, and it is deleted at the commit.
        using (ReviewModelCacheScope.Enter(context))
        {
            ReviewModelCacheScope.Discard(hit.Text);
            (await runner.RunAsync(request, CancellationToken.None)).Status.ShouldBe(ReviewAgentStatus.Pending);
        }

        await harness.Cache.CommitAsync(context, CancellationToken.None);
        harness.Store.Entries.ShouldBeEmpty();
        inner.Starts.ShouldBe(2);
    }

    [Test]
    public async Task An_entry_of_another_epoch_or_past_its_ttl_is_not_served()
    {
        var harness = new Harness(ReviewModelCacheModes.Always, ttlDays: 1);
        var (first, _) = await harness.TwoStepsAsync(dryRun: false);

        harness.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        (await harness.StepAsync(dryRun: false))!.Status.ShouldBe(ReviewModelCacheOutcome.Miss, "expired");

        harness.Settings.Epoch = "2";
        var bumped = await harness.StepAsync(dryRun: false);
        bumped!.Status.ShouldBe(ReviewModelCacheOutcome.Miss, "a new epoch is a new key");
        bumped.Key.ShouldNotBe(first!.Key);

        // An entry under the current key but written by another epoch or schema is not trusted either.
        var entry = harness.Store.Entries[bumped.Key!];
        entry.Epoch = "1";
        (await harness.StepAsync(dryRun: false))!.Status.ShouldBe(ReviewModelCacheOutcome.Miss);
        harness.Store.Entries[bumped.Key!].SchemaVersion = ReviewModelCacheKey.SchemaVersion + 1;
        (await harness.StepAsync(dryRun: false))!.Status.ShouldBe(ReviewModelCacheOutcome.Miss);
    }

    [Test]
    public void A_prune_evicts_expired_other_epoch_other_schema_then_the_least_recently_used_past_the_caps()
    {
        var now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var settings = new ReviewModelCacheSettings { Epoch = "7", MaxEntries = 2, MaxMegabytes = 0 };
        ReviewModelCacheRow Row(string key, int minutesAgo, string epoch = "7", int? schema = null, DateTime? expires = null, int size = 10) =>
            new(key, epoch, schema ?? ReviewModelCacheKey.SchemaVersion, size, now.AddMinutes(-minutesAgo), expires);
        var rows = new[]
        {
            Row("fresh", 1), Row("recent", 2), Row("old", 3),
            Row("expired", 0, expires: now), Row("epoch", 0, epoch: "6"), Row("schema", 0, schema: ReviewModelCacheKey.SchemaVersion + 1),
        };
        ReviewModelCache.Evictions(rows, now, settings).ShouldBe(["expired", "epoch", "schema", "old"], ignoreOrder: true);

        var bySize = new ReviewModelCacheSettings { Epoch = "7", MaxEntries = 0, MaxMegabytes = 1 };
        var big = new[] { Row("a", 1, size: 600_000), Row("b", 2, size: 600_000), Row("c", 3, size: 100) };
        ReviewModelCache.Evictions(big, now, bySize).ShouldBe(["b"], "b would pass 1 MiB; the smaller, older c still fits");
    }

    [Test]
    public async Task A_commit_prunes_at_most_once_per_interval()
    {
        var harness = new Harness(ReviewModelCacheModes.Always, maxEntries: 1);
        await harness.StepAsync(dryRun: false);
        harness.Decisions.Answer = "no";
        harness.Decisions.Question = "another";
        await harness.StepAsync(dryRun: false);
        harness.Store.Entries.Count.ShouldBe(2, "the second commit is inside the prune interval");
        harness.Clock.Advance(TimeSpan.FromMinutes(11));
        harness.Decisions.Question = "third";
        await harness.StepAsync(dryRun: false);
        harness.Store.Entries.Count.ShouldBe(1);
    }

    [Test]
    public void An_execution_records_miss_over_hit_over_bypassed_with_the_first_key_and_the_saved_sum()
    {
        ReviewModelCacheContext.Summarise([]).ShouldBeNull();
        ReviewModelCacheContext.Summarise([new("hit", "k1", 0.5m), new("hit", "k2", 0.25m)])
            .ShouldBe(new ReviewModelCacheOutcome("hit", "k1", 0.75m));
        ReviewModelCacheContext.Summarise([new("bypassed", null, 0m), new("miss", "k3", 0m), new("hit", "k4", 0.1m)])
            .ShouldBe(new ReviewModelCacheOutcome("miss", "k3", 0.1m));
        ReviewModelCacheContext.Summarise([new("bypassed", null, 0m)]).ShouldBe(new ReviewModelCacheOutcome("bypassed", null, 0m));
    }

    [Test]
    public void An_unknown_mode_or_directive_is_refused_naming_its_key()
    {
        var result = new ReviewModelCacheSettingsValidator().Validate(null, new ReviewModelCacheSettings { Mode = "sometimes" });
        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("Review:ModelCache:Mode must be one of off, eval, always (got 'sometimes').");
        new ReviewModelCacheSettingsValidator().Validate(null, new ReviewModelCacheSettings { Mode = " Eval " }).Succeeded.ShouldBeTrue();

        ReviewModelCacheDirectives.Normalize(null).ShouldBeNull();
        ReviewModelCacheDirectives.Normalize(" Refresh ").ShouldBe("refresh");
        Should.Throw<ArgumentException>(() => ReviewModelCacheDirectives.Normalize("force")).Message
            .ShouldBe("modelCache must be one of use, refresh, bypass (got 'force').");
    }

    /// <summary>
    /// GitHub #136: each keyed call records its lookup with the key manifest, and a stored entry carries that manifest and
    /// the step's execution as its origin beside the answer, which still reads back as the answer.
    /// </summary>
    [Test]
    public async Task A_step_records_each_lookup_with_its_manifest_and_the_entry_keeps_the_manifest_and_origin()
    {
        var harness = new Harness(ReviewModelCacheModes.Always);
        var runId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var context = new ReviewModelCacheContext(runId, false, null, executionId, "categorise", null, 2);
        using (ReviewModelCacheScope.Enter(context))
            await harness.DecideAsync();
        await harness.Cache.CommitAsync(context, CancellationToken.None);

        var miss = context.Lookups.ShouldHaveSingleItem();
        miss.Kind.ShouldBe(ReviewModelCacheKey.DecisionKind);
        miss.Status.ShouldBe(ReviewModelCacheOutcome.Miss);
        miss.Key.ShouldBe(context.Summary()!.Key);
        miss.Manifest.Single(c => c.Name == "provider.model").Label.ShouldBe("m1");
        var entry = harness.Store.Entries[miss.Key];
        var (manifest, origin) = ReviewModelCacheRecord.ReadEntry(entry.Response);
        manifest.ShouldBe(miss.Manifest);
        origin.ShouldBe(new ReviewModelCacheOrigin(runId, executionId, "categorise", null, 2));

        var second = new ReviewModelCacheContext(Guid.NewGuid(), false, null);
        using (ReviewModelCacheScope.Enter(second))
            await harness.DecideAsync();
        harness.LastResult!.Answers["yes_or_no"].Value.ShouldBe("yes", "the stamped entry still reads back as the answer");
        var hit = second.Lookups.ShouldHaveSingleItem();
        hit.Status.ShouldBe(ReviewModelCacheOutcome.Hit);
        hit.Manifest.ShouldBe(miss.Manifest);

        var bypass = new ReviewModelCacheContext(Guid.NewGuid(), false, ReviewModelCacheDirectives.Bypass);
        using (ReviewModelCacheScope.Enter(bypass))
            await harness.DecideAsync();
        bypass.Lookups.ShouldBeEmpty("a call that is not keyed has no manifest");
    }

    [Test]
    public async Task A_reviewer_result_carries_its_lookup_and_the_entry_names_the_reviewer_execution_as_origin()
    {
        var harness = new Harness(ReviewModelCacheModes.Always);
        var runner = harness.Cache.Wrap(new ScriptedRunner());
        var request = Reviewer();
        var context = new ReviewModelCacheContext(request.RunId, false, null, Guid.NewGuid(), "review", null, 1);
        ReviewAgentResult done;
        using (ReviewModelCacheScope.Enter(context))
        {
            await runner.RunAsync(request, CancellationToken.None);
            done = await runner.RunAsync(request with { Handle = "h1" }, CancellationToken.None);
        }
        await harness.Cache.CommitAsync(context, CancellationToken.None);

        done.CacheLookup!.Kind.ShouldBe(ReviewModelCacheKey.ReviewerKind);
        done.CacheLookup.Status.ShouldBe(ReviewModelCacheOutcome.Miss);
        done.CacheLookup.Manifest.Select(c => c.Name).ShouldContain("pack");
        var (_, origin) = ReviewModelCacheRecord.ReadEntry(harness.Store.Entries[done.CacheLookup.Key].Response);
        origin.ShouldBe(new ReviewModelCacheOrigin(request.RunId, request.NodeExecutionId, null, "correctness", 1));
    }

    /// <summary>
    /// GitHub #294 (CARD-2525): an eval repeat past the first is its own entry, like a decision sample. Under <c>use</c> the
    /// first eval pays for each repeat once, repeat 1 keeps the key a run outside an eval has, and a later run of the same eval
    /// replays every repeat from the cache.
    /// </summary>
    [Test]
    public async Task Each_eval_repeat_past_the_first_is_its_own_entry_and_a_rerun_of_the_eval_replays_every_repeat()
    {
        var harness = new Harness(ReviewModelCacheModes.Eval);
        var plain = await harness.StepAsync(dryRun: true);
        plain!.Status.ShouldBe(ReviewModelCacheOutcome.Miss);

        var first = new Dictionary<int, ReviewModelCacheOutcome>();
        for (var repeat = 1; repeat <= 3; repeat++)
            first[repeat] = (await harness.StepAsync(dryRun: true, evalRepeat: repeat))!;
        first[1].Status.ShouldBe(ReviewModelCacheOutcome.Hit, "repeat 1 keeps the usual key");
        first[1].Key.ShouldBe(plain.Key);
        first[2].Status.ShouldBe(ReviewModelCacheOutcome.Miss, "repeat 2 is a real sample, not repeat 1's answer");
        first[3].Status.ShouldBe(ReviewModelCacheOutcome.Miss, "repeat 3 is a real sample too");
        new[] { first[1].Key, first[2].Key, first[3].Key }.Distinct().Count().ShouldBe(3);
        harness.Decisions.Calls.ShouldBe(3);

        for (var repeat = 1; repeat <= 3; repeat++)
        {
            var again = (await harness.StepAsync(dryRun: true, evalRepeat: repeat))!;
            again.Status.ShouldBe(ReviewModelCacheOutcome.Hit, $"a rerun replays repeat {repeat}");
            again.Key.ShouldBe(first[repeat].Key);
        }

        harness.Decisions.Calls.ShouldBe(3, "the rerun of the eval called no model");
        (await harness.StepAsync(dryRun: true, ReviewModelCacheDirectives.Refresh, evalRepeat: 2))!.Key.ShouldBe(first[2].Key,
            "refresh re-samples the same repeat's entry");
    }

    /// <summary>GitHub #294 (CARD-2525): the repeat keys every kind of call a step makes: the reviewer session and a completion as well as a decision.</summary>
    [Test]
    public async Task An_eval_repeat_keys_reviewer_sessions_and_completions_as_well_as_decisions()
    {
        var harness = new Harness(ReviewModelCacheModes.Always);
        var inner = new ScriptedRunner();
        var runner = harness.Cache.Wrap(inner);
        var request = Reviewer();
        async Task<ReviewAgentResult> ReviewAsync(int? repeat)
        {
            var context = new ReviewModelCacheContext(Guid.NewGuid(), false, null) { EvalRepeat = repeat };
            ReviewAgentResult result;
            using (ReviewModelCacheScope.Enter(context))
            {
                result = await runner.RunAsync(request, CancellationToken.None);
                if (result.Status == ReviewAgentStatus.Pending)
                    result = await runner.RunAsync(request with { Handle = result.Handle }, CancellationToken.None);
            }

            await harness.Cache.CommitAsync(context, CancellationToken.None);
            return result;
        }

        var one = await ReviewAsync(1);
        var two = await ReviewAsync(2);
        one.CacheLookup!.Status.ShouldBe(ReviewModelCacheOutcome.Miss);
        two.CacheLookup!.Status.ShouldBe(ReviewModelCacheOutcome.Miss, "repeat 2 runs its own reviewer session");
        two.CacheLookup.Key.ShouldNotBe(one.CacheLookup.Key);
        two.CacheLookup.Manifest.Single(c => c.Name == "evalRepeat").Label.ShouldBe("2");
        (await ReviewAsync(2)).CacheLookup!.Status.ShouldBe(ReviewModelCacheOutcome.Hit);
        (await ReviewAsync(null)).CacheLookup!.Key.ShouldBe(one.CacheLookup.Key, "repeat 1 keeps the usual key");
        inner.Starts.ShouldBe(2);

        var settings = new ReviewCompletionSettings
        {
            Providers = { ["scripted"] = new ReviewCompletionProvider { Dialect = "scripted", Model = "m1" } },
            Chains = { ["c"] = [new ReviewDecisionChainEntry { Provider = "scripted" }] },
        };
        var model = new ScriptedCompletionModel { Text = "good" };
        var cache = harness.CacheFor(completions: settings);
        var chain = new CompletionChain([model], Options.Create(settings), NullLogger<CompletionChain>.Instance, cache);
        var ask = new CompletionRequest("Answer.", [new CompletionInput("x", "y")], "text");
        async Task<ReviewModelCacheOutcome> CompleteAsync(int? repeat)
        {
            var context = new ReviewModelCacheContext(Guid.NewGuid(), false, null) { EvalRepeat = repeat };
            using (ReviewModelCacheScope.Enter(context))
                await chain.CompleteAsync("c", ask, _ => true, CancellationToken.None);
            await cache.CommitAsync(context, CancellationToken.None);
            return context.Summary()!;
        }

        var c1 = await CompleteAsync(1);
        var c2 = await CompleteAsync(2);
        c2.Status.ShouldBe(ReviewModelCacheOutcome.Miss, "repeat 2 makes its own completion");
        c2.Key.ShouldNotBe(c1.Key);
        (await CompleteAsync(2)).Status.ShouldBe(ReviewModelCacheOutcome.Hit);
        model.Calls.ShouldBe(2);
    }

    /// <summary>GitHub #294 (CARD-2525): a node step of an eval run carries the run's repeat into its cache context; a run outside an eval has none.</summary>
    [Test]
    public void A_node_step_carries_its_eval_runs_repeat_into_the_cache_context()
    {
        var run = new ReviewRun { Id = Guid.NewGuid(), DryRun = true, ModelCache = "use", EvalId = "abc123def456", EvalRepeat = 3 };
        var execution = new ReviewNodeExecution { Id = Guid.NewGuid(), NodeId = "reviewer", ItemKey = "correctness", Iteration = 1 };
        var hashes = new Dictionary<string, string> { ["checks"] = "c1" };

        var context = ReviewModelCacheContext.ForStep(run, execution, hashes);
        context.EvalRepeat.ShouldBe(3);
        (context.RunId, context.DryRun, context.Directive, context.ConfigHashes).ShouldBe((run.Id, true, "use", (IReadOnlyDictionary<string, string>)hashes));
        context.Origin.ShouldBe(new ReviewModelCacheOrigin(run.Id, execution.Id, "reviewer", "correctness", 1));

        run.EvalId = null;
        run.EvalRepeat = null;
        ReviewModelCacheContext.ForStep(run, execution, null).EvalRepeat.ShouldBeNull();
    }

    private static ReviewAgentRequest Reviewer() => new(Guid.NewGuid(), 1, 1, "correctness", "# pack\nthe diff", "abc123", ["SEED-0001"],
        "acme/widgets", 41, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 1, Tier: "standard", NodeExecutionId: Guid.NewGuid());

    private static T With<T>(T value, Action<T> change)
    {
        change(value);
        return value;
    }

    private sealed class Harness
    {
        public Harness(string mode, int ttlDays = 30, int maxEntries = 100)
        {
            Settings = new ReviewModelCacheSettings { Mode = mode, TtlDays = ttlDays, MaxEntries = maxEntries };
            Cache = CacheFor();
        }

        public ReviewModelCacheSettings Settings { get; }
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
        public MemoryStore Store { get; } = new();
        public ScriptedModel Decisions { get; } = new();
        public ReviewModelCache Cache { get; }
        public DecisionResult? LastResult { get; private set; }
        private readonly ReviewModelCachePruneGate _gate = new();

        public ReviewModelCache CacheFor(ReviewCompletionSettings? completions = null) => new(Store, Options.Create(Settings),
            Options.Create(new ReviewDecisionSettings { Providers = { ["scripted"] = new ReviewDecisionProvider { Dialect = "scripted", Model = "m1" } } }),
            Options.Create(completions ?? new ReviewCompletionSettings()), Options.Create(new ReviewAgentSettings()),
            NoClaudeCliVersionProbe.Instance, _gate, Clock, NullLogger<ReviewModelCache>.Instance);

        public async Task<DecisionResult> DecideAsync() =>
            LastResult = await Cache.Wrap(Decisions).DecideAsync(new DecisionRequest("state", [DecisionQuestion.Noul(Decisions.Question, "?")]),
                new DecisionOptions("scripted", "m1"), CancellationToken.None);

        public async Task<ReviewModelCacheOutcome?> StepAsync(bool dryRun, string? directive = null, int? evalRepeat = null)
        {
            var context = new ReviewModelCacheContext(Guid.NewGuid(), dryRun, directive) { EvalRepeat = evalRepeat };
            using (ReviewModelCacheScope.Enter(context))
                await DecideAsync();
            await Cache.CommitAsync(context, CancellationToken.None);
            return context.Summary();
        }

        public async Task<(ReviewModelCacheOutcome? First, ReviewModelCacheOutcome? Second)> TwoStepsAsync(bool dryRun) =>
            (await StepAsync(dryRun), await StepAsync(dryRun));
    }

    private sealed class ScriptedModel : IDecisionModel
    {
        public const decimal Cost = 0.0042m;
        public int Calls { get; private set; }
        public string Answer { get; set; } = "yes";
        public string Question { get; set; } = "yes_or_no";
        public bool Refuse { get; set; }
        public Exception? Failure { get; set; }

        public bool Serves(string dialect) => true;

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Calls++;
            if (Failure is not null)
                throw Failure;
            var name = request.Questions[0].Name;
            var answer = new DecisionAnswer(name, DecisionQuestionKind.Noul, Answer, 0.9,
                new Dictionary<string, double> { ["yes"] = 0.9, ["no"] = 0.1 }, Refuse);
            return Task.FromResult(new DecisionResult(new Dictionary<string, DecisionAnswer> { [name] = answer }, new DecisionUsage(120, 4), Cost,
                "actual", new DecisionServedBy(options.ProviderId, "Http", "m1-2026")));
        }
    }

    private sealed class ScriptedCompletionModel : ICompletionModel
    {
        public string Text { get; set; } = "wrong shape";
        public int Calls { get; private set; }

        public bool Serves(string dialect) => dialect == "scripted";

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new CompletionResult(Text, new DecisionUsage(10, 2), 0.001m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "m1")));
        }
    }

    private sealed class ScriptedRunner : IReviewAgentRunner
    {
        public const string Answer = "@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n";
        public int Starts { get; private set; }

        public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
        {
            if (request.Handle is null)
            {
                Starts++;
                return Task.FromResult(ReviewAgentResult.Pending("h" + Starts));
            }

            return Task.FromResult(ReviewAgentResult.Completed(Answer,
                new ReviewAgentUsage("scripted-reviewer", "claude-scripted", ReviewTransport.Seat, 2000, 300, 0.02m, "api-equivalent")));
        }
    }

    /// <summary>An in-memory cache store; ReviewVerifyUnitsTests uses it for the verify cache test (GitHub #150).</summary>
    internal sealed class MemoryStore : IReviewModelCacheStore
    {
        public Dictionary<string, ReviewModelCacheEntry> Entries { get; } = new(StringComparer.Ordinal);
        public int Operations { get; private set; }
        public int Puts { get; private set; }

        public Task<ReviewModelCacheEntry?> FindAsync(string key, CancellationToken ct)
        {
            Operations++;
            return Task.FromResult(Entries.GetValueOrDefault(key));
        }

        public Task PutAsync(ReviewModelCacheEntry entry, CancellationToken ct)
        {
            Operations++;
            Puts++;
            Entries[entry.Key] = entry;
            return Task.CompletedTask;
        }

        public Task TouchAsync(string key, DateTime at, CancellationToken ct)
        {
            Operations++;
            if (Entries.TryGetValue(key, out var entry))
            {
                entry.Hits++;
                entry.LastUsedAt = at;
            }

            return Task.CompletedTask;
        }

        public Task<int> DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            Operations++;
            return Task.FromResult(keys.Count(Entries.Remove));
        }

        public Task<IReadOnlyList<ReviewModelCacheRow>> RowsAsync(CancellationToken ct)
        {
            Operations++;
            return Task.FromResult<IReadOnlyList<ReviewModelCacheRow>>(Entries.Values
                .Select(e => new ReviewModelCacheRow(e.Key, e.Epoch, e.SchemaVersion, e.SizeBytes, e.LastUsedAt, e.ExpiresAt)).ToList());
        }
    }
}
