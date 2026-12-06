using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public class ReviewVerifyUnitsTests
{
    private static readonly Guid VerifierRunId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset VerifierStart = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);
    private const string ResponseHeader = "@abf 1 decision-response/1.0\n=== response verify-11111111111111111111111111111111-1\n";
    private const string DisprovingFacts = "=== answer facts_c1\nvalue: 0.1\nconfidence: 0.8\nreason: trigger absent at head\n";
    private const string SupportingWorth = "=== answer worth_c1\nvalue: 0.9\nconfidence: 0.8\nreason: material if true\n";
    private const string Refusal = "=== answer facts_c1\nrefused: true\nreason: insufficient evidence\n";
    private const string InvalidFacts = "=== answer FACTS_C1\nvalue: maybe\nconfidence: 0.8\n";
    private const string TruncatedFacts = ResponseHeader + "=== answer facts_c1\nvalue:";
    private const string Prose = "I could not produce the requested response.";
    private const string Readable = ResponseHeader + DisprovingFacts + SupportingWorth + "=== end";

    [Test]
    [Arguments("empty", "")]
    [Arguments("whitespace", " \n\t")]
    [Arguments("bare prose", Prose)]
    [Arguments("legacy JSON", "{\"verdict\":\"keep\"}")]
    [Arguments("truncated JSON", "{\"verdict\":")]
    [Arguments("wrong ABF schema", "@abf 1 review-findings/1.0\n" + DisprovingFacts + "=== end")]
    [Arguments("wrong ABF major", "@abf 9 decision-response/1.0\n" + DisprovingFacts + "=== end")]
    [Arguments("wrong response identity", "@abf 1 decision-response/1.0\n=== response other-run\n" + DisprovingFacts + "=== end")]
    [Arguments("truncated ABF", TruncatedFacts)]
    [Arguments("unknown verdict literal in a noul field", ResponseHeader + InvalidFacts + "=== end")]
    [Arguments("unknown question only", ResponseHeader + "=== answer facts_c99\nvalue: 0.1\nconfidence: 0.8\n=== end")]
    [Arguments("no answers", ResponseHeader + "=== end")]
    [Arguments("overwritten refusal", ResponseHeader + Refusal + InvalidFacts + "=== end")]
    public async Task Malformed_verifier_response_falls_back_with_both_calls_accounted(string variant, string malformed)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, verifierChain: ["cheap", "strong"]);
        var invocations = ScriptVerifier(world, malformed, Readable);

        var result = await RunVerifierWitnessAsync(world);

        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        output.Verified.ShouldBeTrue($"{variant}: the strong response should verify C1 after cheap fails validation");
        invocations.Select(call => call.Options.ProviderId).ShouldBe(["cheap", "strong"], customMessage: variant);
        result.Kind.ShouldBe(NodeResultKind.Succeeded);
        result.Degraded.ShouldBeNull();
        output.Kept.ShouldBeEmpty();
        output.Dropped.Single().Title.ShouldBe("Release timing");
        output.Decisions.ShouldNotBeNull().Single().ShouldBe(new("Lease.cs", 2, "Release timing", "dropped"));
        output.Assessments.ShouldNotBeNull()["C1"].ShouldBe(new(0.1, 0.9, "trigger absent at head", "material if true"));
        AssertCacheKeyParity(world, invocations[0]);
        AssertCacheKeyParity(world, invocations[1]);
        ReviewWalk.ToJson(invocations[0].Request).ShouldBe(ReviewWalk.ToJson(invocations[1].Request));
        AssertVerifierAccounting(result, "strong", "ok");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend(bool stop)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, verifierChain: ["cheap", "strong"], stopOnVerifierFailure: stop);
        var invocations = ScriptVerifier(world, Prose, TruncatedFacts);

        var result = await RunVerifierWitnessAsync(world);

        result.Kind.ShouldBe(stop ? NodeResultKind.Failed : NodeResultKind.Succeeded);
        var reason = (stop ? result.Summary : result.Degraded).ShouldNotBeNull();
        reason.ShouldStartWith("Verifier failed: no readable decision-response/1.0", customMessage: $"stop={stop}, both payloads are unreadable");
        reason.ShouldContain("completions-cheap");
        reason.ShouldContain("cheap=SchemaFailure, strong=SchemaFailure");
        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        output.Verified.ShouldBeFalse();
        output.Kept.ShouldBe(["C1"]);
        output.Dropped.ShouldBeEmpty();
        (output.Assessments?.Count ?? 0).ShouldBe(0);
        output.ContextSelections.ShouldBeNull();
        output.Decisions.ShouldNotBeNull().Single().ShouldBe(new("Lease.cs", 2, "Release timing", "unverified"));
        invocations.Select(call => call.Options.ProviderId).ShouldBe(["cheap", "strong"]);
        AssertVerifierAccounting(result, null, "SchemaFailure");
    }

    [Test]
    // SHA-256 of the stable result bytes captured before the verifier fix, at 5e75db73b8f4c97634c639a595487658a0df1cd8.
    [Arguments("complete", Readable, "dropped",
        "b1cfb53ac9589fab7299e41e384c19e9eb2e131840391db98637d2ba56e88739")]
    [Arguments("wrapped and missing end", "Here is the answer:\n```abf\n" + ResponseHeader + DisprovingFacts + SupportingWorth + "```", "dropped",
        "b1cfb53ac9589fab7299e41e384c19e9eb2e131840391db98637d2ba56e88739")]
    [Arguments("facts survive truncated tail", ResponseHeader + DisprovingFacts + "=== answer worth_c1\nvalue:", "dropped",
        "1306efcf68b96eaa768af5acd2ba91b072cb0cbd898d9c77826b666b8f7f330c")]
    [Arguments("worth only", ResponseHeader + SupportingWorth + "=== end", "unverified",
        "afbc2a3e5189241ddbd1a5dba0239b681041bfa24456dcaf6f94f85d72be7653")]
    [Arguments("explicit refusal", ResponseHeader + Refusal + "=== end", "unverified",
        "246dea658fc83ab94bb1a3853e3642f959286dc2992cd532b15af0c5379cf823")]
    [Arguments("effective refusal", ResponseHeader + InvalidFacts + Refusal + "=== end", "unverified",
        "246dea658fc83ab94bb1a3853e3642f959286dc2992cd532b15af0c5379cf823")]
    [Arguments("one finding omitted", Readable, "dropped",
        "ebcac37e07762bb87f72a9915390d4edc98e10e3a7ff63102e2264bf39cf170c")]
    public async Task Readable_verifier_response_preserves_verdict_and_single_call(
        string variant, string answer, string verdict, string expectedSha256)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, verifierChain: ["cheap", "strong"]);
        var invocations = ScriptVerifier(world, answer, Readable);

        var result = await RunVerifierWitnessAsync(world, secondFinding: variant == "one finding omitted");

        invocations.Select(call => call.Options.ProviderId).ShouldBe(["cheap"], customMessage: variant);
        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        output.Decisions.ShouldNotBeNull()[0].Outcome.ShouldBe(verdict, variant);
        var usage = result.Usage.ShouldNotBeNull();
        (usage.Provider, usage.Transport, usage.Model, usage.InputTokens, usage.OutputTokens, usage.CostUsd, usage.CostBasis)
            .ShouldBe(("cheap", ReviewTransport.Http, "cheap-resolved", 1200L, 80L, 0.0042m, "actual"));
        var (trace, omitted) = NodeDecisionFields.ReadCalls(VerifierReceipt(result));
        omitted.ShouldBe(0);
        AssertVerifierTrace(trace.Single(), 0, "cheap", "ok");
        var snapshot = StableVerifierSnapshot(result);
        Fingerprint(snapshot).ShouldBe(expectedSha256, $"{variant}: {snapshot}");
    }

    [Test]
    [Arguments("cheap")]
    [Arguments("strong")]
    public async Task Verifier_completion_request_and_cache_key_match_baseline(string provider)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, verifierChain: [provider]);
        var invocations = ScriptVerifier(world, Readable, Readable);

        var result = await RunVerifierWitnessAsync(world);

        result.Output.ShouldBeOfType<VerifyOutput>().Verified.ShouldBeTrue();
        var invocation = invocations.Single();
        invocation.Options.ProviderId.ShouldBe(provider);
        AssertCacheKeyParity(world, invocation);
    }

    [Test]
    [Arguments("2")]
    [Arguments("99999999999")]
    [Arguments("-1")]
    public async Task Unsupported_document_major_cannot_drop_a_finding(string major)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, verifierChain: ["cheap", "strong"]);
        var unsupported = Readable.Replace("decision-response/1.0", $"decision-response/{major}.0");
        var kept = Readable.Replace("value: 0.1", "value: 0.9");
        var invocations = ScriptVerifier(world, unsupported, kept);

        var result = await RunVerifierWitnessAsync(world);

        result.Output.ShouldBeOfType<VerifyOutput>().Decisions!.Single().Outcome.ShouldBe("kept");
        invocations.Select(call => call.Options.ProviderId).ShouldBe(["cheap", "strong"]);
        AssertVerifierAccounting(result, "strong", "ok");
    }

    [Test]
    [Arguments(" @abf 1 decision-response/2.0\n", false)]
    [Arguments("\t@abf 1 decision-response/2.0\n", false)]
    [Arguments(" \uFEFF @abf 1 decision-response/2.0\n", false)]
    [Arguments(" @ABF 1 DECISION-RESPONSE/2.0\n", false)]
    [Arguments("Here is the answer:\n @abf 1 decision-response/2.0\n", false)]
    [Arguments("@abf 1 decision-response/2.x\n", false)]
    [Arguments("", true)]
    public async Task Explicit_malformed_abf_declaration_cannot_be_repaired_as_headerless(string declaration, bool headerless)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, verifierChain: ["cheap", "strong"]);
        var kept = Readable.Replace("value: 0.1", "value: 0.9");
        var body = Readable[(ResponseHeader.IndexOf('\n') + 1)..];
        var invocations = ScriptVerifier(world, declaration + body, kept);

        var result = await RunVerifierWitnessAsync(world);

        result.Output.ShouldBeOfType<VerifyOutput>().Decisions!.Single().Outcome.ShouldBe(headerless ? "dropped" : "kept");
        invocations.Select(call => call.Options.ProviderId).ShouldBe(headerless ? ["cheap"] : ["cheap", "strong"]);
        if (!headerless)
            AssertVerifierAccounting(result, "strong", "ok");
    }

    [Test]
    public async Task Exhausted_verifier_keeps_scorer_spend_in_order_without_borrowing_identity()
    {
        var decisions = new ScriptedDecisions().Yes("unit_0", 0.95).Yes("unit_1", 0.1).Yes("unit_2", 0.5).Yes("unit_3", 0.8);
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 100, decisions: decisions,
            scorers: [new() { Kind = ReviewContextScorerKind.DecisionModel }], verifierChain: ["cheap", "strong"]);
        world.Host.FileContents[("head", "Lease.cs")] = "class Lease {\n    void Release() { Unlock(); }\n}";
        world.Host.FileContents[("head", "Caller.cs")] = "Fallback evidence";
        ScriptVerifier(world, Prose, TruncatedFacts);

        var result = await RunVerifierWitnessAsync(world);

        result.Output.ShouldBeOfType<VerifyOutput>().ContextSelections.ShouldNotBeNull()
            .ShouldHaveSingleItem().Scorer.ShouldBe("decision-model:context-relevance");
        var usage = result.Usage.ShouldNotBeNull();
        (usage.Provider, usage.Model, usage.Transport).ShouldBe(((string?)null, (string?)null, (ReviewTransport?)null));
        NodeDecisionFields.ReadCalls(VerifierReceipt(result)).Calls.Select(call => call.Provider)
            .ShouldBe(["fake", "cheap", "strong"]);
        usage.CostUsd.ShouldBe(0.0076m);
    }

    private static async Task<NodeResult> RunVerifierWitnessAsync(VerifyWorld world, bool secondFinding = false)
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var walk = world.CreateWalk(secondFinding: secondFinding, runId: VerifierRunId);
            return await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    private static List<(CompletionOptions Options, CompletionRequest Request)> ScriptVerifier(
        VerifyWorld world, string cheapAnswer, string strongAnswer)
    {
        var invocations = new List<(CompletionOptions Options, CompletionRequest Request)>();
        world.Model.Prompted = (request, options, _) =>
        {
            invocations.Add((options, request));
            return Task.FromResult<CompletionResult?>(options.ProviderId switch
            {
                "cheap" => new(cheapAnswer, new(1200, 80), 0.0042m, "actual", new("cheap", "Http", "cheap-resolved")),
                "strong" => new(strongAnswer, new(900, 60), 0.003m, "api-equivalent", new("strong", "Seat", "strong-resolved")),
                _ => throw new InvalidOperationException($"Unexpected verifier provider {options.ProviderId}"),
            });
        };
        return invocations;
    }

    private static void AssertVerifierAccounting(NodeResult result, string? winner, string strongOutcome)
    {
        var usage = result.Usage.ShouldNotBeNull();
        (usage.InputTokens, usage.OutputTokens, usage.CostUsd).ShouldBe((2100L, 140L, 0.0072m));
        usage.Provider.ShouldBe(winner);
        usage.Model.ShouldBe(winner is null ? null : "strong-resolved");
        usage.Transport.ShouldBe(winner is null ? null : ReviewTransport.Seat);
        usage.CostBasis.ShouldBe(winner is null ? "actual" : "api-equivalent");
        var (calls, omitted) = NodeDecisionFields.ReadCalls(VerifierReceipt(result));
        calls.Count.ShouldBe(2);
        omitted.ShouldBe(0);
        AssertVerifierTrace(calls[0], 0, "cheap", "SchemaFailure");
        AssertVerifierTrace(calls[1], 1, "strong", strongOutcome);
    }

    private static void AssertVerifierTrace(DecisionCallTrace call, int entry, string provider, string outcome)
    {
        (call.Chain, call.Entry, call.Provider, call.Outcome).ShouldBe(("completions-cheap", entry, provider, outcome));
        (call.Transport, call.Model, call.InputTokens, call.OutputTokens, call.CostUsd, call.CostBasis)
            .ShouldBe(provider == "cheap"
                ? ("Http", "cheap-resolved", 1200L, 80L, 0.0042m, "actual")
                : ("Seat", "strong-resolved", 900L, 60L, 0.003m, "api-equivalent"));
        call.Questions.ShouldBe(["decision-response/1.0"]);
        call.QuestionCount.ShouldBe(1);
        call.StartedAt.ShouldBe(VerifierStart.UtcDateTime);
        call.StartedAt!.Value.Kind.ShouldBe(DateTimeKind.Utc);
        call.LatencyMs.ShouldBeGreaterThanOrEqualTo(0);
    }

    private static ReviewNodeExecution VerifierReceipt(NodeResult result) => new()
    {
        Kind = ReviewNodeKind.Completion,
        OutputJson = NodeDecisionFields.StoredOutput(ReviewNodeKind.Completion, result.Output, result.Usage),
    };

    private static string StableVerifierSnapshot(NodeResult result)
    {
        var output = JsonNode.Parse(VerifierReceipt(result).OutputJson.ShouldNotBeNull()).ShouldNotBeNull();
        // Start time is fixed by the fixture. The chain uses a real stopwatch for latency.
        output["decisionCalls"]!.AsArray().Single()!.AsObject().Remove("latencyMs").ShouldBeTrue();
        var usage = result.Usage.ShouldNotBeNull();
        return ReviewWalk.ToJson(new
        {
            result.Kind, result.Outcome, result.Summary, result.Degraded, Output = output,
            usage.Provider, usage.Transport, usage.Model, usage.InputTokens, usage.OutputTokens, usage.CostUsd, usage.CostBasis,
        });
    }

    private static void AssertCacheKeyParity(VerifyWorld world, (CompletionOptions Options, CompletionRequest Request) invocation)
    {
        var (options, request) = invocation;
        request.Instructions.ShouldContain("verify-11111111111111111111111111111111-1");
        request.Expect.ShouldBe("decision-response/1.0");
        request.Inputs.Select(input => input.Name).ShouldBe(["findings", "pr-description", "diff"]);
        var provider = world.Completions.Providers[options.ProviderId];
        var key = ReviewModelCacheKey.Completion("c2298", options.ProviderId, provider, options.Model, null, request);
        // The compiler preserves checkout line endings in raw strings. Hash the actual request bytes as sent.
        var crlf = """
            first line
            second line
            """.Contains('\r');
        const string lfRequest = "3ccd343295bfcfc7a9b6778a4895028cd2cf2de9a4f7d61314715de9dd40497b";
        const string crlfRequest = "66ae673d275472f46a4c77968100a05738e37e2604c6a12bcbbef4cff7d13da1";
        Fingerprint(ReviewWalk.ToJson(request)).ShouldBe(crlf ? crlfRequest : lfRequest);
        var expectedKey = (options.ProviderId, crlf) switch
        {
            ("cheap", false) => "ff2ea43fc8322a9915f1f7d0695c55c75c54935003bafa6173604c8aeb654506",
            ("cheap", true) => "3f395fc97a99afcc0860efaf0ea24e6c0570b36011e090da9344b22add0f759c",
            ("strong", false) => "b2e956c7c2f3c2fed6b80cdd361de3129fdc3076e05bd88f862e4c001f6a51ca",
            ("strong", true) => "0a7caf09cbc4798ef168a8b96d51595450b1a98f5cc95c8134239d1f991c508e",
            _ => throw new InvalidOperationException($"Unexpected verifier provider {options.ProviderId}"),
        };
        ReviewModelCacheKey.Hash(key).ShouldBe(expectedKey);
    }

    private static string Fingerprint(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [Test]
    [Arguments(false, "paragraph", "")]
    [Arguments(true, "function", "release")]
    public async Task Verify_uses_the_registered_splitter_for_python(bool enabled, string kind, string name)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 100, extraPath: "lease.py", treeSitterEnabled: enabled);
        world.Host.FileContents[("head", "lease.py")] = "@tracked\ndef release():\n    unlock()";
        var candidate = new FindingCandidate("C1", "core", "lease", ReviewSeverity.Major, 0.9, "lease.py", 3,
            null, true, "unlock", "Release timing", "The lease releases early.", null, [], "+ unlock()");

        var (request, output) = await world.VerifyAsync(candidate);

        var anchor = output.ContextSelections.ShouldNotBeNull().Single().Units[0];
        anchor.Kind.ShouldBe(kind);
        anchor.Name.ShouldBe(name);
        request.Inputs.Single(input => input.Name == "head-context.C1").Body.ShouldContain("@tracked");
    }

    [Test]
    public async Task Verify_pins_a_named_kubernetes_document_at_the_reviewed_head()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 100, extraPath: "deployment.yaml");
        world.Host.FileContents[("head", "deployment.yaml")] = """
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: worker
            spec:
              replicas: 1
            """;
        var candidate = new FindingCandidate("C1", "core", "lease", ReviewSeverity.Major, 0.9, "deployment.yaml", 6,
            null, true, "replicas", "Single replica", "The deployment has no redundancy.", null, [], null);

        var (request, output) = await world.VerifyAsync(candidate);

        var anchor = output.ContextSelections.ShouldNotBeNull().Single().Units[0];
        anchor.Anchor.ShouldBeTrue();
        anchor.Kind.ShouldBe("document");
        anchor.Name.ShouldBe("Deployment/worker");
        request.Inputs.Single(input => input.Name == "head-context.C1").Body.ShouldContain("replicas: 1");
    }

    [Test]
    public void Structured_units_recurse_into_large_keys_and_keep_list_markers()
    {
        const string yaml = "items:\n  - name: first\n    enabled: true\n  - name: second\n";
        var units = ReviewStructuredUnitSpans.Split(yaml, 22, CancellationToken.None);

        units.Select(unit => unit.Name).ShouldBe(["items", "items.[0]", "items.[0].name", "items.[0].enabled", "items.[1]"]);
        yaml[units[^1].Start..units[^1].End].ShouldBe("  - name: second\n");
    }

    [Test]
    public void Structured_units_split_compact_json_keys_and_fall_back_for_malformed_yaml()
    {
        const string json = """{"first":1,"second":[2,3]}""";
        var units = ReviewStructuredUnitSpans.Split(json, 100, CancellationToken.None);

        units.Where(unit => unit.Kind == "key").Select(unit => unit.Name).ShouldBe(["first", "second"]);
        ReviewStructuredUnitSpans.Split("broken: [one,", 100, CancellationToken.None).ShouldBeEmpty();
    }

    [Test]
    public async Task Verify_pins_a_compact_json_key_over_the_structural_header()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 100, extraPath: "config.json");
        world.Host.FileContents[("head", "config.json")] = """{"enabled":false}""";
        var candidate = new FindingCandidate("C1", "core", "lease", ReviewSeverity.Major, 0.9, "config.json", 1,
            null, true, "enabled", "Feature disabled", "The feature is disabled.", null, [], null);

        var (_, output) = await world.VerifyAsync(candidate);

        output.ContextSelections.ShouldNotBeNull().Single().Units[0].Name.ShouldBe("enabled");
    }

    [Test]
    public async Task Verify_pins_the_method_and_ranks_an_unchanged_caller_from_another_changed_file()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 52);
        world.Host.FileContents[("head", "Lease.cs")] = "class Lease {\n    void Release() { Unlock(); }\n}";
        world.Host.FileContents[("head", "Caller.cs")] = "class Caller {\n    void Save() { Release(); }\n}";
        world.Host.FileContents[("head", "Noise.cs")] = "class Noise {\n    void Unrelated() { }\n}";
        world.Host.FileContents[("moved", "Lease.cs")] = "class Lease {\n    void WrongRevision() {}\n}";

        var (request, output) = await world.VerifyAsync();
        var context = request.Inputs.Single(input => input.Name == "head-context.C1").Body;
        context.ShouldContain("void Release() { Unlock(); }");
        context.ShouldContain("void Save() { Release(); }");
        context.ShouldNotContain("WrongRevision");
        request.Inputs.Any(input => input.Name == "diff").ShouldBeFalse();
        request.Inputs.Single(input => input.Name == "findings").Body.ShouldContain("+ finding hunk");

        var selection = output.ContextSelections.ShouldNotBeNull().Single();
        selection.Scorer.ShouldBe("heuristic");
        selection.Units[0].Anchor.ShouldBeTrue();
        selection.Units[0].Name.ShouldBe("Lease.Release");
        selection.Units[0].StartLine.ShouldBe(2);
        selection.Units[1].Name.ShouldBe("Caller.Save");
        selection.Units[1].Score.ShouldBeGreaterThan(0);
        context.Length.ShouldBeLessThanOrEqualTo(52 * 4);
        output.Verified.ShouldBeTrue();
    }

    [Test]
    [Arguments(ReviewContextPool.ChangedFiles, false)]
    [Arguments(ReviewContextPool.ChangedAndRelated, true)]
    public async Task Verify_can_include_related_files_declared_at_base(ReviewContextPool pool, bool includesRelated)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 200, pool: pool);
        world.Host.FileContents[("head", "Lease.cs")] = "class Lease {\n    void Release() { Unlock(); }\n}";
        world.Host.FileContents[("head", "Support.cs")] = "class Support { void Persist() { Release(); } }";
        world.Host.FileContents[("base", "Support.cs")] = "old support";
        world.Host.FileContents[("base", ".antiphon/review/checks/lease.md")] = """
            ---
            id: lease
            title: Lease
            severity: major
            relatedFiles: [Support.cs, 'src/**/*.cs']
            ---
            # @model: Check
            Check the release timing.
            """;

        world.Host.FileContents[("head", "src/support/Payload.cs")] = "class Payload { void Send() { Release(); } }";
        world.Host.FileContents[("moved", "src/support/WrongHead.cs")] = "wrong revision";
        var (request, output) = await world.VerifyAsync();
        output.ContextSelections.ShouldNotBeNull().Single().Units.Any(unit => unit.Path == "Support.cs").ShouldBe(includesRelated);
        output.ContextSelections!.Single().Units.Any(unit => unit.Path == "src/support/Payload.cs").ShouldBe(includesRelated);
        output.ContextSelections!.Single().Units.Any(unit => unit.Path == "src/support/WrongHead.cs").ShouldBeFalse();
        request.Inputs.Single(input => input.Name == "head-context.C1").Body.ShouldNotContain("old support");
    }

    [Test]
    public async Task Template_lists_statement_units_and_reads_the_named_unit_at_head()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 52, """
            {{ file.units("schema.sql") }}
            {{ file.unit("schema.sql", "statement 2") }}
            """);
        world.Host.FileContents[("base", "schema.sql")] = "SELECT 'base';";
        world.Host.FileContents[("head", "schema.sql")] = """
            SELECT 'only metadata; for the first statement';
            /* comment; /* nested; */ still a comment; */
            DO $body$ BEGIN PERFORM 1; END; $body$;
            SELECT 'third statement';
            """;

        var (request, _) = await world.VerifyAsync();

        var context = request.Inputs.Single(input => input.Name == "review-context").Body;
        context.ShouldContain("[schema.sql:1-1 statement statement 1]");
        context.ShouldContain("[schema.sql:2-3 statement statement 2]");
        context.ShouldContain("[schema.sql:4-4 statement statement 3]");
        context.ShouldContain("BEGIN PERFORM 1; END;");
        context.ShouldNotContain("only metadata");
        context.ShouldNotContain("third statement");
        ReviewSqlUnitSpans.Split("SELECT 'unclosed;", CancellationToken.None).ShouldBeEmpty();
    }

    [Test]
    [Arguments(true, true, "decision-model:context-relevance")]
    [Arguments(false, true, "heuristic")]
    [Arguments(false, false, null)]
    public async Task Verify_uses_the_first_scorer_with_complete_answers(bool complete, bool heuristicFallback, string? scorer)
    {
        var decisions = new ScriptedDecisions().Yes("unit_0", 0.95);
        if (complete)
            decisions.Yes("unit_1", 0.1).Yes("unit_2", 0.5).Yes("unit_3", 0.8);
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 100, decisions: decisions,
            scorers: heuristicFallback
                ? [new() { Kind = ReviewContextScorerKind.DecisionModel }, new()]
                : [new() { Kind = ReviewContextScorerKind.DecisionModel }]);
        world.Host.FileContents[("head", "Lease.cs")] = "class Lease {\n    void Release() { Unlock(); }\n}";
        world.Host.FileContents[("head", "Caller.cs")] = "Fallback evidence";

        var (request, output) = await world.VerifyAsync();
        var relevance = decisions.Requests.Single();
        relevance.State.ShouldContain("Release timing");
        relevance.State.ShouldNotContain("Fallback evidence");
        relevance.Questions[0].Instructions.ShouldContain("Fallback evidence");
        (output.ContextSelections?.Single().Scorer).ShouldBe(scorer);
        request.Inputs.Any(input => input.Name == "diff").ShouldBe(scorer is null);
        if (complete)
        {
            var units = output.ContextSelections.ShouldNotBeNull().Single().Units;
            units[0].Name.ShouldBe("Lease.Release");
            units[1].Path.ShouldBe("Caller.cs");
            units[1].Score.ShouldBe(950);
        }
    }

    [Test]
    public async Task Oversized_anchor_is_windowed_around_the_finding_line()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 25);
        world.Host.FileContents[("head", "Lease.cs")] =
            "class Lease { void Release() { /* " + new string('a', 150) + " */\nUnlock();\n/* " + new string('b', 150) + " */ } }";

        var (request, output) = await world.VerifyAsync();
        var context = request.Inputs.Single(input => input.Name == "head-context.C1").Body;
        context.Length.ShouldBeLessThanOrEqualTo(100);
        context.ShouldContain("Unlock();");
        var anchor = output.ContextSelections.ShouldNotBeNull().Single().Units.Single();
        anchor.Anchor.ShouldBeTrue();
        anchor.StartLine.ShouldBeLessThanOrEqualTo(2);
        anchor.EndLine.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Test]
    [Arguments(ReviewVerifyContextMode.Diff, true)]
    [Arguments(ReviewVerifyContextMode.Units, false)]
    public async Task Diff_is_used_in_diff_mode_or_when_the_anchor_file_is_unavailable(ReviewVerifyContextMode mode, bool hasFile)
    {
        using var world = new VerifyWorld(mode, 100);
        if (hasFile)
            world.Host.FileContents[("head", "Lease.cs")] = "class Lease {\n    void Release() { Unlock(); }\n}";

        var (request, output) = await world.VerifyAsync();
        request.Inputs.Single(input => input.Name == "diff").Body.ShouldContain("+ Unlock();");
        request.Inputs.Single(input => input.Name == "findings").Body.ShouldContain("+ finding hunk");
        output.ContextSelections.ShouldBeNull();
        output.Verified.ShouldBeTrue();
    }

    [Test]
    public async Task Verify_uses_the_base_template_instead_of_instance_or_head_and_keeps_findings()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 52, "Instance template");
        world.Host.FileContents[("base", ".antiphon/review/prompts/verify.tpl")] = "Pinned context: {{ repo.readme() }}";
        world.Host.FileContents[("head", ".antiphon/review/prompts/verify.tpl")] = "Head template";
        world.Host.FileContents[("base", "README.md")] = "Evidence\n{{run.round}}";

        var (request, output) = await world.VerifyAsync();

        request.Inputs.Select(input => input.Name).ShouldBe(["findings", "review-context"]);
        request.Inputs[0].Body.ShouldContain("+ finding hunk");
        request.Inputs[1].Body.ShouldBe("Pinned context: " + ReviewStateTemplate.Untrusted("Evidence\n{{run.round}}", 100));
        output.Verified.ShouldBeTrue();
    }

    [Test]
    public async Task Template_reads_pinned_file_versions_and_reuses_head_content_for_line_context()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 52, """
            {{ file.base("src/Lease,One.cs") }}
            {{ file.head("src/Lease,One.cs") }}
            {{ file.around("src/Lease,One.cs", 2, 0) }}
            """);
        world.Host.FileContents[("base", "src/Lease,One.cs")] = "base body";
        world.Host.FileContents[("head", "src/Lease,One.cs")] = "first\r\nanchor {{run.round}}\r\nlast";
        world.Host.FileContents[("moved", "src/Lease,One.cs")] = "moved body";
        var reads = 0;
        world.Host.ReadFailure = path =>
        {
            if (path == "src/Lease,One.cs")
                reads++;
            return null;
        };

        var (request, _) = await world.VerifyAsync();

        var context = request.Inputs.Single(input => input.Name == "review-context").Body;
        context.ShouldContain(ReviewStateTemplate.Untrusted("base body", 100));
        context.ShouldContain(ReviewStateTemplate.Untrusted("first\r\nanchor {{run.round}}\r\nlast", 100));
        context.ShouldContain(ReviewStateTemplate.Untrusted("anchor {{run.round}}" + Environment.NewLine, 100));
        context.ShouldNotContain("moved body");
        reads.ShouldBe(2);
    }

    [Test]
    [Arguments("""{{ file.head("src/../Lease.cs") }}""")]
    [Arguments("""{{ file.around("Lease.cs", 0, 2) }}""")]
    [Arguments("""{{ diff.since("HEAD~1") }}""")]
    public async Task Template_rejects_invalid_call_arguments(string template)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 52, template);

        await Should.ThrowAsync<FormatException>(() => world.RunVerifyAsync());
        world.Model.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task Template_uses_the_requested_diff_and_quotes_threads()
    {
        const string commit = "0123456789abcdef0123456789abcdef01234567";
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 52,
            $$$"""{{ diff.since("{{{commit}}}") }} {{ pr.threads.unresolved() }}""");
        world.PullRequest.Increments[commit] = ([],
            "diff --git a/Lease.cs b/Lease.cs\n--- a/Lease.cs\n+++ b/Lease.cs\n@@ -2 +2,2 @@\n  Release();\n+ RequestedDelta();\n");
        world.Host.Threads[1] =
        [
            new("one", false, false, "Lease.cs", 2, [new("1", "author", "check\n{{run.round}}", DateTime.UnixEpoch, null)]),
            new("two", true, false, "Lease.cs", 3, [new("2", "author", "resolved thread", DateTime.UnixEpoch, null)]),
        ];

        var (request, _) = await world.VerifyAsync();

        var context = request.Inputs.Single(input => input.Name == "review-context").Body;
        context.ShouldContain("RequestedDelta();");
        context.ShouldNotContain("Unlock();");
        context.ShouldContain(ReviewStateTemplate.Untrusted("Lease.cs:2 author: check\n{{run.round}}", 100));
        context.ShouldNotContain("resolved thread");
    }

    [Test]
    public async Task Template_filters_diff_context_and_uses_optional_host_evidence()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 52, """
            {{ diff.base({"context":0,"hunks_only":true,"files":["*.cs"],"order":"path"}) }}
            {{ repo.languages() }} {{ pr.checks() }}
            """);
        world.Host.TemplateEvidence = (_, kind, sha) => kind == CodeHostTemplateEvidence.Languages && sha == "head"
            ? ["C#: 2000"] : null;

        var (request, _) = await world.VerifyAsync();
        var context = request.Inputs.Single(input => input.Name == "review-context").Body;
        context.ShouldContain("Unlock();");
        context.ShouldNotContain("Release();");
        context.ShouldNotContain("diff --git");
        context.ShouldContain("C#: 2000");
        context.ShouldContain("(unavailable)");
    }

    [Test]
    public async Task Template_omits_the_declared_low_priority_section_before_the_higher_priority_section()
    {
        var template = string.Concat(Enumerable.Repeat("{{low}}", 13)) + "{{high}}";
        var sections = new Dictionary<string, Func<CancellationToken, Task<string>>>
        {
            ["low"] = _ => Task.FromResult(new string('L', 20_000)),
            ["high"] = _ => Task.FromResult("retained"),
        };
        var truncated = new List<string>();
        var (rendered, sizes) = await ReviewStateTemplate.RenderAsync(template, sections, CancellationToken.None,
            truncationPriority: ["low", "high"], onTruncated: truncated.Add);

        rendered.ShouldEndWith("retained");
        truncated.ShouldBe(["low"]);
        sizes["low"].ShouldBeLessThan(20_000);
    }

    [Test]
    public async Task Template_lists_pinned_files_and_renders_commit_and_thread_evidence()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 52, """
            {{ files.matching("src/**/*.cs") }} {{ files.related("lease") }} {{ pr.commits() }} {{ diff.commits() }}
            {{ pr.threads.by("antiphon") }}
            """);
        world.Host.FileContents[("head", "src/Lease.cs")] = "";
        world.Host.FileContents[("moved", "src/Unreviewed.cs")] = "";
        world.Host.FileContents[("head", "src/readme.md")] = "";
        world.Host.FileContents[("head", "support/Helper.cs")] = "";
        world.Host.FileContents[("base", ".antiphon/review/checks/lease.md")] = """
            ---
            id: lease
            title: Lease
            severity: major
            relatedFiles: ['support/**/*.cs']
            ---
            # @model: Check
            Check the release timing.
            """;
        world.PullRequest.Commits.Add(new("head", ["base"], "Pinned commit message"));
        world.Host.PostingLogin = _ => "review-app[bot]";
        world.Host.Threads[1] =
        [
            new("one", false, false, "Lease.cs", 2, [new("1", "review-app[bot]", "bot thread", DateTime.UnixEpoch, null)]),
            new("two", false, false, "Lease.cs", 3, [new("2", "author", "author thread", DateTime.UnixEpoch, null)]),
        ];

        var (request, _) = await world.VerifyAsync();
        var context = request.Inputs.Single(input => input.Name == "review-context").Body;
        context.ShouldContain("src/Lease.cs");
        context.ShouldContain("support/Helper.cs");
        context.ShouldNotContain("Unreviewed.cs");
        context.ShouldNotContain("readme.md");
        context.ShouldContain("Pinned commit message");
        context.ShouldContain("Unlock();");
        context.ShouldContain("bot thread");
        context.ShouldNotContain("author thread");
    }

    [Test]
    public async Task Template_since_last_review_omits_patch_id_matches_after_a_rewrite()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 52, "{{ diff.since_last_review() }}");
        world.PreviousIteration = new ReviewIteration { Iteration = 0, BaseSha = "old-base", HeadSha = "old-head" };
        world.PullRequest.Commits.AddRange([
            new("old-head", ["old-base"], "Earlier change"),
            new("rewritten", ["base"], "Rewritten earlier change"),
            new("head", ["rewritten"], "New change"),
        ]);
        const string header = "diff --git a/Lease.cs b/Lease.cs\n--- a/Lease.cs\n+++ b/Lease.cs\n";
        world.PullRequest.Ranges[("old-base", "old-head")] = ([], header + "@@ -2 +2,2 @@\n  Release();\n+ AlreadyReviewed();\n");
        world.PullRequest.Ranges[("base", "rewritten")] = ([], header + "@@ -3 +3,2 @@\n  Release();\n+ AlreadyReviewed();\n");
        world.PullRequest.Ranges[("rewritten", "head")] = ([], header + "@@ -6 +6,2 @@\n  Release();\n+ NewEvidence();\n");

        var (request, _) = await world.VerifyAsync();
        var context = request.Inputs.Single(input => input.Name == "review-context").Body;
        context.ShouldContain("matched earlier ones by patch id");
        context.ShouldContain("NewEvidence();");
        context.ShouldNotContain("AlreadyReviewed();");
    }

    [Test]
    [Arguments(ReviewSeverity.Major, 0.30, "kept")]
    [Arguments(ReviewSeverity.Minor, 0.42, "summary-only")]
    public async Task Verify_preserves_a_factually_supported_stale_alert(ReviewSeverity severity, double worth, string outcome)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 200);
        world.Host.FileContents[("head", "Lease.cs")] = """
            class Alerts {
                void Schedule(int queuedCount) { queue.RunLater(() => PageIfUnhealthy(queuedCount)); }
            }
            """;
        world.Model.Probability = name => name == "facts_c1" ? 0.9 : worth;
        var candidate = new FindingCandidate("C1", "core", "lease", severity, 0.9, "Lease.cs", 2, null, true,
            "queue.RunLater", "Deferred alert uses stale counts", "The callback can page after recovery using the queued count.",
            null, [], null);

        var (request, output) = await world.VerifyAsync(candidate);

        request.Inputs.Single(input => input.Name == "head-context.C1").Body.ShouldContain("PageIfUnhealthy(queuedCount)");
        output.Kept.ShouldBe(["C1"]);
        output.Dropped.ShouldBeEmpty();
        output.Assessments.ShouldNotBeNull()["C1"].ShouldBe(new ReviewVerification(0.9, worth, "scripted evidence", "scripted evidence"));
        output.Decisions.ShouldNotBeNull().Single().Outcome.ShouldBe(outcome);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Verify_scores_later_answers_and_reports_missing_facts(bool includeSecondPair)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100);
        var walk = world.CreateWalk(secondFinding: true);
        var firstPair = $"""
            @abf 1 decision-response/1.0
            === response verify-{walk.Run.Id:N}-1
            === answer facts_c1
            value: 0.9
            confidence: 0.8
            === answer worth_c1
            value: 0.8
            confidence: 0.8
            === end
            """;
        const string secondPair = """
            === answer facts_c2
            value: 0.1
            confidence: 0.8
            === answer worth_c2
            value: 0.8
            confidence: 0.8
            === end
            """;
        var answer = includeSecondPair ? firstPair + "\n\n" + secondPair : firstPair;
        world.Model.Prompted = (_, options, _) => Task.FromResult<CompletionResult?>(new(
            answer, new DecisionUsage(10, 10), 0m, "actual", new DecisionServedBy(options.ProviderId, "Http", "fixture")));

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);

        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        output.Verified.ShouldBe(includeSecondPair);
        output.Decisions.ShouldNotBeNull().Select(decision => decision.Outcome)
            .ShouldBe(["kept", includeSecondPair ? "dropped" : "unverified"]);
        if (includeSecondPair)
        {
            output.Kept.ShouldBe(["C1"]);
            output.Assessments.ShouldNotBeNull()["C2"].ShouldBe(new ReviewVerification(0.1, 0.8, null, null));
            result.Degraded.ShouldBeNull();
        }
        else
        {
            output.Kept.ShouldBe(["C1", "C2"]);
            result.Degraded.ShouldBe("Verifier answered 1 of 2 findings");
            result.Summary.ShouldContain(result.Degraded!);
        }
    }

    [Test]
    public async Task Verify_without_a_chain_records_pass_through_as_unverified_for_evals()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, configureChain: false);

        var output = await world.RunVerifyAsync();

        world.Model.Requests.ShouldBeEmpty();
        output.Verified.ShouldBeFalse();
        output.Kept.ShouldBe(["C1"]);
        output.Decisions.ShouldNotBeNull().Single().ShouldBe(new VerifyDecision("Lease.cs", 2, "Release timing", "unverified"));
    }

    [Test]
    public async Task Ranked_template_pins_the_finding_and_applies_unit_filters()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, """
            {{ units.ranked("C1", 256, {"top":1,"path":"*.cs","kind":"member","tests":false,"pool":"changed-files"}) }}
            """);
        world.Host.FileContents[("head", "Lease.cs")] = "class Lease {\n void Release() { Unlock(); }\n void Unrelated() {}\n}";
        world.Host.FileContents[("head", "Caller.cs")] = "class Caller { void Unrelated() { Release(); } }";
        world.Host.FileContents[("base", "Lease.cs")] = "class Lease { void Stale() {} }";

        var (request, output) = await world.VerifyAsync();

        var context = request.Inputs.Single(input => input.Name == "review-context").Body;
        var ranked = output.ContextSelections.ShouldNotBeNull().Single();
        ranked.Scorer.ShouldBe("template-heuristic");
        ranked.Units.Single().Anchor.ShouldBeTrue();
        context.ShouldContain("Lease.Release");
        context.ShouldContain("finding hunk");
        context.ShouldContain("score=");
        context.ShouldNotContain("Unrelated");
        context.ShouldNotContain("Stale");
        context.Length.ShouldBeLessThanOrEqualTo(256 * 4);
    }

    [Test]
    [Arguments("pkg/lease.py", "def release():\n    from . import helper as evidence\n    return evidence.open()",
        "pkg/helper.py", "def open():\n    return 3", "tests/test_lease.py", 3, "function", "release")]
    [Arguments("src/lease.c", "#include \"../include/witness.h\"\nint release(void) { return 3; }",
        "include/witness.h", "int exported(void);", "tests/lease_test.c", 2, "function", "release")]
    [Arguments("src/lease.cpp", "#include <external/witness.h>\nint release() { return 3; }",
        "include/external/witness.h", "int exported();", "tests/lease_test.cpp", 2, "function", "release")]
    [Arguments("src/Lease.cs", "using Other.Components;\nclass Lease {\n void Release() {}\n}",
        "lib/Component.cs", "namespace Other.Components; class Component {}", "tests/LeaseTests.cs", 3, "member", "Lease.Release")]
    public async Task Ranked_template_uses_language_units_and_discovers_related_files(
        string seed, string seedText, string imported, string importedText, string paired, int line, string kind, string name)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100,
            """{{ units.ranked("C1", 1000, {"pool":"changed+related"}) }}""", extraPath: seed, treeSitterEnabled: true);
        world.Host.FileContents[("head", seed)] = seedText;
        world.Host.FileContents[("head", imported)] = importedText;
        world.Host.FileContents[("head", paired)] = "paired evidence";
        world.Host.FileContents[("head", "lib/Unrelated.cs")] = "namespace Irrelevant; class Unrelated {}";
        world.Host.FileContents[("base", "lib/Old.cs")] = "namespace Other.Components; class Old {}";
        var reads = 0;
        world.Host.ReadFailure = path => { if (path == imported) reads++; return null; };
        var candidate = new FindingCandidate("C1", "core", "lease", ReviewSeverity.Major, 0.9, seed, line,
            null, true, "release", "Release timing", "The lease releases early.", null, [], "+ finding hunk");
        var walk = world.CreateWalk(candidate);
        var scope = await walk.ScopeAsync(CancellationToken.None);

        var first = await walk.RelatedPathsAsync(["lease"], CancellationToken.None, scope, seed);
        var second = await walk.RelatedPathsAsync(["lease"], CancellationToken.None, scope, seed);

        first.ShouldContain(imported);
        first.ShouldContain(paired);
        first.ShouldNotContain("lib/Unrelated.cs");
        first.ShouldNotContain("lib/Old.cs");
        second.ShouldBe(first);
        reads.ShouldBe(1);

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);
        var ranked = result.Output.ShouldBeOfType<VerifyOutput>().ContextSelections.ShouldNotBeNull().Single().Units;
        var firstUnit = ranked.First();
        (firstUnit.Path, firstUnit.Kind, firstUnit.Name, firstUnit.Anchor).ShouldBe((seed, kind, name, true));
        ranked.ShouldContain(unit => unit.Path == imported);
        reads.ShouldBe(1);
    }

    [Test]
    [Arguments("yaml", "enabled: false", "key", "enabled")]
    [Arguments("json", "{\"enabled\": false}", "key", "enabled")]
    [Arguments("md", "# Enabled\nDisabled by default.", "heading", "Enabled")]
    [Arguments("sql", "SELECT enabled FROM config;", "statement", "statement 1")]
    public async Task Ranked_template_uses_text_splitters_and_declared_related_globs(
        string extension, string content, string kind, string name)
    {
        var seed = $"config.{extension}";
        var support = $"support/defaults.{extension}";
        var template = "{{ units.ranked(\"C1\", 400, {\"kind\":\"" + kind + "\",\"pool\":\"changed+related\"}) }}";
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, template, extraPath: seed);
        world.Host.FileContents[("head", seed)] = content;
        world.Host.FileContents[("head", support)] = content;
        world.Host.FileContents[("base", ".antiphon/review/checks/lease.md")] = $"""
            ---
            id: lease
            title: Lease
            severity: major
            relatedFiles: ['support/*.{extension}']
            ---
            # @model: Check
            Check configuration.
            """;
        var candidate = new FindingCandidate("C1", "core", "lease", ReviewSeverity.Major, 0.9, seed, 1,
            null, true, "enabled", "Configuration", "Check the default.", null, [], null);

        var (_, output) = await world.VerifyAsync(candidate);

        var units = output.ContextSelections.ShouldNotBeNull().Single().Units;
        (units[0].Path, units[0].Kind, units[0].Name, units[0].Anchor).ShouldBe((seed, kind, name, true));
        units.ShouldContain(unit => unit.Path == support && unit.Kind == kind);
    }

    [Test]
    [Arguments(ReviewPackContextMode.Diff)]
    [Arguments(ReviewPackContextMode.UnitsPerCheck)]
    public async Task Reviewer_packs_use_the_grouping_mode_and_isolate_ranked_evidence(ReviewPackContextMode mode)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, packMode: mode);
        world.Host.FileContents[("head", "Lease.cs")] = "class Lease { void ReleaseLease() {} }";
        world.Host.FileContents[("head", "Caller.cs")] = "class Caller { void SaveCaller() {} }";
        world.Host.FileContents[("head", "lib/LeaseEvidence.cs")] = "class LeaseEvidence { void Audit() { ReleaseLease(); } }";
        foreach (var (id, path) in new[] { ("lease", "Lease.cs"), ("caller", "Caller.cs") })
            world.Host.FileContents[("base", $".antiphon/review/checks/{id}.md")] = $"""
                ---
                id: {id}
                title: Check {id}
                severity: major
                triggers:
                  globs: [{path}]
                ---
                # @model: Check
                Inspect {id} evidence.
                """;

        var walk = world.CreateWalk();
        var selectNode = walk.Workflow.Nodes.Single(node => node.Run == ReviewWorkflowSteps.SelectChecks);
        walk.Run.Nodes.Add(new ReviewNodeExecution
        {
            NodeId = selectNode.Id, Status = ReviewNodeStatus.Succeeded, Iteration = 1, Sequence = 2,
            OutputJson = ReviewWalk.ToJson(new SelectOutput("fixture", [],
                [new("lease", "lease", "", ReviewSeverity.Major, null, true, ""),
                 new("caller", "caller", "", ReviewSeverity.Major, null, true, "")])),
        });

        var groupNode = walk.Workflow.Nodes.Single(node => node.Run == ReviewWorkflowSteps.GroupChecks);
        var groups = (await ReviewSelectionSteps.GroupChecksAsync(walk, groupNode, new(), CancellationToken.None))
            .Output.ShouldBeOfType<GroupOutput>();
        groups.PackMode.ShouldBe(mode);
        var checks = (await walk.ChecksAsync(CancellationToken.None)).Checks.ToDictionary(check => check.Id);
        var perCheck = mode == ReviewPackContextMode.UnitsPerCheck;
        var scope = perCheck ? await walk.ScopeAsync(CancellationToken.None) : null;
        groups.Groups.Count.ShouldBe(perCheck ? 2 : 1);

        foreach (var group in groups.Groups)
        {
            var (content, reference) = await ReviewSelectionSteps.ComposePackAsync(walk, group, checks, "shared\n", [],
                "policy", scope, 256, CancellationToken.None);
            if (perCheck)
            {
                var lease = group.CheckIds.Single() == "lease";
                content.ShouldContain(lease ? "ReleaseLease" : "SaveCaller");
                content.ShouldNotContain(lease ? "SaveCaller" : "ReleaseLease");
                content.ShouldNotContain(lease ? "## Check caller" : "## Check lease");
                reference.Units.ShouldNotBeNull().Any(unit => unit.Path == "lib/LeaseEvidence.cs").ShouldBe(lease);
                var evidence = reference.Spans!.Single(span => span.Source == "check-context");
                evidence.Length.ShouldBeLessThanOrEqualTo(256 * 4);
                ReviewPromptArtifacts.Private(evidence.Source).ShouldBeTrue();
            }
            else
            {
                content.ShouldContain("## Check lease");
                content.ShouldContain("## Check caller");
                reference.Units.ShouldBeNull();
            }
        }

        var output = new PacksOutput("prefix", [], 0, 0) { Mode = mode };
        var run = new ReviewRun { Status = ReviewRunStatus.AwaitingFixes };
        var recorded = ReviewEvalArtifactReplay.PackMode([new()
            { OutputJson = ReviewWalk.ToJson(output), Status = ReviewNodeStatus.Succeeded }]);
        var state = ReviewEvalArtifactReplay.Project(run, [], [], [], 0, recorded);
        ReviewEvals.Score(new ReviewEvalCase { Name = "pack-mode" }, state).PackMode.ShouldBe(mode.ToString());
    }

    private sealed class VerifyWorld : IDisposable
    {
        private readonly ServiceProvider _services;
        public ScriptedCompletions Model { get; } = new();
        public ScriptedCodeHost Host { get; } = new();
        public ScriptedPr PullRequest { get; }
        public ReviewIteration? PreviousIteration { get; set; }
        public ReviewCompletionSettings Completions { get; } = new();

        public VerifyWorld(ReviewVerifyContextMode mode, int budget, string? template = null,
            ScriptedDecisions? decisions = null, ReviewContextScorerSettings[]? scorers = null,
            ReviewContextPool pool = ReviewContextPool.ChangedFiles, bool configureChain = true, string extraPath = "Noise.cs",
            bool treeSitterEnabled = false, ReviewPackContextMode packMode = ReviewPackContextMode.Diff,
            string[]? verifierChain = null, bool stopOnVerifierFailure = false)
        {
            Host.Capabilities = Host.Capabilities with { CanReadFiles = true };
            PullRequest = Host.Open(1, "Title", "author", "base", "moved",
                [new("Lease.cs", CodeHostFileStatus.Modified, 1, 0), new("Caller.cs", CodeHostFileStatus.Modified, 1, 0),
                 new(extraPath, CodeHostFileStatus.Modified, 1, 0)],
                "diff --git a/Lease.cs b/Lease.cs\n--- a/Lease.cs\n+++ b/Lease.cs\n@@ -2 +2,2 @@\n  Release();\n+ Unlock();\n");
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            Completions.Providers["fake"] = new() { Dialect = "scripted" };
            if (configureChain)
                Completions.Chains["completions-cheap"] = [new() { Provider = "fake" }];
            if (verifierChain is not null)
            {
                Completions.Providers["cheap"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat, Model = "cheap-requested" };
                Completions.Providers["strong"] = new() { Dialect = ReviewCompletionDialects.Delegation, Model = "strong-requested" };
                Completions.Chains["completions-cheap"] = verifierChain.Select(provider =>
                    new ReviewDecisionChainEntry { Provider = provider, Transport = provider == "cheap" ? "Http" : "Seat" }).ToList();
            }
            var decisionSettings = new ReviewDecisionSettings
            {
                StateTemplates = template is null ? new() : new() { ["verify"] = template },
            };
            decisionSettings.Providers["fake"] = new() { Dialect = "scripted" };
            decisionSettings.Chains["context-relevance"] = [new() { Provider = "fake" }];

            var policy = new ReviewPolicySettings();
            if (stopOnVerifierFailure)
                policy.OnFailure["verify"] = "stop";
            var services = new ServiceCollection()
                .AddSingleton(new CompletionChain([new VerifierAdapter(Model)], Options.Create(Completions),
                    NullLogger<CompletionChain>.Instance, time: new FakeTimeProvider(VerifierStart)))
                .AddSingleton(Options.Create(decisionSettings))
                .AddSingleton(new DecisionChain([decisions ?? new ScriptedDecisions()], Options.Create(decisionSettings),
                    TimeProvider.System, NullLogger<DecisionChain>.Instance))
                .AddSingleton(Options.Create(policy))
                .AddSingleton(new ReviewCheckCatalogue(Options.Create(new ReviewSettings { IncludeSeeds = false }),
                    NullLogger<ReviewCheckCatalogue>.Instance))
                .AddSingleton(Options.Create(new ReviewContextSelectionSettings
                    { Verify = new() { Mode = mode, BudgetTokens = budget, Scorers = scorers ?? [], Pool = pool },
                      Packs = new() { Mode = packMode, BudgetTokens = 256 } }))
                .AddSingleton(new CodeHostRouter([Host], Options.Create(hosts)))
                .AddSingleton<IReviewUnitSplitter, ReviewCSharpUnitSplitter>()
                .AddSingleton<IReviewUnitSplitter, ReviewTextUnitSplitter>();
            if (treeSitterEnabled)
                services.AddSingleton<IReviewUnitSplitter, Antiphon.Review.Splitters.TreeSitter.TreeSitterReviewUnitSplitter>();
            _services = services.BuildServiceProvider();
        }

        public async Task<(CompletionRequest Request, VerifyOutput Output)> VerifyAsync(FindingCandidate? candidate = null)
        {
            var output = await RunVerifyAsync(candidate);
            return (Model.Requests.Single(), output);
        }

        public async Task<VerifyOutput> RunVerifyAsync(FindingCandidate? candidate = null)
        {
            var walk = CreateWalk(candidate);
            var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);
            return result.Output.ShouldBeOfType<VerifyOutput>();
        }

        public ReviewWalk CreateWalk(FindingCandidate? candidate = null, bool secondFinding = false, Guid? runId = null)
        {
            var workflow = ReviewWorkflowYaml.LoadDefault();
            candidate ??= new FindingCandidate("C1", "core", "lease", ReviewSeverity.Major, 0.9, "Lease.cs", 2, null, true,
                "Unlock()", "Release timing", "Release runs too early.", null, [], "+ finding hunk");
            var collate = new ReviewNodeExecution
            {
                NodeId = workflow.Nodes.Single(node => node.Run == ReviewWorkflowSteps.CollateFindings).Id,
                Sequence = 1, Iteration = 1, Status = ReviewNodeStatus.Succeeded,
                OutputJson = ReviewWalk.ToJson(new CollateOutput(secondFinding
                    ? [candidate, candidate with { Cid = "C2", Line = 3 }] : [candidate], [], [])),
            };
            var run = new ReviewRun
            {
                Nodes = [collate],
                Iterations = PreviousIteration is { } previous ? [previous] : [],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = "base", HeadSha = "moved" },
            };
            if (runId is { } id)
                run.Id = id;
            return new ReviewWalk(_services, null!, run, new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head" },
                workflow, TimeProvider.System);
        }

        public void Dispose() => _services.Dispose();
    }

    private sealed class VerifierAdapter(ScriptedCompletions model) : ICompletionModel
    {
        public bool Serves(string dialect) => model.Serves(dialect)
            || dialect is ReviewCompletionDialects.OpenAiChat or ReviewCompletionDialects.Delegation;

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct) =>
            model.CompleteAsync(request, options, ct);
    }
}
