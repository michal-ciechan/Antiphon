using System.Globalization;
using System.Net;
using System.Reflection;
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
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public class ReviewVerifyUnitsTests
{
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

    /// <summary>LiteLLM's 400 when jev's System One input is over the model's limit (GitHub #168).</summary>
    private const string JevTooLarge =
        """{"error":{"message":"litellm.BadRequestError: TypesafeException - {\"detail\":{\"error_type\":\"max_tokens_exceeded\"}}","type":null,"param":null,"code":"400"}}""";

    /// <summary>
    /// GitHub #168: the model rejects every batch over its token limit; the scorer halves the batch until each half fits and
    /// keeps every score, so the model's ranking is used and nothing falls back.
    /// </summary>
    [Test]
    public async Task A_token_oversized_batch_is_halved_until_it_fits_and_every_score_is_kept()
    {
        var jev = new TokenLimitedJev(maxTokens: 400);
        using var world = JevWorld(jev);
        SeedUnits(world);

        var (_, output) = await world.VerifyAsync();

        jev.Calls[0].Rejected.ShouldBeTrue("the first batch holds every unit and is over the limit");
        jev.Calls.Where(call => !call.Rejected).Sum(call => call.Questions).ShouldBe(jev.Calls[0].Questions);
        var selection = output.ContextSelections.ShouldNotBeNull().Single();
        selection.Scorer.ShouldBe("decision-model:context-relevance");
        selection.Fallback.ShouldBeNull();
        selection.UnscoredUnits.ShouldBeNull();
        selection.Units.ShouldAllBe(unit => unit.Unscored == null && unit.Score >= 500);
    }

    /// <summary>
    /// GitHub #168: a unit too large for the model even as one question stays unscored (ranked last, by the heuristic); every
    /// other unit keeps its model score. The node summary and the trace name the scorer and why a unit was unscored.
    /// </summary>
    [Test]
    public async Task A_unit_too_large_even_alone_stays_unscored_and_every_other_score_is_kept()
    {
        var jev = new TokenLimitedJev(maxTokens: 400);
        using var world = JevWorld(jev);
        SeedUnits(world, huge: new string('h', 3_000));
        var walk = world.CreateWalk();

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);

        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        var selection = output.ContextSelections.ShouldNotBeNull().Single();
        selection.Scorer.ShouldBe("decision-model:context-relevance");
        selection.UnscoredUnits.ShouldBe(1);
        var huge = selection.Units.Single(unit => unit.Name.EndsWith("Huge", StringComparison.Ordinal));
        huge.Unscored.ShouldBe(true);
        selection.Units[^1].ShouldBe(huge, "an unscored unit ranks after every scored one");
        selection.Units.Where(unit => unit != huge).ShouldAllBe(unit => unit.Unscored == null && unit.Score >= 500);
        jev.Calls.Count(call => call is { Questions: 1, Rejected: true }).ShouldBe(1);
        selection.Fallback.ShouldNotBeNull().ShouldContain("left 1 of");
        selection.Fallback.ShouldContain("max_tokens_exceeded");
        result.Summary.ShouldContain("ranked by decision-model:context-relevance (1)");
        result.Summary.ShouldContain("C1: decision-model:context-relevance left 1 of");
        result.Summary.ShouldContain("max_tokens_exceeded");

        walk.Run.Nodes.Add(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), NodeId = "verify", Status = ReviewNodeStatus.Succeeded, Iteration = 1, Sequence = 2,
            Summary = result.Summary, OutputJson = ReviewWalk.ToJson(output),
        });
        var verifySpan = ReviewTraceMapper.Map(walk.Run, DateTime.UtcNow).Spans.Single(s => s.Name == "verify");
        var attributes = verifySpan.Attributes.ToDictionary(attribute => attribute.Key, attribute => attribute.Value);
        attributes["antiphon.context.scorers"].ShouldBeOfType<string[]>().ShouldBe(["C1=decision-model:context-relevance"]);
        attributes["antiphon.context.fallbacks"].ShouldBeOfType<string[]>().ShouldHaveSingleItem().ShouldContain("max_tokens_exceeded");
        attributes["antiphon.context.unscored_units"].ShouldBe(1L);
    }

    /// <summary>
    /// GitHub #168 (the issue's run): when the model scores nothing, the next scorer ranks and the selection and the summary say
    /// why the model ranking was abandoned.
    /// </summary>
    [Test]
    public async Task A_model_scorer_that_scores_nothing_falls_back_to_the_heuristic_and_says_why()
    {
        var jev = new TokenLimitedJev(maxTokens: 10);
        using var world = JevWorld(jev, heuristicFallback: true);
        SeedUnits(world);
        var walk = world.CreateWalk();

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);

        var selection = result.Output.ShouldBeOfType<VerifyOutput>().ContextSelections.ShouldNotBeNull().Single();
        selection.Scorer.ShouldBe("heuristic");
        selection.Fallback.ShouldNotBeNull().ShouldStartWith("decision-model:context-relevance abandoned: too large even as one question");
        result.Summary.ShouldContain("ranked by heuristic (1); C1: decision-model:context-relevance abandoned");
        jev.Calls.ShouldAllBe(call => call.Rejected);
    }

    /// <summary>GitHub #168: with the provider's MaxInputTokens set, every batch is sized under it and none is rejected.</summary>
    [Test]
    public async Task Batches_are_budgeted_under_the_providers_max_input_tokens()
    {
        var jev = new TokenLimitedJev(maxTokens: 400);
        using var world = JevWorld(jev, maxInputTokens: 400);
        SeedUnits(world);

        var (_, output) = await world.VerifyAsync();

        jev.Calls.Count.ShouldBeGreaterThan(1);
        jev.Calls.ShouldAllBe(call => !call.Rejected);
        var selection = output.ContextSelections.ShouldNotBeNull().Single();
        selection.Scorer.ShouldBe("decision-model:context-relevance");
        selection.UnscoredUnits.ShouldBeNull();
    }

    [Test]
    [Arguments(413, null, true)]
    [Arguments(400, JevTooLarge, true)]
    [Arguments(400, """{"error":{"message":"This model's maximum context length is 8192 tokens"}}""", true)]
    [Arguments(400, """{"error":{"message":"Invalid Decisions request: questions"}}""", false)]
    [Arguments(401, JevTooLarge, false)]
    public async Task Too_large_rejections_are_told_from_other_rejections(int status, string? body, bool tooLarge)
    {
        DecisionTooLarge.Is(status, body).ShouldBe(tooLarge);
        if (body is null)
            return;
        using var http = new HttpClient(new StubHandler(_ => Json((HttpStatusCode)status, body)));
        var settings = new ReviewDecisionSettings();
        settings.Providers["jev"] = new() { Dialect = JevDialects.LiteLlmSystemOne, BaseUrl = "https://jev.example", Model = "jev-latest", ApiKey = "key-jev" };
        var client = new JevSystemOneClient(http, Options.Create(settings));

        var failure = await Should.ThrowAsync<DecisionProviderException>(() => client.DecideAsync(
            new("state", [DecisionQuestion.Noul("unit_0", "relevant?")]), new DecisionOptions("jev"), CancellationToken.None));

        failure.Kind.ShouldBe(tooLarge ? DecisionFailureKind.TooLarge : DecisionFailureKind.Rejected);
        failure.Message.ShouldNotContain("TypesafeException");
    }

    private static VerifyWorld JevWorld(TokenLimitedJev jev, int? maxInputTokens = null, bool heuristicFallback = false) =>
        new(ReviewVerifyContextMode.Units, 4_000,
            scorers: heuristicFallback
                ? [new() { Kind = ReviewContextScorerKind.DecisionModel }, new()]
                : [new() { Kind = ReviewContextScorerKind.DecisionModel }],
            decisionModel: options => new JevSystemOneClient(new HttpClient(jev), options),
            configureDecisions: settings => settings.Providers["fake"] = new ReviewDecisionProvider
            {
                Dialect = JevDialects.LiteLlmSystemOne, BaseUrl = "https://jev.example", Model = "jev-latest", ApiKey = "key-fake",
                MaxInputTokens = maxInputTokens,
            });

    /// <summary>About ten small members over the three changed files, and optionally one member far larger than the rest.</summary>
    private static void SeedUnits(VerifyWorld world, string? huge = null)
    {
        static string Member(string name, char fill) => $"    void {name}() {{ /* {new string(fill, 120)} */ }}\n";
        world.Host.FileContents[("head", "Lease.cs")] = "class Lease {\n    void Release() { Unlock(); }\n" + Member("Renew", 'r') + Member("Expire", 'e') + "}";
        world.Host.FileContents[("head", "Caller.cs")] = "class Caller {\n    void Save() { Release(); }\n" + Member("Load", 'l') + Member("Close", 'c') + "}";
        world.Host.FileContents[("head", "Noise.cs")] = "class Noise {\n" + Member("Spin", 's')
            + (huge is null ? Member("Idle", 'i') : $"    void Huge() {{ /* {huge} */ }}\n") + "}";
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    /// <summary>
    /// GitHub #168: a jev System One proxy that counts a request's tokens as its body length / 4 and answers one over its limit
    /// with LiteLLM's <c>max_tokens_exceeded</c> 400. Each answered unit's yes-probability is 0.5 plus its index / 100.
    /// </summary>
    private sealed class TokenLimitedJev(int maxTokens) : HttpMessageHandler
    {
        public List<(int Questions, int Tokens, bool Rejected)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var questions = JsonNode.Parse(body)!["questions"]!.AsObject();
            var tokens = body.Length / 4;
            var rejected = tokens > maxTokens;
            Calls.Add((questions.Count, tokens, rejected));
            if (rejected)
                return Json(HttpStatusCode.BadRequest, JevTooLarge);
            var answers = new JsonObject();
            foreach (var (name, _) in questions)
                answers[name] = new JsonObject
                {
                    ["type"] = "noul",
                    ["noul"] = 0.5 + int.Parse(name["unit_".Length..], CultureInfo.InvariantCulture) / 100.0,
                };
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["model"] = "jev-latest",
                ["answers"] = answers,
                ["usage"] = new JsonObject { ["input_tokens"] = tokens, ["output_tokens"] = 1 },
            }.ToJsonString());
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
            === response {ReviewReviewSteps.VerifyRequestId}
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

    /// <summary>
    /// GitHub #150: the verify prompt carries no run identity, so two runs with identical findings and context make one
    /// model call: the first stores one verify entry, the second is served from it as a hit. The run's correlation id is
    /// request metadata, never prompt text.
    /// </summary>
    [Test]
    public async Task Two_runs_with_identical_verify_inputs_store_one_cache_entry_and_the_second_is_a_hit()
    {
        var store = new ReviewModelCacheTests.MemoryStore();
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, cacheStore: store);
        var runs = new List<(Guid RunId, ReviewModelCacheOutcome? Outcome, VerifyOutput Output)>();
        for (var i = 0; i < 2; i++)
        {
            var walk = world.CreateWalk();
            var context = new ReviewModelCacheContext(walk.Run.Id, dryRun: false, null);
            NodeResult result;
            using (ReviewModelCacheScope.Enter(context))
                result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);
            await world.Cache!.CommitAsync(context, CancellationToken.None);
            runs.Add((walk.Run.Id, context.Summary(), result.Output.ShouldBeOfType<VerifyOutput>()));
        }

        runs[0].RunId.ShouldNotBe(runs[1].RunId);
        runs[0].Outcome!.Status.ShouldBe(ReviewModelCacheOutcome.Miss);
        runs[1].Outcome!.Status.ShouldBe(ReviewModelCacheOutcome.Hit);
        runs[1].Outcome!.Key.ShouldBe(runs[0].Outcome!.Key);
        var entry = store.Entries.Values.ShouldHaveSingleItem();
        entry.Hits.ShouldBe(1);
        runs.ShouldAllBe(run => run.Output.Verified && run.Output.Kept.SequenceEqual(new[] { "C1" }));
        var request = world.Model.Requests.ShouldHaveSingleItem("the second run's verify was served from the cache");
        request.CorrelationId.ShouldBe($"verify-{runs[0].RunId:N}-1");
        request.Instructions.ShouldNotContain(runs[0].RunId.ToString("N"));
        request.Instructions.ShouldContain($"request {ReviewReviewSteps.VerifyRequestId},");
    }

    /// <summary>
    /// GitHub #151: an unreadable verifier answer is a failed chain entry, so the next entry is asked and the finding is
    /// verified. The failed call keeps its cost and the reason; the answer trace names the entry that answered and the hand-off.
    /// </summary>
    [Test]
    public async Task An_unparseable_answer_falls_back_to_the_next_chain_entry()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, chain: ["fake", "strong"]);
        world.Model.Prompted = (_, options, _) => Task.FromResult<CompletionResult?>(options.ProviderId == "fake"
            ? new("Sure! Finding C1 looks real to me.", new DecisionUsage(10, 10), 0.0001m, "actual", new DecisionServedBy("fake", "Http", "cheap-1"))
            : null);
        var walk = world.CreateWalk();

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);

        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        output.Verified.ShouldBeTrue();
        output.Kept.ShouldBe(["C1"]);
        result.Degraded.ShouldBeNull();
        result.Summary.ShouldContain("answered by strong (1)");
        world.Model.Requests.Count.ShouldBe(2);
        var usage = result.Usage.ShouldNotBeNull();
        usage.Calls.Select(c => (c.Entry, c.Provider, c.Outcome)).ShouldBe([(0, "fake", "SchemaFailure"), (1, "strong", "ok")]);
        usage.Calls[0].Reason.ShouldNotBeNull().ShouldStartWith("not a decision-response/1.0");
        usage.CostUsd.ShouldBe(0.0011m);
        var facts = usage.AnswerTraces.Single(t => t.Question == "facts_c1");
        (facts.Provider, facts.Model, facts.Escalated, facts.Refused).ShouldBe(("strong", ScriptedCompletions.Model, true, false));
        var handOff = facts.Escalations.ShouldHaveSingleItem();
        (handOff.FromProvider, handOff.ToProvider).ShouldBe(("fake", "strong"));
        handOff.Reason.ShouldBe(usage.Calls[0].Reason);
    }

    /// <summary>
    /// GitHub #151: a partial answer is kept; only the findings it left unanswered are asked of the next entry, in a request
    /// that names only those findings.
    /// </summary>
    [Test]
    public async Task A_partial_answer_falls_back_for_the_unanswered_findings_only()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, chain: ["fake", "strong"]);
        var walk = world.CreateWalk(secondFinding: true);
        world.Model.Prompted = (_, options, _) => Task.FromResult<CompletionResult?>(options.ProviderId == "fake"
            ? new($"""
                @abf 1 decision-response/1.0
                === response {ReviewReviewSteps.VerifyRequestId}
                === answer facts_c1
                value: 0.9
                confidence: 0.8
                === answer worth_c1
                value: 0.8
                confidence: 0.8
                === end
                """, new DecisionUsage(10, 10), 0m, "actual", new DecisionServedBy("fake", "Http", "cheap-1"))
            : null);

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);

        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        output.Verified.ShouldBeTrue();
        output.Kept.ShouldBe(["C1", "C2"]);
        output.Decisions.ShouldNotBeNull().Select(d => d.Outcome).ShouldBe(["kept", "kept"]);
        result.Degraded.ShouldBeNull();
        var requests = world.Model.Requests.ToList();
        requests.Count.ShouldBe(2);
        requests[1].Instructions.ShouldContain("facts_c2");
        requests[1].Instructions.ShouldNotContain("facts_c1");
        var findings = requests[1].Inputs.Single(input => input.Name == "findings").Body;
        findings.ShouldStartWith("C2 [");
        findings.ShouldNotContain("C1 [");
        var usage = result.Usage.ShouldNotBeNull();
        usage.Calls.Select(c => (c.Entry, c.Provider, c.Outcome)).ShouldBe([(0, "fake", "ok"), (1, "strong", "ok")]);
        var first = usage.AnswerTraces.Single(t => t.Question == "facts_c1");
        (first.Provider, first.Escalated).ShouldBe(("fake", false));
        var second = usage.AnswerTraces.Single(t => t.Question == "facts_c2");
        (second.Provider, second.Escalated).ShouldBe(("strong", true));
        second.Escalations.ShouldHaveSingleItem().Reason.ShouldBe("gave no facts score for this finding");
        result.Summary.ShouldContain("answered by fake (1), strong (1)");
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
        // GitHub #390: each group carries its checks' prompt hashes, which its reviewer's cache key takes in place of the checks layer.
        foreach (var group in groups.Groups)
            group.CheckHashes.ShouldNotBeNull().ShouldBe(group.CheckIds.ToDictionary(id => id, id => checks[id].PromptHash));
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
        var state = ReviewEvalArtifactReplay.Project(run, [], [], [], 0, 0m, recorded);
        ReviewEvals.Score(new ReviewEvalCase { Name = "pack-mode" }, state).PackMode.ShouldBe(mode.ToString());
    }

    [Test]
    public async Task Ranked_template_asks_configured_context_relevance_chain()
    {
        var model = new RelevanceModel();
        using var world = RankedWorld(model, [DecisionModelScorer()]);
        SeedPinHeads(world);
        var walk = world.CreateWalk();

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);

        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        var ranked = output.ContextSelections.ShouldNotBeNull().Single();
        ranked.Scorer.ShouldBe("decision-model:context-relevance");
        model.Count.ShouldBeGreaterThan(0);
        model.Requests.ShouldContain(request => request.State.Contains("Release timing", StringComparison.Ordinal));
        ranked.Units.Count.ShouldBeGreaterThan(1);
        ranked.Units.ShouldAllBe(unit => unit.Score == 950);
        ranked.Units[0].Anchor.ShouldBeTrue();
        ranked.Fallback.ShouldBeNull();
        var questionCount = model.Requests.Sum(request => request.Questions.Count);
        var usage = result.Usage.ShouldNotBeNull();
        usage.InputTokens.ShouldBe(500 + 100L * questionCount);
        usage.OutputTokens.ShouldBe(50);
        usage.CostUsd.ShouldBe(0.001m + 0.0001m * questionCount);
        usage.Calls.Count(call => call.Chain == "context-relevance").ShouldBe(model.Count);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Ranked_template_skips_decision_calls_without_a_decision_model_scorer(bool heuristicOnly)
    {
        var model = new RelevanceModel();
        using var world = RankedWorld(model, heuristicOnly ? [HeuristicScorer()] : null);
        SeedPinHeads(world);

        var (_, output) = await world.VerifyAsync();

        output.ContextSelections.ShouldNotBeNull().Single().Scorer.ShouldBe("template-heuristic");
        model.Count.ShouldBe(0);
        model.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task Ranked_template_uses_heuristic_after_abandoned_decision_scorer()
    {
        await AssertAbandoned(RelevanceModel.Answer.Refuse, count => count.ShouldBeGreaterThan(0),
            fallback => fallback.ShouldContain("no readable score"));
        await AssertAbandoned(RelevanceModel.Answer.Timeout, count => count.ShouldBe(1),
            fallback => fallback.ShouldContain("timeout"));
    }

    [Test]
    public async Task Ranked_template_check_id_skips_the_decision_chain()
    {
        var model = new RelevanceModel();
        using var world = RankedWorld(model, [DecisionModelScorer()],
            """{{ units.ranked("lease", 256) }}""");
        SeedPinHeads(world);
        world.Host.FileContents[("base", ".antiphon/review/checks/lease.md")] = """
            ---
            id: lease
            title: Release timing
            severity: major
            ---
            # @model: Check
            Check the lease.
            """;

        var (request, output) = await world.VerifyAsync();

        model.Count.ShouldBe(0);
        model.Requests.ShouldBeEmpty();
        var body = request.Inputs.Single(input => input.Name == "review-context").Body;
        body.ShouldContain("score=");
        body.ShouldContain("Lease.Release");
        output.ContextSelections?.ShouldAllBe(selection => selection.Scorer == "template-heuristic");
    }

    [Test]
    public async Task Ranked_pack_evidence_stays_on_the_template_heuristic()
    {
        var model = new RelevanceModel();
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100,
            scorers: [DecisionModelScorer()], decisionModel: _ => model,
            packMode: ReviewPackContextMode.UnitsPerCheck);
        world.Host.FileContents[("head", "Lease.cs")] = "class Lease { void ReleaseLease() {} }";
        world.Host.FileContents[("base", ".antiphon/review/checks/lease.md")] = """
            ---
            id: lease
            title: Check lease
            severity: major
            triggers:
              globs: [Lease.cs]
            ---
            # @model: Check
            Inspect lease evidence.
            """;
        var walk = world.CreateWalk();
        var selectNode = walk.Workflow.Nodes.Single(node => node.Run == ReviewWorkflowSteps.SelectChecks);
        walk.Run.Nodes.Add(new ReviewNodeExecution
        {
            NodeId = selectNode.Id, Status = ReviewNodeStatus.Succeeded, Iteration = 1, Sequence = 2,
            OutputJson = ReviewWalk.ToJson(new SelectOutput("fixture", [],
                [new("lease", "lease", "", ReviewSeverity.Major, null, true, "")])),
        });
        var groupNode = walk.Workflow.Nodes.Single(node => node.Run == ReviewWorkflowSteps.GroupChecks);
        var groups = (await ReviewSelectionSteps.GroupChecksAsync(walk, groupNode, new(), CancellationToken.None))
            .Output.ShouldBeOfType<GroupOutput>();
        var checks = (await walk.ChecksAsync(CancellationToken.None)).Checks.ToDictionary(check => check.Id);
        var scope = await walk.ScopeAsync(CancellationToken.None);

        var (content, _) = await ReviewSelectionSteps.ComposePackAsync(walk, groups.Groups.Single(), checks, "shared\n", [],
            "policy", scope, 256, CancellationToken.None);

        model.Count.ShouldBe(0);
        content.ShouldContain("Ranked head units");
        content.ShouldContain("ReleaseLease");
    }

    [Test]
    public async Task Ranked_template_honours_the_caller_cancellation_token()
    {
        var model = new RelevanceModel();
        using var world = RankedWorld(model, [DecisionModelScorer()]);
        SeedPinHeads(world);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledWalk = world.CreateWalk();

        var thrown = await Should.ThrowAsync<Exception>(() =>
            ReviewReviewSteps.VerifyAsync(cancelledWalk, cancelledWalk.Workflow.Node("verify")!, new(), cancelled.Token));
        thrown.ShouldBeAssignableTo<OperationCanceledException>();
        thrown.ShouldNotBeOfType<TimeoutException>();

        var blocked = new RelevanceModel { Behavior = RelevanceModel.Answer.Block };
        using var blockedWorld = RankedWorld(blocked, [DecisionModelScorer()]);
        SeedPinHeads(blockedWorld);
        using var live = new CancellationTokenSource();
        var walk = blockedWorld.CreateWalk();
        var render = ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), live.Token);
        try
        {
            var enteredBudget = Task.Delay(TimeSpan.FromSeconds(30));
            var started = await Task.WhenAny(blocked.Entered.Task, render, enteredBudget);
            if (ReferenceEquals(started, enteredBudget))
                throw new TimeoutException("the scorer was not entered within 30s");
            if (!ReferenceEquals(started, blocked.Entered.Task))
                await render;
            live.Cancel();
            blocked.CallerToken.ShouldNotBeNull().IsCancellationRequested.ShouldBeTrue();
            blocked.ObservedCancellation.Task.IsCompleted.ShouldBeTrue();
            blocked.Release.TrySetResult();
            var inFlight = await Should.ThrowAsync<Exception>(() => render);
            inFlight.ShouldBeAssignableTo<OperationCanceledException>();
            inFlight.ShouldNotBeOfType<TimeoutException>();
        }
        finally
        {
            blocked.Release.TrySetResult();
        }
    }

    [Test]
    public async Task Ranked_template_slow_scorer_uses_the_heuristic_when_the_render_wait_ends()
    {
        var model = new RelevanceModel { Behavior = RelevanceModel.Answer.Block };
        using var world = RankedWorld(model, [DecisionModelScorer()]);
        SeedPinHeads(world);
        using var deadline = new CancellationTokenSource();
        var walk = world.CreateWalk();
        var usages = new List<NodeUsage>();
        var contexts = new List<ReviewFindingContext>();
        var render = ReviewStateTemplate.TryBuildAsync(walk, "verify", CancellationToken.None,
            findingContexts: contexts, usages: usages, renderDeadline: deadline.Token);
        try
        {
            var enteredBudget = Task.Delay(TimeSpan.FromSeconds(30));
            var started = await Task.WhenAny(model.Entered.Task, render, enteredBudget);
            if (ReferenceEquals(started, enteredBudget))
                throw new TimeoutException("the scorer was not entered within 30s");
            if (!ReferenceEquals(started, model.Entered.Task))
                await render;
            deadline.Cancel();
            var state = await render;

            state.ShouldContain("score=");
            state.ShouldContain("Release");
            state.ShouldNotContain("score=950");
            var ranked = contexts.ShouldHaveSingleItem();
            ranked.Scorer.ShouldBe("template-heuristic");
            ranked.Fallback.ShouldNotBeNull().ShouldContain("render deadline");
            model.CallerToken.ShouldNotBeNull().IsCancellationRequested.ShouldBeTrue();
            model.ObservedCancellation.Task.IsCompleted.ShouldBeTrue();
            usages.ShouldBeEmpty();

            model.Release.TrySetResult();
            await model.Completed.Task;
            usages.ShouldBeEmpty();
            ranked.Scorer.ShouldBe("template-heuristic");
            ranked.Fallback.ShouldNotBeNull().ShouldContain("render deadline");
            state.ShouldNotContain("score=950");
        }
        finally
        {
            model.Release.TrySetResult();
        }
    }

    [Test]
    public async Task Ranked_template_disposes_the_section_token_after_the_decision()
    {
        // Seam: CreateLinkedTokenSource registers one callback on the caller source until Dispose.
        // CancellationTokenSource does not publish that count. The witness reads _registrations.
        using (var caller = new CancellationTokenSource())
        {
            var model = new RelevanceModel();
            using var world = RankedWorld(model, [DecisionModelScorer()]);
            SeedPinHeads(world);
            var state = await ReviewStateTemplate.TryBuildAsync(world.CreateWalk(), "verify", caller.Token);

            LinkedRegistrations(caller).ShouldBe(0,
                "a finished units.ranked decision left its section token registered on the caller");
            state.ShouldContain("score=950");
        }

        using (var caller = new CancellationTokenSource())
        {
            var model = new RelevanceModel();
            using var world = RankedWorld(model, [DecisionModelScorer()], """{{ units.ranked("lease", 256) }}""");
            SeedPinHeads(world);
            world.Host.FileContents[("base", ".antiphon/review/checks/lease.md")] = """
                ---
                id: lease
                title: Release timing
                severity: major
                ---
                # @model: Check
                Check the lease.
                """;
            var state = await ReviewStateTemplate.TryBuildAsync(world.CreateWalk(), "verify", caller.Token);

            LinkedRegistrations(caller).ShouldBe(0,
                "a check-only units.ranked render left a section token registered on the caller");
            state.ShouldContain("score=");
            model.Count.ShouldBe(0);
        }

        using (var caller = new CancellationTokenSource())
        {
            var model = new RelevanceModel();
            using var world = RankedWorld(model, null);
            SeedPinHeads(world);
            var state = await ReviewStateTemplate.TryBuildAsync(world.CreateWalk(), "verify", caller.Token);

            LinkedRegistrations(caller).ShouldBe(0,
                "a heuristic units.ranked render left a section token registered on the caller");
            state.ShouldContain("score=");
            model.Count.ShouldBe(0);
        }

        var blocked = new RelevanceModel { Behavior = RelevanceModel.Answer.BlockLateRegister };
        using var blockedWorld = RankedWorld(blocked, [DecisionModelScorer()]);
        SeedPinHeads(blockedWorld);
        using var deadlineCaller = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        var usages = new List<NodeUsage>();
        var contexts = new List<ReviewFindingContext>();
        var render = ReviewStateTemplate.TryBuildAsync(blockedWorld.CreateWalk(), "verify", deadlineCaller.Token,
            findingContexts: contexts, usages: usages, renderDeadline: deadline.Token);
        try
        {
            var enteredBudget = Task.Delay(TimeSpan.FromSeconds(30));
            var started = await Task.WhenAny(blocked.Entered.Task, render, enteredBudget);
            if (ReferenceEquals(started, enteredBudget))
                throw new TimeoutException("the scorer was not entered within 30s");
            if (!ReferenceEquals(started, blocked.Entered.Task))
                await render;
            deadline.Cancel();
            var state = await render;

            state.ShouldNotContain("score=950");
            contexts.ShouldHaveSingleItem().Fallback.ShouldNotBeNull().ShouldContain("render deadline");
            usages.ShouldBeEmpty();
            LinkedRegistrations(deadlineCaller).ShouldBe(1);
            var captured = blocked.CallerToken.ShouldNotBeNull();
            captured.IsCancellationRequested.ShouldBeTrue();
            TokenSourceDisposed(captured).ShouldBeFalse();

            blocked.Release.TrySetResult();
            var observedBudget = Task.Delay(TimeSpan.FromSeconds(30));
            var observed = await Task.WhenAny(blocked.ObservedCancellation.Task, blocked.RegisterFailed.Task, observedBudget);
            if (ReferenceEquals(observed, observedBudget))
                throw new TimeoutException("the late registration did not observe the cancelled section token within 30s");
            ReferenceEquals(observed, blocked.ObservedCancellation.Task).ShouldBeTrue();
            await WaitUntilUnlinked(deadlineCaller);
            TokenSourceDisposed(captured).ShouldBeTrue();
            usages.ShouldBeEmpty();
        }
        finally
        {
            blocked.Release.TrySetResult();
        }
    }

    [Test]
    public async Task Ranked_template_keeps_a_finished_decision_when_dispose_precedes_the_deadline_cancel()
    {
        // Barrier: Dispose has returned, and TryCancel is inside the render-wait filter, before Cancel.
        // No sleep. Today Cancel runs on the disposed source and the finished ranking becomes a timeout.
        var model = new RelevanceModel { Behavior = RelevanceModel.Answer.Block };
        using var world = RankedWorld(model, [DecisionModelScorer()]);
        SeedPinHeads(world);
        using var caller = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ReviewStateTemplate.AfterRankedSectionDisposed.Value = () =>
        {
            disposed.TrySetResult();
            releaseDispose.Task.GetAwaiter().GetResult();
        };
        ReviewStateTemplate.BeforeRankedSectionCancel.Value = () =>
        {
            cancelEntered.TrySetResult();
            releaseCancel.Task.GetAwaiter().GetResult();
        };
        var usages = new List<NodeUsage>();
        var contexts = new List<ReviewFindingContext>();
        var render = ReviewStateTemplate.TryBuildAsync(world.CreateWalk(), "verify", caller.Token,
            findingContexts: contexts, usages: usages, renderDeadline: deadline.Token);
        try
        {
            var enteredBudget = Task.Delay(TimeSpan.FromSeconds(30));
            var started = await Task.WhenAny(model.Entered.Task, render, enteredBudget);
            if (ReferenceEquals(started, enteredBudget))
                throw new TimeoutException("the scorer was not entered within 30s");
            if (!ReferenceEquals(started, model.Entered.Task))
                await render;

            var releasing = Task.Run(() => model.Release.TrySetResult());
            var disposedBudget = Task.Delay(TimeSpan.FromSeconds(30));
            var disposedFirst = await Task.WhenAny(disposed.Task, render, disposedBudget);
            if (ReferenceEquals(disposedFirst, disposedBudget))
                throw new TimeoutException("the section source was not disposed within 30s");
            if (!ReferenceEquals(disposedFirst, disposed.Task))
                await render;

            var cancelling = Task.Run(() => deadline.Cancel());
            var cancelBudget = Task.Delay(TimeSpan.FromSeconds(30));
            var cancelFirst = await Task.WhenAny(cancelEntered.Task, render, cancelBudget);
            if (ReferenceEquals(cancelFirst, cancelBudget))
                throw new TimeoutException("the ranked section cancel was not entered within 30s");
            if (!ReferenceEquals(cancelFirst, cancelEntered.Task))
                await render;

            releaseDispose.TrySetResult();
            releaseCancel.TrySetResult();
            await releasing;
            await cancelling;

            var state = await render;
            state.ShouldContain("score=950");
            state.ShouldNotContain("render deadline");
            contexts.ShouldHaveSingleItem().Scorer.ShouldBe("decision-model:context-relevance");
            usages.ShouldNotBeEmpty();
            LinkedRegistrations(caller).ShouldBe(0,
                "a finished units.ranked decision left its section token registered on the caller");
        }
        finally
        {
            ReviewStateTemplate.AfterRankedSectionDisposed.Value = null;
            ReviewStateTemplate.BeforeRankedSectionCancel.Value = null;
            releaseDispose.TrySetResult();
            releaseCancel.TrySetResult();
            model.Release.TrySetResult();
        }
    }

    [Test]
    public async Task Ranked_template_unrelated_slow_read_keeps_the_render_deadline()
    {
        using var world = RankedWorld(new RelevanceModel(), null, "{{ repo.agents_md() }}");
        using var deadline = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Host.BeforeRead = (path, token) =>
        {
            if (!string.Equals(path, "AGENTS.md", StringComparison.Ordinal))
                return Task.CompletedTask;
            entered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var walk = world.CreateWalk();
        var render = ReviewStateTemplate.TryBuildAsync(walk, "verify", CancellationToken.None, renderDeadline: deadline.Token);

        await entered.Task;
        deadline.Cancel();
        var thrown = await Should.ThrowAsync<TimeoutException>(() => render);
        thrown.Message.ShouldContain("render deadline");
    }

    [Test]
    public void Context_selection_defaults_stay_diff_and_tree_sitter_off()
    {
        var settings = new ReviewContextSelectionSettings();
        settings.Verify.Mode.ShouldBe(ReviewVerifyContextMode.Diff);
        settings.Splitters.TreeSitterEnabled.ShouldBeFalse();
        settings.Verify.Scorers.ShouldBeEmpty();
    }

    /// <summary>
    /// CARD-2309 V-4 (D-5, D-6, D-7): fake answers C1 ($0.0042); strong's call for C2 is cancelled twice in flight and answers C2 on
    /// the third pass ($0.0017). One execution and one run are reused across the three walks, as a re-run step reuses its row. Each
    /// attempt is saved before the chain moves past it, so fake is never asked again; each cut-off call is recorded as Interrupted
    /// ($0, unpriced, with the reason), and each paid call is booked once.
    /// </summary>
    [Test]
    public async Task C2309_two_cancellations_record_interrupted_attempts_and_charge_each_paid_call_once()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, chain: ["fake", "strong"]);
        var entered = new[] { NewGate(), NewGate() };
        var (fake, strong) = (0, 0);
        world.Model.Prompted = async (request, options, token) =>
        {
            if (options.ProviderId == "fake")
            {
                fake++;
                return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.9, name => name.EndsWith("_c1", StringComparison.Ordinal), 0.0042m);
            }

            var call = ++strong;
            if (call <= 2)
            {
                entered[call - 1].TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.9, costUsd: 0.0017m);
        };
        var first = world.CreateWalk(secondFinding: true);
        var run = first.Run;
        var execution = new ReviewNodeExecution { NodeId = "verify", Kind = ReviewNodeKind.Completion, Iteration = 1, Status = ReviewNodeStatus.Running };
        world.Tracked = execution;

        for (var pass = 0; pass < 2; pass++)
        {
            var walk = pass == 0 ? first : world.CreateWalk(secondFinding: true, reuse: run);
            using var cancel = new CancellationTokenSource();
            var verifying = ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, execution, cancel.Token);
            await Task.WhenAny(entered[pass].Task, verifying).WaitAsync(TimeSpan.FromSeconds(30));
            cancel.Cancel();
            var thrown = await Should.ThrowAsync<Exception>(() => verifying);
            thrown.ShouldBeAssignableTo<OperationCanceledException>();
            if (pass == 0)
            {
                world.Saves.ShouldNotBeEmpty("each attempt is saved before the chain moves past it");
                var saved = world.Saves[^1];
                Attempts(saved.Output).Select(a => ((string?)a["provider"], (string?)a["state"]))
                    .ShouldBe([("fake", "finished"), ("strong", "started")]);
                (saved.NodeCost, saved.RunCost).ShouldBe((0.0042m, 0.0042m), "fake's charge is booked in its own save");
            }
        }

        var last = world.CreateWalk(secondFinding: true, reuse: run);
        var result = await ReviewReviewSteps.VerifyAsync(last, last.Workflow.Node("verify")!, execution, CancellationToken.None);

        (fake, strong).ShouldBe((1, 3), "fake answered once and is never asked again");
        var usage = result.Usage.ShouldNotBeNull();
        usage.Calls.Select(c => (c.Provider, c.Outcome, c.CostUsd)).ShouldBe(
            [("fake", "ok", 0.0042m), ("strong", "Interrupted", 0m), ("strong", "Interrupted", 0m), ("strong", "ok", 0.0017m)]);
        foreach (var interrupted in usage.Calls.Where(c => c.Outcome == "Interrupted"))
        {
            interrupted.CostSource.ShouldBe("unpriced");
            interrupted.Reason.ShouldBe("interrupted before its answer was recorded; the provider may have charged it");
        }
        result.Output.ShouldBeOfType<VerifyOutput>().Kept.ShouldBe(["C1", "C2"]);
        result.Summary.ShouldContain("2 attempts interrupted, cost unknown");
        usage.CostUsd.ShouldBe(0.0059m);
        usage.PrechargedUsd.ShouldBe(0.0059m, "every paid call was booked as it finished");
        run.CostUsd.ShouldBe(0.0059m, "each paid call is booked once across the three walks");
        execution.CostUsd.ShouldBe(0.0059m);
    }

    /// <summary>
    /// CARD-2309 V-6 (D-8): units mode with two findings, one scorer call each. The first finding's scorer charge ($0.0002) is
    /// booked (and saved) before the second finding's scorer call is cancelled, so the cancellation does not lose it.
    /// </summary>
    [Test]
    public Task C2309_units_scorer_charges_are_booked_before_a_later_batch_is_cancelled() =>
        AssertFirstScorerChargeAsync(DecisionModelScorer(), secondFinding: true);

    /// <summary>V-6b: one finding spans multiple batches. Cancelling its second batch must leave the first charge saved.</summary>
    [Test]
    public Task C2309_V6b_units_saves_the_first_batch_before_cancellation_in_the_same_finding()
    {
        var settings = DecisionModelScorer();
        settings.MaxQuestionChars = 160;
        return AssertFirstScorerChargeAsync(settings, secondFinding: false);
    }

    private static async Task AssertFirstScorerChargeAsync(ReviewContextScorerSettings settings, bool secondFinding)
    {
        using var cancel = new CancellationTokenSource();
        var scorer = new CancellingScorer(cancel);
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 100, scorers: [settings], decisionModel: _ => scorer);
        SeedPinHeads(world);
        var walk = world.CreateWalk(secondFinding: secondFinding);
        var execution = new ReviewNodeExecution { NodeId = "verify", Kind = ReviewNodeKind.Completion, Iteration = 1, Status = ReviewNodeStatus.Running };
        world.Tracked = execution;

        var thrown = await Should.ThrowAsync<Exception>(() =>
            ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, execution, cancel.Token));

        thrown.ShouldBeAssignableTo<OperationCanceledException>();
        scorer.Count.ShouldBe(2, "the scorer answered the first batch and cancelled the second");
        var saved = world.Saves.ShouldHaveSingleItem("the first scorer call is booked in its own save before the second is cancelled");
        (saved.NodeCost, saved.RunCost).ShouldBe((0.0002m, 0.0002m));
        var selection = Attempts(saved.Output).ShouldHaveSingleItem();
        ((string?)selection["kind"]).ShouldBe("selection");
        ((decimal?)selection["costUsd"]).ShouldBe(0.0002m);
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static List<JsonNode> Attempts(string? output) =>
        JsonNode.Parse(output.ShouldNotBeNull("the verify ledger is saved"))!.AsObject()["verifyAttempts"]
            .ShouldNotBeNull("the verify ledger is saved").AsArray().Select(a => a!).ToList();

    /// <summary>A relevance scorer that answers its first call ($0.0002) and cancels the caller on its second.</summary>
    private sealed class CancellingScorer(CancellationTokenSource cancel) : IDecisionModel
    {
        public int Count { get; private set; }

        public bool Serves(string dialect) => true;

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            if (++Count > 1)
            {
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            }

            var answers = request.Questions.ToDictionary(question => question.Name, question => new DecisionAnswer(
                question.Name, DecisionQuestionKind.Noul, "yes", 0.95,
                new Dictionary<string, double> { ["yes"] = 0.95, ["no"] = 0.05 }, false), StringComparer.Ordinal);
            return Task.FromResult(new DecisionResult(answers, new DecisionUsage(100, 0), 0.0002m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "relevance-scripted")));
        }
    }

    private static VerifyWorld RankedWorld(RelevanceModel model, ReviewContextScorerSettings[]? scorers, string? template = null) =>
        new(ReviewVerifyContextMode.Diff, 100,
            template ?? """{{ units.ranked("C1", 1000, {"pool":"changed-files"}) }}""",
            scorers: scorers, decisionModel: _ => model);

    private static void SeedPinHeads(VerifyWorld world)
    {
        world.Host.FileContents[("head", "Lease.cs")] = "class Lease {\n void Release() { Unlock(); }\n void Unrelated() {}\n}";
        world.Host.FileContents[("head", "Caller.cs")] = "class Caller { void Unrelated() { Release(); } }";
        world.Host.FileContents[("base", "Lease.cs")] = "class Lease { void Stale() {} }";
    }

    private static ReviewContextScorerSettings DecisionModelScorer() =>
        new() { Kind = ReviewContextScorerKind.DecisionModel };

    private static ReviewContextScorerSettings HeuristicScorer() =>
        new() { Kind = ReviewContextScorerKind.Heuristic };

    private static int LinkedRegistrations(CancellationTokenSource source)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var registrations = typeof(CancellationTokenSource).GetField("_registrations", flags)!.GetValue(source);
        if (registrations is null)
            return 0;
        var callbacks = registrations.GetType().GetField("Callbacks", flags)!.GetValue(registrations);
        var count = 0;
        while (callbacks is not null)
        {
            count++;
            callbacks = callbacks.GetType().GetField("Next", flags)!.GetValue(callbacks);
        }
        return count;
    }

    private static bool TokenSourceDisposed(CancellationToken token)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var source = typeof(CancellationToken).GetField("_source", flags)!.GetValue(token);
        return (bool)typeof(CancellationTokenSource).GetField("_disposed", flags)!.GetValue(source)!;
    }

    private static async Task WaitUntilUnlinked(CancellationTokenSource caller)
    {
        var budget = Task.Delay(TimeSpan.FromSeconds(30));
        while (LinkedRegistrations(caller) != 0)
        {
            if (budget.IsCompleted)
                throw new TimeoutException("the units.ranked section token was still registered after 30s");
            await Task.Yield();
        }
    }

    private static async Task AssertAbandoned(RelevanceModel.Answer answer, Action<int> count, Action<string> fallback)
    {
        var model = new RelevanceModel { Behavior = answer };
        using var world = RankedWorld(model, [DecisionModelScorer()]);
        SeedPinHeads(world);
        var walk = world.CreateWalk();

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);

        var ranked = result.Output.ShouldBeOfType<VerifyOutput>().ContextSelections.ShouldNotBeNull().Single();
        ranked.Scorer.ShouldBe("template-heuristic");
        count(model.Count);
        fallback(ranked.Fallback.ShouldNotBeNull());
    }

    private sealed class RelevanceModel : IDecisionModel
    {
        public enum Answer { Yes, Refuse, Timeout, Block, BlockLateRegister }

        public Answer Behavior { get; init; } = Answer.Yes;
        public int Count { get; private set; }
        public List<DecisionRequest> Requests { get; } = [];
        public CancellationToken? CallerToken { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ObservedCancellation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RegisterFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Serves(string dialect) => true;

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Count++;
            Requests.Add(request);
            CallerToken = options.CallerCancellationToken;
            if (Behavior == Answer.Timeout)
                throw new DecisionProviderException(DecisionFailureKind.Timeout, "No answer within 1s.")
                {
                    PublicDiagnostic = "No answer within 1s.",
                };
            if (Behavior == Answer.Refuse)
                return Task.FromResult(Empty(options));
            if (Behavior == Answer.Block)
            {
                Entered.TrySetResult();
                (options.CallerCancellationToken ?? CancellationToken.None).Register(() => ObservedCancellation.TrySetResult());
                return Release.Task.ContinueWith(
                    _ =>
                    {
                        Completed.TrySetResult();
                        return Yes(request, options);
                    },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            if (Behavior == Answer.BlockLateRegister)
            {
                Entered.TrySetResult();
                return Release.Task.ContinueWith(
                    _ =>
                    {
                        var token = options.CallerCancellationToken ?? CancellationToken.None;
                        try
                        {
                            token.Register(() => ObservedCancellation.TrySetResult());
                        }
                        catch (ObjectDisposedException)
                        {
                            RegisterFailed.TrySetResult();
                            throw;
                        }

                        Completed.TrySetResult();
                        return Yes(request, options);
                    },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            return Task.FromResult(Yes(request, options));
        }

        private static DecisionResult Yes(DecisionRequest request, DecisionOptions options)
        {
            var answers = request.Questions.ToDictionary(question => question.Name, question => new DecisionAnswer(
                question.Name, DecisionQuestionKind.Noul, "yes", 0.95,
                new Dictionary<string, double> { ["yes"] = 0.95, ["no"] = 0.05 }, false), StringComparer.Ordinal);
            var questions = request.Questions.Count;
            return new DecisionResult(answers, new DecisionUsage(100L * questions, 0), 0.0001m * questions,
                "actual", new DecisionServedBy(options.ProviderId, "Http", "relevance-scripted"));
        }

        private static DecisionResult Empty(DecisionOptions options) =>
            new(new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal), new DecisionUsage(0, 0), 0m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "relevance-scripted"));
    }

    /// <summary>CARD-2309: the walk's unit of work in these tests; each save runs <paramref name="saved"/>.</summary>
    private sealed class RecordingWork(Action saved) : IUnitOfWork
    {
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null, bool joinExisting = true) =>
            Task.FromResult<ITransactionScope>(new Scope());

        public Task SaveAsync(CancellationToken ct)
        {
            saved();
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();

        public void Discard() => throw new NotSupportedException("a held run never discards");

        private sealed class Scope : ITransactionScope
        {
            public bool Owned => true;
            public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class VerifyWorld : IDisposable
    {
        private readonly ServiceProvider _services;
        public ScriptedCompletions Model { get; } = new();
        public ScriptedCodeHost Host { get; } = new();
        public ScriptedPr PullRequest { get; }
        /// <summary>The last reviewed iteration: its publish succeeded (CARD-2523 counts only reviewed heads as the delta's start).</summary>
        public ReviewIteration? PreviousIteration { get; set; }
        /// <summary>The model cache the completion chain goes through (mode <c>always</c>), when a store was given.</summary>
        public ReviewModelCache? Cache { get; }

        public VerifyWorld(ReviewVerifyContextMode mode, int budget, string? template = null,
            ScriptedDecisions? decisions = null, ReviewContextScorerSettings[]? scorers = null,
            ReviewContextPool pool = ReviewContextPool.ChangedFiles, bool configureChain = true, string extraPath = "Noise.cs",
            bool treeSitterEnabled = false, ReviewPackContextMode packMode = ReviewPackContextMode.Diff,
            IReviewModelCacheStore? cacheStore = null, string[]? chain = null,
            Func<IOptions<ReviewDecisionSettings>, IDecisionModel>? decisionModel = null, Action<ReviewDecisionSettings>? configureDecisions = null)
        {
            Host.Capabilities = Host.Capabilities with { CanReadFiles = true };
            PullRequest = Host.Open(1, "Title", "author", "base", "moved",
                [new("Lease.cs", CodeHostFileStatus.Modified, 1, 0), new("Caller.cs", CodeHostFileStatus.Modified, 1, 0),
                 new(extraPath, CodeHostFileStatus.Modified, 1, 0)],
                "diff --git a/Lease.cs b/Lease.cs\n--- a/Lease.cs\n+++ b/Lease.cs\n@@ -2 +2,2 @@\n  Release();\n+ Unlock();\n");
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            var completions = new ReviewCompletionSettings();
            foreach (var provider in (chain ?? []).Append("fake"))
                completions.Providers[provider] = new() { Dialect = "scripted" };
            if (configureChain)
                completions.Chains["completions-cheap"] = (chain ?? ["fake"]).Select(provider => new ReviewDecisionChainEntry { Provider = provider }).ToList();
            var decisionSettings = new ReviewDecisionSettings
            {
                StateTemplates = template is null ? new() : new() { ["verify"] = template },
            };
            decisionSettings.Providers["fake"] = new() { Dialect = "scripted" };
            decisionSettings.Chains["context-relevance"] = [new() { Provider = "fake" }];
            configureDecisions?.Invoke(decisionSettings);
            Cache = cacheStore is null ? null : new ReviewModelCache(cacheStore,
                Options.Create(new ReviewModelCacheSettings { Mode = ReviewModelCacheModes.Always }), Options.Create(decisionSettings),
                Options.Create(completions), Options.Create(new ReviewAgentSettings()), NoClaudeCliVersionProbe.Instance,
                new ReviewModelCachePruneGate(), TimeProvider.System, NullLogger<ReviewModelCache>.Instance);

            var services = new ServiceCollection()
                .AddSingleton(new CompletionChain([Model], Options.Create(completions), NullLogger<CompletionChain>.Instance, Cache))
                .AddSingleton(Options.Create(decisionSettings))
                .AddSingleton(new DecisionChain([decisionModel?.Invoke(Options.Create(decisionSettings)) ?? decisions ?? new ScriptedDecisions()],
                    Options.Create(decisionSettings), TimeProvider.System, NullLogger<DecisionChain>.Instance))
                .AddSingleton(Options.Create(new ReviewPolicySettings()))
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

        /// <summary>
        /// CARD-2309: the execution whose ledger the walk saves (the one a test passes to verify), and each save the walk made: the
        /// execution's output and cost and the run's cost at that moment. The walk's store reads the run as Running and its claim held.
        /// </summary>
        public ReviewNodeExecution? Tracked { get; set; }
        public List<(string? Output, decimal NodeCost, decimal RunCost)> Saves { get; } = [];

        public ReviewWalk CreateWalk(FindingCandidate? candidate = null, bool secondFinding = false, ReviewRun? reuse = null)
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
            List<ReviewNodeExecution> nodes = [collate];
            if (PreviousIteration is { } reviewed)
                nodes.Add(new ReviewNodeExecution
                {
                    NodeId = workflow.Nodes.Single(node => node.Run == "Publish").Id, Sequence = 0, Iteration = reviewed.Iteration,
                    Status = ReviewNodeStatus.Succeeded,
                });
            var run = reuse ?? new ReviewRun
            {
                Id = Guid.NewGuid(),
                Status = ReviewRunStatus.Running,
                Nodes = nodes,
                Iterations = PreviousIteration is { } previous ? [previous] : [],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = "base", HeadSha = "moved" },
            };
            return new ReviewWalk(_services, RunningWalkStore.Create(), new RecordingWork(() =>
                    Saves.Add((Tracked?.OutputJson, Tracked?.CostUsd ?? 0m, run.CostUsd))),
                run, new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head" }, workflow, TimeProvider.System);
        }

        public IServiceProvider Services => _services;

        public void Dispose() => _services.Dispose();
    }
}

/// <summary>CARD-2309: a walk store for unit verify walks: the run lock is free, the run reads Running and the claim is held.</summary>
public class RunningWalkStore : DispatchProxy
{
    internal static IReviewWalkStore Create() => Create<IReviewWalkStore, RunningWalkStore>();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
    {
        nameof(IReviewWalkStore.LockRunWriteAsync) => Task.CompletedTask,
        // CARD-2638: a walk save rebases its run total on the stored one first; there is no stored run here.
        nameof(IReviewWalkStore.RebaseRunCostAsync) => Task.CompletedTask,
        nameof(IReviewWalkStore.HoldsClaimAsync) => Task.FromResult(true),
        nameof(IReviewWalkStore.RunStatusAsync) => Task.FromResult(ReviewRunStatus.Running),
        _ => throw new NotSupportedException(targetMethod?.Name),
    };
}
