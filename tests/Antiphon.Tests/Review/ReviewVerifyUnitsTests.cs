using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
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

    [Test]
    public async Task Verify_keeps_completed_scores_when_a_later_batch_answer_is_unreadable()
    {
        const string path = "Pool.txt";
        var decisions = new ScriptedDecisions().Yes("unit_0", 0.10).Yes("unit_1", 0.90).Yes("unit_2", 0.98);
        using var world = new VerifyWorld(ReviewVerifyContextMode.Units, 100, decisions: decisions, extraPath: path,
            scorers: [new() { Kind = ReviewContextScorerKind.DecisionModel, MaxQuestionChars = 340 }, new()]);
        world.Host.FileContents[("head", path)] = "First excerpt.\n\nOther excerpt.\n\nThird excerpt.\n\nFinal excerpt.";
        var walk = world.CreateWalk(new FindingCandidate("C1", "core", "lease", ReviewSeverity.Major, 0.9,
            path, 7, null, true, "Final excerpt.", "Release timing", "Release runs too early.", null, [], "+ finding hunk"));

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);

        var requests = decisions.Requests.ToArray();
        requests.Length.ShouldBe(2);
        requests[0].Questions.Select(question => question.Name).ShouldBe(["unit_0", "unit_1"]);
        requests[1].Questions.Select(question => question.Name).ShouldBe(["unit_2", "unit_3"]);

        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        var selection = output.ContextSelections.ShouldNotBeNull().Single();
        selection.Scorer.ShouldBe("decision-model:context-relevance");
        var units = selection.Units.ToDictionary(unit => unit.StartLine);
        units[5].Unscored.ShouldBe(true);
        units[7].Unscored.ShouldBe(true);
        units[7].Anchor.ShouldBeTrue();
        selection.UnscoredUnits.ShouldBe(2);
        units[3].Unscored.ShouldBeNull();
        units[3].Score.ShouldBe(900);
        units[1].Unscored.ShouldBeNull();
        units[1].Score.ShouldBe(100);
        selection.Units.Select(unit => unit.StartLine).ShouldBe([7, 3, 1, 5]);

        const string fallback = "decision-model:context-relevance left 2 of 4 units unscored (ranked last, by the heuristic): "
            + "batch 2: no readable score for unit_3";
        selection.Fallback.ShouldBe(fallback);
        result.Summary.ShouldContain($"C1: {fallback}");

        walk.Run.Nodes.Add(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), NodeId = "verify", Status = ReviewNodeStatus.Succeeded, Iteration = 1, Sequence = 2,
            Summary = result.Summary, OutputJson = ReviewWalk.ToJson(output),
        });
        var verifySpan = ReviewTraceMapper.Map(walk.Run, DateTime.UtcNow).Spans.Single(span => span.Name == "verify");
        var attributes = verifySpan.Attributes.ToDictionary(attribute => attribute.Key, attribute => attribute.Value);
        attributes["antiphon.context.fallbacks"].ShouldBeOfType<string[]>().ShouldBe([$"C1: {fallback}"]);
    }

    [Test]
    [Arguments(ReviewCompletionDialects.ClaudeCli)]
    [Arguments(ReviewCompletionDialects.OpenAiChat)]
    public async Task Duplicate_text_answers_are_unreadable_in_either_order(string dialect)
    {
        const string first = """{"answers":[{"name":"unit_0","value":"yes","p":0.1},{"name":"unit_1","value":"yes","p":0.9}]}""";
        const string low = """{"name":"unit_2","value":"yes","p":0.2}""";
        const string high = """{"name":" UNIT_2 ","value":"yes","p":0.8}""";
        const string last = """{"name":"unit_3","value":"yes","p":0.95}""";
        var selections = new List<ReviewFindingContext>();
        foreach (var (left, right) in new[] { (low, high), (high, low) })
        {
            var second = $$"""{"answers":[{{left}},{{right}},{{last}}]}""";
            var answers = new Queue<string>([first, second]);
            using var http = new HttpClient(new StubHandler(_ => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = answers.Dequeue() }, finish_reason = "stop" } },
            }))));
            using var world = WireWorld(
                options => dialect == ReviewCompletionDialects.ClaudeCli
                    ? new ClaudeCliDecisionModel(new WireCli(answers), options)
                    : new ChatDecisionModel(http, options),
                dialect);

            var (selection, result, walk) = await VerifyWireAsync(world);

            AssertWireCalls(result, ["ok", "schema-failure"]);
            answers.ShouldBeEmpty();
            AssertPartialRanking(selection, 100, 900);
            AssertFallback(selection, result, walk, "batch 2: unreadable decision response (schema failure)");
            selections.Add(selection);
        }

        selections[0].Units.ShouldBe(selections[1].Units);
        selections[0].Fallback.ShouldBe(selections[1].Fallback);
    }

    [Test]
    public async Task Duplicate_jev_answer_keys_leave_the_completed_batch_ranked()
    {
        using var http = new HttpClient(new FirstBatchJev(new StubHandler(_ => Json(HttpStatusCode.OK, """
            {"answers":{"unit_2":{"noul":0.2},"unit_2":{"noul":0.8},"unit_3":{"noul":0.95}}}
            """)), """{"unit_0":{"noul":0.1},"unit_1":{"noul":0.9}}"""));
        // Route by the actual questions so a changed batch boundary cannot consume a canned answer.
        using var world = WireWorld(options => new JevSystemOneClient(http, options));

        var (selection, result, walk) = await VerifyWireAsync(world);

        AssertWireCalls(result, ["ok", "schema-failure"]);
        AssertPartialRanking(selection, 100, 900);
        AssertFallback(selection, result, walk, "batch 2: unreadable decision response (schema failure)");
    }

    [Test]
    [Arguments(ReviewContextScoreReading.Mean)]
    [Arguments(ReviewContextScoreReading.Mode)]
    public async Task Five_jev_levels_reject_index_five_but_keep_the_valid_index_score(ReviewContextScoreReading reading)
    {
        using var http = new HttpClient(new FirstBatchJev(new StubHandler(_ => Json(HttpStatusCode.OK, """
            {"answers":{"unit_2":{"score":0,"probabilities":{"5":1}},"unit_3":{"score":3}}}
            """)),
            """{"unit_0":{"score":0,"probabilities":{"2":1}},"unit_1":{"score":3}}"""));
        using var world = WireWorld(options => new JevSystemOneClient(http, options), scoreReading: reading);

        var (selection, result, walk) = await VerifyWireAsync(world);

        AssertWireCalls(result, ["ok", "schema-failure"]);
        AssertPartialRanking(selection, 500, 750);
        AssertFallback(selection, result, walk, "batch 2: unreadable decision response (schema failure)");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Verify_reports_the_terminal_provider_failure(bool rejected)
    {
        using var http = new HttpClient(new FirstBatchJev(new StubHandler(request =>
            request.RequestUri!.Host == "secondary.example" && rejected
                ? Json(HttpStatusCode.Unauthorized, """{"error":{"message":"Rejected test request"}}""")
                : Json(HttpStatusCode.OK, "malformed JSON")), """{"unit_0":{"noul":0.1},"unit_1":{"noul":0.9}}"""));
        using var world = WireWorld(options => new JevSystemOneClient(http, options), secondProvider: true);

        var (selection, result, walk) = await VerifyWireAsync(world);

        AssertWireCalls(result, ["ok", "schema-failure", rejected ? "rejected" : "schema-failure"]);
        var terminal = result.Usage.ShouldNotBeNull().Calls.Last(call => call.Chain == "context-relevance");
        terminal.Provider.ShouldBe("secondary");
        terminal.HttpStatus.ShouldBe(rejected ? 401 : (int?)null);
        AssertPartialRanking(selection, 100, 900);
        if (rejected)
        {
            AssertFallback(selection, result, walk, "Provider 'secondary' rejected the request (401)");
            selection.Fallback.ShouldNotContain("unreadable decision response");
        }
        else
        {
            AssertFallback(selection, result, walk, "batch 2: unreadable decision response (schema failure)");
        }
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task Jev_normalized_duplicate_leaves_only_completed_batches(bool firstBatch, bool reverse)
    {
        var unit = firstBatch ? 0 : 2;
        var low = $"\"unit_{unit}\":{{\"noul\":0.2}}";
        var high = $"\" UNIT_{unit} \":{{\"noul\":0.8}}";
        var duplicate = reverse ? $"{high},{low}" : $"{low},{high}";
        var ambiguous = $"{{\"answers\":{{{duplicate},\"unit_{unit + 1}\":{{\"noul\":0.95}}}}}}";
        var ambiguousWire = new StubHandler(_ => Json(HttpStatusCode.OK, ambiguous));
        using var http = new HttpClient(firstBatch ? ambiguousWire
            : new FirstBatchJev(ambiguousWire, """{"unit_0":{"noul":0.1},"unit_1":{"noul":0.9}}"""));
        using var world = WireWorld(options => new JevSystemOneClient(http, options));

        var (selection, result, walk) = await VerifyWireAsync(world);

        const string schema = "unreadable decision response (schema failure)";
        if (firstBatch)
        {
            AssertWireCalls(result, ["schema-failure"]);
            selection.Scorer.ShouldBe("heuristic");
            AssertFallback(selection, result, walk, $"batch 1: {schema}");
        }
        else
        {
            AssertWireCalls(result, ["ok", "schema-failure"]);
            AssertPartialRanking(selection, 100, 900);
            AssertFallback(selection, result, walk, $"batch 2: {schema}");
        }
    }

    [Test]
    [MethodDataSource(nameof(TextDuplicateCases))]
    public async Task Text_wire_rejects_normalized_duplicate_answers(string dialect, bool map, string alias,
        double? aliasProbability, bool reverse)
    {
        (string Name, double? Probability) exact = ("unit_2", 0.2);
        (string Name, double? Probability) duplicate = (alias, aliasProbability);
        var second = reverse
            ? TextWire(map, duplicate, exact, ("unit_3", 0.95))
            : TextWire(map, exact, duplicate, ("unit_3", 0.95));
        var answers = new Queue<string>([TextWire(map, ("unit_0", 0.1), ("unit_1", 0.9)), second]);
        using var http = new HttpClient(new StubHandler(_ => ChatWire(answers.Dequeue())));
        using var world = WireWorld(
            options => dialect == ReviewCompletionDialects.ClaudeCli
                ? new ClaudeCliDecisionModel(new WireCli(answers), options)
                : new ChatDecisionModel(http, options),
            dialect);

        var (selection, result, walk) = await VerifyWireAsync(world);

        AssertWireCalls(result, ["ok", "schema-failure"]);
        answers.ShouldBeEmpty();
        AssertPartialRanking(selection, 100, 900);
        AssertFallback(selection, result, walk, "batch 2: unreadable decision response (schema failure)");
    }

    public static IEnumerable<(string, bool, string, double?, bool)> TextDuplicateCases()
    {
        foreach (var dialect in new[] { ReviewCompletionDialects.ClaudeCli, ReviewCompletionDialects.OpenAiChat })
        foreach (var map in new[] { false, true })
        {
            yield return (dialect, map, "unit_2", 0.2, false);
            yield return (dialect, map, " UNIT_2 ", 0.8, false);
            yield return (dialect, map, "unit_２", 0.8, false);
            yield return (dialect, map, "unit_２", 0.8, true);
            yield return (dialect, map, "　ＵＮＩＴ＿２　", 0.2, false);
            yield return (dialect, map, "unit_²", null, true);
        }
    }

    [Test]
    [Arguments(JevDialects.LiteLlmSystemOne, true)]
    [Arguments(ReviewCompletionDialects.ClaudeCli, false)]
    [Arguments(ReviewCompletionDialects.ClaudeCli, true)]
    [Arguments(ReviewCompletionDialects.OpenAiChat, false)]
    [Arguments(ReviewCompletionDialects.OpenAiChat, true)]
    public async Task A_lone_normalized_answer_scores_under_the_requested_id(string dialect, bool map)
    {
        const string jevFirst = """{"unit_0":{"noul":0.1},"unit_1":{"noul":0.9}}""";
        const string jevSecond = """{"answers":{" UNIT_2 ":{"noul":0.8},"　ＵＮＩＴ＿３　":{"noul":0.6},"unit_4":{"noul":0.99}}}""";
        var answers = new Queue<string>([
            TextWire(map, ("unit_0", 0.1), ("unit_1", 0.9)),
            TextWire(map, (" UNIT_2 ", 0.8), ("　ＵＮＩＴ＿３　", 0.6), ("unit_4", 0.99)),
        ]);
        using var http = new HttpClient(dialect == JevDialects.LiteLlmSystemOne
            ? new FirstBatchJev(new StubHandler(_ => Json(HttpStatusCode.OK, jevSecond)), jevFirst)
            : new StubHandler(_ => ChatWire(answers.Dequeue())));
        using var world = WireWorld(options => dialect switch
        {
            JevDialects.LiteLlmSystemOne => new JevSystemOneClient(http, options),
            ReviewCompletionDialects.ClaudeCli => new ClaudeCliDecisionModel(new WireCli(answers), options),
            _ => new ChatDecisionModel(http, options),
        }, dialect);

        var (selection, result, _) = await VerifyWireAsync(world);

        AssertWireCalls(result, ["ok", "ok"]);
        selection.Scorer.ShouldBe("decision-model:context-relevance");
        selection.UnscoredUnits.ShouldBeNull();
        selection.Fallback.ShouldBeNull();
        var units = selection.Units.ToDictionary(unit => unit.StartLine);
        units[5].Score.ShouldBe(800);
        units[7].Score.ShouldBe(600);
        units[7].Anchor.ShouldBeTrue();
    }

    [Test]
    [MethodDataSource(nameof(MalformedWireCases))]
    public async Task Malformed_wire_falls_back_or_keeps_the_completed_batch(string dialect, string defect, bool firstBatch)
    {
        var jev = dialect == JevDialects.LiteLlmSystemOne;
        var unit = firstBatch ? 0 : 2;
        var valid = DecisionWire(jev, true, unit, []);
        var bad = defect switch
        {
            "escaped high" => jev ? valid.Replace("""{"noul":0.1}""", """{"noul":0.1,"type":"\ud800"}""")
                : valid.Replace("\"yes\"", "\"\\ud800\""),
            "escaped low" => jev ? valid.Replace("""{"noul":0.1}""", """{"noul":0.1,"type":"\uDC00"}""")
                : valid.Replace("\"yes\"", "\"\\uDC00\""),
            "raw high" => Extra(valid, $"\"note\":\"{(char)0xd800}\""),
            "raw low" => Extra(valid, $"\"note\":\"{(char)0xdc00}\""),
            "invalid escape" => Extra(valid, """ "note":"\q" """),
            "nested string" => Extra(valid, """ "meta":{"notes":["\udc00"]} """),
            "property name" => Extra(valid, """ "meta":{"\ud800":0} """),
            "invalid UTF-8" => Extra(valid, """ "note":"~" """),
            "array root" => $"[{valid}]",
            "scalar root" => "42",
            "depth" => Extra(valid, "\"note\":" + new string('[', 65) + "0" + new string(']', 65)),
            "large string" => Extra(valid, "\"note\":\"" + new string('x', 300_000) + "\""),
            "oversize" => Extra(valid, "\"note\":\"" + new string('x', 4_200_000) + "\""),
            "missing answers" => "{}",
            "null answers" => """{"answers":null}""",
            "scalar answers" => """{"answers":42}""",
            "entry array" => valid.Replace(jev ? """{"noul":0.1}""" : """{"value":"yes","p":0.1}""", "[]"),
            "value object" => jev ? valid.Replace("0.1", "{}") : valid.Replace("\"yes\"", "{}"),
            "value null" => jev ? valid.Replace("0.1", "null") : valid.Replace("\"yes\"", "null"),
            "value missing" => valid.Replace(jev ? """{"noul":0.1}""" : """{"value":"yes","p":0.1}""", "{}"),
            "name number" => DecisionWire(jev, false, unit, []).Replace($"\"name\":\"unit_{unit}\"", "\"name\":42"),
            "name null" => DecisionWire(jev, false, unit, []).Replace($"\"name\":\"unit_{unit}\"", "\"name\":null"),
            "name missing" => DecisionWire(jev, false, unit, []).Replace($"\"name\":\"unit_{unit}\",", ""),
            "type number" => valid.Replace("""{"noul":0.1}""", """{"noul":0.1,"type":42}"""),
            "distribution array" => valid.Replace("""{"noul":0.1}""", """{"noul":0.1,"probabilities":[]}"""),
            "distribution value" => valid.Replace("""{"noul":0.1}""", """{"noul":0.1,"probabilities":{"yes":[]}}"""),
            _ => valid,
        };

        // If a regression accepts batch 1, a real batch 2 should expose the wrong scorer outcome.
        string[] wire = firstBatch ? [bad, DecisionWire(jev, true, 2, [])] : [DecisionWire(jev, true, 0, []), bad];
        using var world = DecisionWireWorld(dialect, wire, out var http, out var responses,
            body => body == bad ? MalformedHttp(body, dialect, defect) : null);
        using (http)
        {
            var (selection, result, walk) = await VerifyWireAsync(world);
            AssertWireFailure(selection, result, walk, firstBatch);
            responses.Count.ShouldBe(firstBatch ? 1 : 0);
        }
    }

    public static IEnumerable<(string, string, bool)> MalformedWireCases()
    {
        foreach (var firstBatch in new[] { true, false })
        {
            foreach (var dialect in WireDialects)
            foreach (var defect in new[] { "escaped high", "escaped low", "nested string", "property name", "invalid escape",
                         "scalar root", "array root", "depth", "large string", "oversize", "missing answers", "null answers",
                         "scalar answers", "entry array", "value object", "value null", "value missing",
                         "name number", "name null", "name missing" })
                yield return (dialect, defect, firstBatch);

            yield return (ReviewCompletionDialects.ClaudeCli, "raw high", firstBatch);
            yield return (ReviewCompletionDialects.ClaudeCli, "raw low", firstBatch);
            foreach (var defect in new[] { "invalid UTF-8", "type number", "distribution array", "distribution value" })
                yield return (JevDialects.LiteLlmSystemOne, defect, firstBatch);
            foreach (var defect in new[] { "invalid UTF-8", "message string", "message array", "message null", "message missing",
                         "content number", "part type", "part text", "finish number", "usage array", "model number", "envelope string" })
                yield return (ReviewCompletionDialects.OpenAiChat, defect, firstBatch);
            foreach (var defect in new[] { "nested string", "anthropic details", "anthropic block" })
                yield return (ReviewCompletionDialects.AnthropicMessages, defect, firstBatch);
        }
    }

    private static HttpResponseMessage? MalformedHttp(string body, string dialect, string defect)
    {
        string Chat(string message, string choice = "", string root = "") =>
            "{\"choices\":[{\"message\":" + message + choice + "}]" + root + "}";
        string GoodMessage() => "{\"content\":" + JsonSerializer.Serialize(body) + "}";
        var raw = defect switch
        {
            "message string" => Chat("\"answer\""),
            "message array" => Chat("[]"),
            "message null" => Chat("null"),
            "message missing" => """{"choices":[{}]}""",
            "content number" => Chat("""{"content":42}"""),
            "part type" => Chat("""{"content":[{"type":42,"text":"answer"}]}"""),
            "part text" => Chat("""{"content":[{"type":"text","text":[]}]}"""),
            "finish number" => Chat(GoodMessage(), ""","finish_reason":42"""),
            "usage array" => Chat(GoodMessage(), root: ""","usage":[]"""),
            "model number" => Chat(GoodMessage(), root: ""","model":42"""),
            "envelope string" => Chat(GoodMessage(), root: ""","metadata":{"notes":["\ud800"]}"""),
            "anthropic details" => """{"stop_reason":"refusal","stop_details":[]}""",
            "anthropic block" => """{"content":[{"type":42,"text":"answer"}]}""",
            _ => null,
        };
        if (defect == "invalid UTF-8")
        {
            var wire = dialect == JevDialects.LiteLlmSystemOne ? body : Chat(GoodMessage());
            var bytes = Encoding.UTF8.GetBytes(wire);
            var marker = Array.IndexOf(bytes, (byte)'~');
            marker.ShouldBeGreaterThanOrEqualTo(0);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([.. bytes[..marker], 0xed, 0xa0, 0x80, .. bytes[(marker + 1)..]]),
            };
        }
        return raw is null ? null : Json(HttpStatusCode.OK, raw);
    }

    [Test]
    [MethodDataSource(nameof(AnswerNameCases))]
    public async Task Wire_checks_all_answer_names_before_mapping(string dialect, bool map, string names, bool firstBatch)
    {
        var jev = dialect == JevDialects.LiteLlmSystemOne;
        var unit = firstBatch ? 0 : 2;
        string[] extras = names switch
        {
            "unknown aliases" => ["extra", " ＥＸＴＲＡ "],
            "exact unknowns" => ["extra", "extra"],
            "one unknown" => ["extra"],
            "distinct unknowns" => ["extra", " extra_😀 "],
            "requested aliases" => [$" UNIT_{unit} "],
            _ => throw new ArgumentOutOfRangeException(nameof(names)),
        };
        var reject = names is "unknown aliases" or "exact unknowns" or "requested aliases";
        var candidate = DecisionWire(jev, map, unit, extras);
        string[] wire = firstBatch ? [candidate, DecisionWire(jev, true, 2, [])] : [DecisionWire(jev, true, 0, []), candidate];

        using var world = DecisionWireWorld(dialect, wire, out var http, out var responses);
        using (http)
        {
            var (selection, result, walk) = await VerifyWireAsync(world);

            if (reject)
            {
                AssertWireFailure(selection, result, walk, firstBatch);
                responses.Count.ShouldBe(firstBatch ? 1 : 0);
                return;
            }

            responses.ShouldBeEmpty();
            AssertWireCalls(result, ["ok", "ok"]);
            selection.Scorer.ShouldBe("decision-model:context-relevance");
            selection.UnscoredUnits.ShouldBeNull();
            selection.Fallback.ShouldBeNull();
            selection.Units.Select(unit => unit.Score).Order().ShouldBe([100, 100, 900, 900]);
        }
    }

    public static IEnumerable<(string, bool, string, bool)> AnswerNameCases()
    {
        foreach (var dialect in WireDialects)
        foreach (var map in new[] { false, true })
        foreach (var firstBatch in new[] { true, false })
        foreach (var names in new[] { "unknown aliases", "exact unknowns", "one unknown", "distinct unknowns", "requested aliases" })
            yield return (dialect, map, names, firstBatch);
    }

    private static readonly string[] WireDialects =
        [ReviewCompletionDialects.ClaudeCli, ReviewCompletionDialects.OpenAiChat, JevDialects.LiteLlmSystemOne];

    private static string Extra(string body, string member) => body.Insert(body.Length - 1, "," + member);

    private static string DecisionWire(bool jev, bool map, int unit, string[] extra)
    {
        string Entry(string name, string probability)
        {
            var key = JsonSerializer.Serialize(name);
            var value = jev ? $"\"noul\":{probability}" : $"\"value\":\"yes\",\"p\":{probability}";
            return map ? key + ":{" + value + "}" : "{\"name\":" + key + "," + value + "}";
        }
        var members = new[] { Entry($"unit_{unit}", "0.1"), Entry($"unit_{unit + 1}", "0.9") }
            .Concat(extra.Select(name => Entry(name, "0.99")));
        var answers = string.Join(",", members);
        return map ? "{\"answers\":{" + answers + "}}" : "{\"answers\":[" + answers + "]}";
    }

    private static VerifyWorld DecisionWireWorld(string dialect, string[] wire, out HttpClient http,
        out Queue<string> responses, Func<string, HttpResponseMessage?>? malformed = null)
    {
        var queue = responses = new Queue<string>(wire);
        var client = http = new HttpClient(new StubHandler(_ =>
        {
            var body = queue.Dequeue();
            return malformed?.Invoke(body) ?? dialect switch
            {
                JevDialects.LiteLlmSystemOne => Json(HttpStatusCode.OK, body),
                ReviewCompletionDialects.AnthropicMessages => Json(HttpStatusCode.OK,
                    JsonSerializer.Serialize(new { content = new[] { new { type = "text", text = body } } })),
                _ => ChatWire(body),
            };
        }));
        return WireWorld(options => dialect switch
        {
            JevDialects.LiteLlmSystemOne => new JevSystemOneClient(client, options),
            ReviewCompletionDialects.ClaudeCli => new ClaudeCliDecisionModel(new WireCli(queue), options),
            _ => new ChatDecisionModel(client, options),
        }, dialect);
    }

    private static void AssertWireFailure(ReviewFindingContext selection, NodeResult result, ReviewWalk walk, bool firstBatch)
    {
        AssertWireCalls(result, firstBatch ? ["schema-failure"] : ["ok", "schema-failure"]);
        if (firstBatch)
            selection.Scorer.ShouldBe("heuristic");
        else
            AssertPartialRanking(selection, 100, 900);
        AssertFallback(selection, result, walk, $"batch {(firstBatch ? 1 : 2)}: unreadable decision response (schema failure)");
    }

    private static HttpResponseMessage ChatWire(string text) =>
        Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = text }, finish_reason = "stop" } },
        }));

    private static string TextWire(bool map, params (string Name, double? Probability)[] entries)
    {
        // Preserve repeated keys on the wire and vary the payload independently of the answer name.
        var members = entries.Select(entry =>
        {
            var name = JsonSerializer.Serialize(entry.Name);
            var probability = JsonSerializer.Serialize(entry.Probability);
            if (!map)
                return $$"""{"name":{{name}},"value":"yes","p":{{probability}}}""";
            return entry.Probability is null ? $"{name}:null" : $$"""{{name}}:{"value":"yes","p":{{probability}}}""";
        });
        var contents = string.Join(',', members);
        return map ? "{\"answers\":{" + contents + "}}" : "{\"answers\":[" + contents + "]}";
    }

    [Test]
    [Arguments(ReviewContextScoreReading.Mean, """{"04":1}""", null)]
    [Arguments(ReviewContextScoreReading.Mode, """{"04":1}""", null)]
    [Arguments(ReviewContextScoreReading.Mean, """{"+4":1}""", null)]
    [Arguments(ReviewContextScoreReading.Mean, """{" 4":1}""", null)]
    [Arguments(ReviewContextScoreReading.Mean, """{"4.0":1}""", null)]
    [Arguments(ReviewContextScoreReading.Mean, """{"٤":1}""", null)]
    [Arguments(ReviewContextScoreReading.Mean, """{"4":1}""", 1000)]
    [Arguments(ReviewContextScoreReading.Mode, """{"4":1}""", 1000)]
    [Arguments(ReviewContextScoreReading.Mean, """{"0":0.2,"4":0.6}""", 750)]
    [Arguments(ReviewContextScoreReading.Mode, """{"0":0.2,"4":0.6}""", 1000)]
    [Arguments(ReviewContextScoreReading.Mean, "{}", 0)]
    public async Task Five_jev_levels_score_only_canonical_native_indices(ReviewContextScoreReading reading,
        string distribution, int? score)
    {
        using var http = new HttpClient(new FirstBatchJev(new StubHandler(_ => Json(HttpStatusCode.OK,
            $$$$$"""{"answers":{"unit_2":{"score":0,"probabilities":{{{{{distribution}}}}}},"unit_3":{"value":"4","probabilities":{"4":1}}}}""")),
            """{"unit_0":{"score":0,"probabilities":{"2":1}},"unit_1":{"score":3}}"""));
        using var world = WireWorld(options => new JevSystemOneClient(http, options), scoreReading: reading);

        var (selection, result, walk) = await VerifyWireAsync(world);

        if (score is null)
        {
            AssertWireCalls(result, ["ok", "schema-failure"]);
            AssertPartialRanking(selection, 500, 750);
            AssertFallback(selection, result, walk, "batch 2: unreadable decision response (schema failure)");
        }
        else
        {
            AssertWireCalls(result, ["ok", "ok"]);
            selection.UnscoredUnits.ShouldBeNull();
            selection.Fallback.ShouldBeNull();
            var units = selection.Units.ToDictionary(unit => unit.StartLine);
            units[1].Score.ShouldBe(500);
            units[3].Score.ShouldBe(750);
            units[5].Score.ShouldBe(score.Value);
            units[7].Score.ShouldBe(750);
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Verify_ignores_scores_cached_before_the_jev_index_upgrade(int legacyVersion)
    {
        var store = new ReviewModelCacheTests.MemoryStore();
        var index = "4";
        var extras = "";
        using var http = new HttpClient(new FirstBatchJev(new StubHandler(_ => Json(HttpStatusCode.OK,
            $$$$"""{"answers":{"unit_2":{"score":0,"probabilities":{"{{{{index}}}}":1}},"unit_3":{"score":3}{{{{extras}}}}}}""")),
            """{"unit_0":{"score":0,"probabilities":{"2":1}},"unit_1":{"score":3}}"""));
        RecordingDecisionModel model = null!;
        using var world = WireWorld(options => model = new RecordingDecisionModel(new JevSystemOneClient(http, options)),
            scoreReading: ReviewContextScoreReading.Mean, cacheStore: store);
        var cache = world.Cache.ShouldNotBeNull();

        var (fresh, _, walk, freshCache) = await RunAsync();
        fresh.Fallback.ShouldBeNull();
        fresh.Units.Single(unit => unit.StartLine == 5).Score.ShouldBe(1000);
        var decisionLookups = freshCache.Lookups.Where(lookup => lookup.Kind == ReviewModelCacheKey.DecisionKind).ToArray();
        decisionLookups.Select(lookup => lookup.Status).ShouldBe([ReviewModelCacheOutcome.Miss, ReviewModelCacheOutcome.Miss]);
        model.Calls.Count.ShouldBe(2);
        var current = store.Entries[decisionLookups[1].Key];

        var (repeated, _, _, repeatedCache) = await RunAsync();
        repeated.Fallback.ShouldBeNull();
        repeated.Units.Single(unit => unit.StartLine == 5).Score.ShouldBe(1000);
        repeatedCache.Lookups.Where(lookup => lookup.Kind == ReviewModelCacheKey.DecisionKind)
            .Select(lookup => (lookup.Key, lookup.Status))
            .ShouldBe(decisionLookups.Select(lookup => (lookup.Key, ReviewModelCacheOutcome.Hit)));
        model.Calls.Count.ShouldBe(2);

        var (request, options) = model.Calls[1];
        request.Questions.Select(question => question.Name).ShouldBe(["unit_2", "unit_3"]);
        var provider = walk.Services.GetRequiredService<IOptions<ReviewDecisionSettings>>().Value.Providers[options.ProviderId];
        var oldMaterial = ReviewModelCacheKey.Decision(current.Epoch, options.ProviderId, provider, options.Model, null, request);
        oldMaterial["schema"] = legacyVersion;
        var oldKey = ReviewModelCacheKey.Hash(oldMaterial);
        // V1 mapped "04" as "4". V2 discarded unknown aliases before checking uniqueness.
        var legacy = cache.Entry(oldKey, current.Kind, current.Response, current.Provider, current.Model, current.Transport,
            current.InputTokens, current.OutputTokens, current.CostUsd, current.CostBasis, manifest: ReviewModelCacheManifest.Build(oldMaterial));
        legacy.SchemaVersion = legacyVersion;
        store.Entries.Clear();
        await store.PutAsync(legacy, CancellationToken.None);
        model.Calls.Clear();
        if (legacyVersion == 1)
            index = "04";
        else
            extras = ""","extra":{"score":1}," EXTRA ":{"score":2}""";

        var (upgraded, result, upgradedWalk, upgradedCache) = await RunAsync();
        upgraded.Units.Single(unit => unit.StartLine == 5).Score.ShouldNotBe(1000, "the old score must not reach the upgraded scorer");
        model.Calls.Select(call => string.Join(",", call.Request.Questions.Select(question => question.Name)))
            .ShouldBe(["unit_0,unit_1", "unit_2,unit_3"]);
        upgradedCache.HitKeys.ShouldNotContain(oldKey);
        AssertWireCalls(result, ["ok", "schema-failure"]);
        AssertPartialRanking(upgraded, 500, 750);
        AssertFallback(upgraded, result, upgradedWalk, "batch 2: unreadable decision response (schema failure)");
        upgraded.Units.ShouldAllBe(unit => unit.Score != 1000);
        current.SchemaVersion.ShouldBeGreaterThan(legacyVersion);
        current.Key.ShouldNotBe(oldKey);
        await cache.PruneAsync(CancellationToken.None);
        store.Entries.ShouldNotContainKey(oldKey);
        store.Entries.ShouldNotContainKey(current.Key, "the malformed fresh response must not be cached");

        async Task<(ReviewFindingContext Selection, NodeResult Result, ReviewWalk Walk, ReviewModelCacheContext Context)> RunAsync()
        {
            var context = new ReviewModelCacheContext(Guid.NewGuid(), dryRun: false, null);
            (ReviewFindingContext Selection, NodeResult Result, ReviewWalk Walk) run;
            using (ReviewModelCacheScope.Enter(context))
                run = await VerifyWireAsync(world);
            await cache.CommitAsync(context, CancellationToken.None);
            return (run.Selection, run.Result, run.Walk, context);
        }
    }

    private sealed class RecordingDecisionModel(IDecisionModel inner) : IDecisionModel
    {
        public List<(DecisionRequest Request, DecisionOptions Options)> Calls { get; } = [];

        public bool Serves(string dialect) => inner.Serves(dialect);

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Calls.Add((request, options));
            return inner.DecideAsync(request, options, ct);
        }
    }

    [Test]
    [Arguments(408, "timeout", "secondary=timeout.")]
    [Arguments(503, "unavailable", "secondary=unavailable.")]
    [Arguments(429, "rate-limited", "secondary=rate-limited.")]
    [Arguments(0, "not-configured", "secondary=not-configured.")]
    [Arguments(200, "schema-failure", "batch 2: unreadable decision response (schema failure)")]
    [Arguments(401, "rejected", "Provider 'secondary' rejected the request (401)")]
    public async Task Terminal_jev_failure_precedes_the_earlier_size_note(int status, string outcome, string reason)
    {
        using var http = new HttpClient(new FirstBatchJev(new StubHandler(request =>
            request.RequestUri!.Host == "secondary.example"
                ? Json((HttpStatusCode)status, "malformed JSON")
                : Json(HttpStatusCode.OK, "malformed JSON")), """{"unit_0":{"noul":0.1},"unit_1":{"noul":0.9}}"""));
        using var world = WireWorld(options => new JevSystemOneClient(http, options), secondProvider: true,
            secondaryHasKey: status != 0, budgetTokens: 240);
        var source = $"First excerpt.\n\nOther excerpt.\n\n{new string('x', 450)}\n\nThird excerpt.\n\nFinal excerpt.";

        var (selection, result, walk) = await VerifyWireAsync(world, source);

        var calls = result.Usage.ShouldNotBeNull().Calls.Where(call => call.Chain == "context-relevance").ToArray();
        calls.Select(call => (call.Provider, call.Outcome)).ShouldBe([("fake", "ok"), ("fake", "schema-failure"), ("secondary", outcome)]);
        calls[0].Questions.ShouldBe(["unit_0", "unit_1"]);
        calls[1].Questions.ShouldBe(["unit_3", "unit_4"]);
        calls[2].Questions.ShouldBe(["unit_3", "unit_4"]);
        calls[2].HttpStatus.ShouldBe(status >= 400 ? status : (int?)null);
        selection.Scorer.ShouldBe("decision-model:context-relevance");
        selection.UnscoredUnits.ShouldBe(3);
        var units = selection.Units.ToDictionary(unit => unit.StartLine);
        units[1].Score.ShouldBe(100);
        units[3].Score.ShouldBe(900);
        units[5].Unscored.ShouldBe(true);
        units[7].Unscored.ShouldBe(true);
        units[9].Unscored.ShouldBe(true);
        const string size = "a unit alone is over the batch budget (340 characters)";
        AssertFallback(selection, result, walk, reason);
        selection.Fallback.ShouldEndWith($"; {size}");
    }

    private static VerifyWorld WireWorld(Func<IOptions<ReviewDecisionSettings>, IDecisionModel> model,
        string dialect = JevDialects.LiteLlmSystemOne, ReviewContextScoreReading? scoreReading = null, bool secondProvider = false,
        bool secondaryHasKey = true, int budgetTokens = 100, IReviewModelCacheStore? cacheStore = null) =>
        new(ReviewVerifyContextMode.Units, budgetTokens, extraPath: "Pool.txt",
            scorers:
            [
                new()
                {
                    Kind = ReviewContextScorerKind.DecisionModel,
                    Question = scoreReading.HasValue ? ReviewContextQuestionKind.Score : ReviewContextQuestionKind.Noul,
                    ScoreReading = scoreReading.GetValueOrDefault(),
                    MaxQuestionChars = scoreReading.HasValue ? 438 : 340,
                },
                new(),
            ],
            cacheStore: cacheStore, decisionModel: model,
            configureDecisions: settings =>
            {
                settings.Providers["fake"] = new()
                {
                    Dialect = dialect, BaseUrl = "https://primary.example", Model = "test-model", ApiKey = "key-fake",
                };
                if (secondProvider)
                {
                    settings.Providers["secondary"] = new()
                    {
                        Dialect = JevDialects.TypeSafeNative, BaseUrl = "https://secondary.example",
                        Model = "secondary-model", ApiKey = secondaryHasKey ? "key-secondary" : null, ProxyManagedRetry = true,
                    };
                    settings.Chains["context-relevance"].Add(new() { Provider = "secondary" });
                }
            });

    private static async Task<(ReviewFindingContext Selection, NodeResult Result, ReviewWalk Walk)> VerifyWireAsync(
        VerifyWorld world, string? source = null)
    {
        const string path = "Pool.txt";
        world.Host.FileContents[("head", path)] = source ?? "First excerpt.\n\nOther excerpt.\n\nThird excerpt.\n\nFinal excerpt.";
        var walk = world.CreateWalk(new FindingCandidate("C1", "core", "lease", ReviewSeverity.Major, 0.9,
            path, source is null ? 7 : 9, null, true, "Final excerpt.", "Release timing", "Release runs too early.", null, [], "+ finding hunk"));
        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);
        var selection = result.Output.ShouldBeOfType<VerifyOutput>().ContextSelections.ShouldNotBeNull().Single();
        return (selection, result, walk);
    }

    private static void AssertWireCalls(NodeResult result, string[] outcomes)
    {
        var calls = result.Usage.ShouldNotBeNull().Calls.Where(call => call.Chain == "context-relevance").ToArray();
        calls[0].Questions.ShouldBe(["unit_0", "unit_1"]);
        foreach (var call in calls.Skip(1))
            call.Questions.ShouldBe(["unit_2", "unit_3"]);
        calls.Select(call => call.Outcome).ShouldBe(outcomes);
    }

    private static void AssertPartialRanking(ReviewFindingContext selection, int firstScore, int secondScore)
    {
        selection.Scorer.ShouldBe("decision-model:context-relevance");
        selection.UnscoredUnits.ShouldBe(2);
        selection.Units.Select(unit => unit.StartLine).ShouldBe([7, 3, 1, 5]);
        var units = selection.Units.ToDictionary(unit => unit.StartLine);
        units[7].Anchor.ShouldBeTrue();
        units[7].Unscored.ShouldBe(true);
        units[5].Unscored.ShouldBe(true);
        units[1].Unscored.ShouldBeNull();
        units[1].Score.ShouldBe(firstScore);
        units[3].Unscored.ShouldBeNull();
        units[3].Score.ShouldBe(secondScore);
    }

    private static void AssertFallback(ReviewFindingContext selection, NodeResult result, ReviewWalk walk, string reason)
    {
        var fallback = selection.Fallback.ShouldNotBeNull();
        fallback.ShouldContain(reason);
        result.Summary.ShouldContain($"C1: {fallback}");
        walk.Run.Nodes.Add(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), NodeId = "verify", Status = ReviewNodeStatus.Succeeded, Iteration = 1, Sequence = 2,
            Summary = result.Summary, OutputJson = ReviewWalk.ToJson(result.Output),
        });
        var verifySpan = ReviewTraceMapper.Map(walk.Run, DateTime.UtcNow).Spans.Single(span => span.Name == "verify");
        verifySpan.Attributes.Single(attribute => attribute.Key == "antiphon.context.fallbacks")
            .Value.ShouldBeOfType<string[]>().ShouldBe([$"C1: {fallback}"]);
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

    private sealed class FirstBatchJev(HttpMessageHandler next, string answers) : DelegatingHandler(next)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var questions = body!["questions"]!.AsObject();
            if (questions.ContainsKey("unit_0"))
            {
                if (questions["unit_0"]!["criteria"] is JsonArray levels)
                    levels.Count.ShouldBe(5);
                return Json(HttpStatusCode.OK, $$"""{"answers":{{answers}}}""");
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class WireCli(Queue<string> answers) : IClaudeCli
    {
        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct) =>
            Task.FromResult(new ClaudeCliResult(answers.Dequeue(), "test-model", 9, 4, 0.001m));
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
        /// <summary>The model cache the chains go through (mode <c>always</c>), when a store was given.</summary>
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
                    Options.Create(decisionSettings), TimeProvider.System, NullLogger<DecisionChain>.Instance, Cache))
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

        public ReviewWalk CreateWalk(FindingCandidate? candidate = null, bool secondFinding = false)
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
                Id = Guid.NewGuid(),
                Nodes = [collate],
                Iterations = PreviousIteration is { } previous ? [previous] : [],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = "base", HeadSha = "moved" },
            };
            return new ReviewWalk(_services, null!, run, new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head" },
                workflow, TimeProvider.System);
        }

        public void Dispose() => _services.Dispose();
    }
}
