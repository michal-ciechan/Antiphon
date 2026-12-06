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

    [Test]
    [Arguments("", "2.0", null, "\n", false)]
    [Arguments(" ", "2.0", "@abf 1 decision-response/1.0\n", "\n", false)]
    [Arguments("\t", "2", null, "\r\n", false)]
    [Arguments("\uFEFF", "2.0", "@abf 1 decision-response/1.0\n", "\r\n", false)]
    [Arguments("", "99999999999", null, "\n", false)]
    [Arguments(" ", "-1", null, "\n", false)]
    [Arguments("", "2.0", "", "\n", false)]
    [Arguments("", "2.0", "@abf 1 decision-response/1.0\n", "\n", true)]
    public async Task Unsupported_declarations_cannot_drop_a_finding(
        string indent, string version, string? openHeader, string newline, bool laterSupportedDocument)
    {
        var open = openHeader is null ? "" : $"{openHeader}{VerifyAnswer("0.9")}\n";
        var primary = $"{open}{indent}@abf 1 decision-response/{version}\n{VerifyAnswer("0.1")}\n=== end";
        if (laterSupportedDocument)
            primary += $"\n@abf 1 decision-response/1.0\n{VerifyAnswer("0.1")}\n=== end";
        await AssertPaidFallbackAsync(primary.ReplaceLineEndings(newline), "unsupported-version");
    }

    [Test]
    [Arguments("2.0", false)]
    [Arguments("2.0", true)]
    public async Task An_unsupported_open_response_cannot_be_replaced_by_a_supported_declaration(
        string version, bool prependSupported)
    {
        var open = prependSupported ? $"@abf 1 decision-response/1.0\n{VerifyAnswer("0.9")}\n=== end\n" : "";
        var reply = $"{open}@abf 1 decision-response/{version}\n{VerifyAnswer("0.9")}\n"
            + $"\t@abf 1 decision-response/1.0\n{VerifyAnswer("0.1")}\n=== end";
        await AssertPaidFallbackAsync(reply, "unsupported-version");
    }

    [Test]
    [Arguments("@abf 1 decision-response/ 2.0", false)]
    [Arguments("\t@abf 1 decision-response/", false)]
    [Arguments(" @abf 1 decision-response/2.0 trailing text", false)]
    [Arguments("@abf 1 decision-response/ 2.0", true)]
    public async Task Malformed_declarations_cannot_supply_a_facts_score(string declaration, bool appendSupported)
    {
        var reply = $"{declaration}\n{VerifyAnswer("0.1")}\n=== end";
        if (appendSupported)
            reply += $"\n@abf 1 decision-response/1.0\n{VerifyAnswer("0.1")}\n=== end";
        await AssertPaidFallbackAsync(reply, "unsupported-version");
    }

    [Test]
    [Arguments(false, "2.0")]
    [Arguments(true, "2.0")]
    [Arguments(false, "1.1")]
    [Arguments(true, "1.1")]
    public async Task Separately_terminated_responses_must_agree_on_one_supported_version(
        bool laterVariant, string variantVersion)
    {
        var supported = $"@abf 1 decision-response/1.0\n{VerifyAnswer("0.1")}\n=== end";
        var variant = $"@abf 1 decision-response/{variantVersion}\n{VerifyAnswer("0.1")}\n=== end";
        // The normal selector favors an unwrapped response over a later wrapped response.
        var reply = laterVariant ? $"{supported}\n```abf\n{variant}\n```" : $"{variant}\n{supported}";
        await AssertPaidFallbackAsync(reply, "unsupported-version");
    }

    [Test]
    public async Task An_echoed_request_does_not_hide_an_indented_declaration_outside_a_field()
    {
        var reply = $"""
            @abf 1 decision-request/1.0
            === request {ReviewReviewSteps.VerifyRequestId}
              @abf 1 decision-response/2.0
            === end
            @abf 1 decision-response/1.0
            {VerifyAnswer("0.1")}
            === end
            """;
        await AssertPaidFallbackAsync(reply, "unsupported-version");
    }

    [Test]
    public async Task A_malformed_declaration_prefix_after_a_complete_response_rejects_the_reply()
    {
        var reply = $"@abf 1 decision-response/1.0\n{VerifyAnswer("0.1")}\n=== end\n  @abf/1";
        await AssertPaidFallbackAsync(reply, "unsupported-version");
    }

    private static async Task AssertPaidFallbackAsync(string primary, string diagnostic)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, chain: ["fake", "strong"]);
        world.Model.Prompted = (_, options, _) => Task.FromResult<CompletionResult?>(options.ProviderId == "fake"
            ? new(primary, new DecisionUsage(10, 10), 0.0001m, "actual",
                new DecisionServedBy("fake", "Http", "cheap-1"))
            : null);
        var walk = world.CreateWalk();

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);

        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        output.Kept.ShouldBe(["C1"]);
        output.Dropped.ShouldBeEmpty();
        output.Verified.ShouldBeTrue();
        output.Assessments.ShouldNotBeNull()["C1"].Facts.ShouldBe(0.9);
        world.Model.Requests.Count.ShouldBe(2);
        var usage = result.Usage.ShouldNotBeNull();
        usage.Calls.Select(c => (c.Entry, c.Provider, c.Outcome)).ShouldBe([(0, "fake", "SchemaFailure"), (1, "strong", "ok")]);
        usage.Calls[0].Reason.ShouldNotBeNull().ShouldContain(diagnostic);
        usage.CostUsd.ShouldBe(0.0011m);
    }

    [Test]
    [Arguments("", "```text\n@abf 1 decision-response/2.0\n```", "\n")]
    [Arguments("@abf 1 decision-response/1.0\n", "```text\n@abf 1 decision-response/2.0\n```", "\n")]
    [Arguments("Verifier reply follows.\n\uFEFF\t@abf 1 decision-response/01\n", "~~~\n@abf 1 decision-response/-1\n~~~", "\r\n")]
    [Arguments("", "````text\n```\n~~~~\n  @abf 1 decision-response/ 2.0\n`````", "\n")]
    [Arguments("", "Evidence from the diff.", "\n")]
    public async Task Quoted_declarations_remain_reason_text(string preamble, string reason, string newline)
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, chain: ["fake", "strong"]);
        var primary = $"{preamble}{VerifyAnswer("0.9")}\n--- reason\n{reason}\n=== end";
        world.Model.Prompted = (_, options, _) => Task.FromResult<CompletionResult?>(options.ProviderId == "fake"
            ? new(primary.ReplaceLineEndings(newline), new DecisionUsage(10, 10), 0.0001m, "actual",
                new DecisionServedBy("fake", "Http", "cheap-1"))
            : null);
        var walk = world.CreateWalk();

        var result = await ReviewReviewSteps.VerifyAsync(walk, walk.Workflow.Node("verify")!, new(), CancellationToken.None);

        var output = result.Output.ShouldBeOfType<VerifyOutput>();
        output.Verified.ShouldBeTrue();
        output.Kept.ShouldBe(["C1"]);
        output.Assessments.ShouldNotBeNull()["C1"].ShouldBe(new ReviewVerification(0.9, null, reason, null));
        world.Model.Requests.ShouldHaveSingleItem();
        var call = result.Usage.ShouldNotBeNull().Calls.ShouldHaveSingleItem();
        (call.Provider, call.Outcome, call.CostUsd).ShouldBe(("fake", "ok", 0.0001m));
    }

    private static string VerifyAnswer(string probability) => $"""
        === response {ReviewReviewSteps.VerifyRequestId}
        === answer facts_c1
        value: {probability}
        confidence: 0.8
        """;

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
        /// <summary>The model cache the completion chain goes through (mode <c>always</c>), when a store was given.</summary>
        public ReviewModelCache? Cache { get; }

        public VerifyWorld(ReviewVerifyContextMode mode, int budget, string? template = null,
            ScriptedDecisions? decisions = null, ReviewContextScorerSettings[]? scorers = null,
            ReviewContextPool pool = ReviewContextPool.ChangedFiles, bool configureChain = true, string extraPath = "Noise.cs",
            bool treeSitterEnabled = false, ReviewPackContextMode packMode = ReviewPackContextMode.Diff,
            IReviewModelCacheStore? cacheStore = null, string[]? chain = null)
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
            Cache = cacheStore is null ? null : new ReviewModelCache(cacheStore,
                Options.Create(new ReviewModelCacheSettings { Mode = ReviewModelCacheModes.Always }), Options.Create(decisionSettings),
                Options.Create(completions), Options.Create(new ReviewAgentSettings()), NoClaudeCliVersionProbe.Instance,
                new ReviewModelCachePruneGate(), TimeProvider.System, NullLogger<ReviewModelCache>.Instance);

            var services = new ServiceCollection()
                .AddSingleton(new CompletionChain([Model], Options.Create(completions), NullLogger<CompletionChain>.Instance, Cache))
                .AddSingleton(Options.Create(decisionSettings))
                .AddSingleton(new DecisionChain([decisions ?? new ScriptedDecisions()], Options.Create(decisionSettings),
                    TimeProvider.System, NullLogger<DecisionChain>.Instance))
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
