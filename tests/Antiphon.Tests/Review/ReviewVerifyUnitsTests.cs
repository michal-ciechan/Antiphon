using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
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
    public async Task Verify_without_a_chain_records_pass_through_as_unverified_for_evals()
    {
        using var world = new VerifyWorld(ReviewVerifyContextMode.Diff, 100, configureChain: false);

        var output = await world.RunVerifyAsync();

        world.Model.Requests.ShouldBeEmpty();
        output.Verified.ShouldBeFalse();
        output.Kept.ShouldBe(["C1"]);
        output.Decisions.ShouldNotBeNull().Single().ShouldBe(new VerifyDecision("Lease.cs", 2, "Release timing", "unverified"));
    }

    private sealed class VerifyWorld : IDisposable
    {
        private readonly ServiceProvider _services;
        public ScriptedCompletions Model { get; } = new();
        public ScriptedCodeHost Host { get; } = new();
        public ScriptedPr PullRequest { get; }
        public ReviewIteration? PreviousIteration { get; set; }

        public VerifyWorld(ReviewVerifyContextMode mode, int budget, string? template = null,
            ScriptedDecisions? decisions = null, ReviewContextScorerSettings[]? scorers = null,
            ReviewContextPool pool = ReviewContextPool.ChangedFiles, bool configureChain = true, string extraPath = "Noise.cs",
            bool treeSitterEnabled = false)
        {
            Host.Capabilities = Host.Capabilities with { CanReadFiles = true };
            PullRequest = Host.Open(1, "Title", "author", "base", "moved",
                [new("Lease.cs", CodeHostFileStatus.Modified, 1, 0), new("Caller.cs", CodeHostFileStatus.Modified, 1, 0),
                 new(extraPath, CodeHostFileStatus.Modified, 1, 0)],
                "diff --git a/Lease.cs b/Lease.cs\n--- a/Lease.cs\n+++ b/Lease.cs\n@@ -2 +2,2 @@\n  Release();\n+ Unlock();\n");
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            var completions = new ReviewCompletionSettings();
            completions.Providers["fake"] = new() { Dialect = "scripted" };
            if (configureChain)
                completions.Chains["completions-cheap"] = [new() { Provider = "fake" }];
            var decisionSettings = new ReviewDecisionSettings
            {
                StateTemplates = template is null ? new() : new() { ["verify"] = template },
            };
            decisionSettings.Providers["fake"] = new() { Dialect = "scripted" };
            decisionSettings.Chains["context-relevance"] = [new() { Provider = "fake" }];

            var services = new ServiceCollection()
                .AddSingleton(new CompletionChain([Model], Options.Create(completions), NullLogger<CompletionChain>.Instance))
                .AddSingleton(Options.Create(decisionSettings))
                .AddSingleton(new DecisionChain([decisions ?? new ScriptedDecisions()], Options.Create(decisionSettings),
                    TimeProvider.System, NullLogger<DecisionChain>.Instance))
                .AddSingleton(Options.Create(new ReviewPolicySettings()))
                .AddSingleton(new ReviewCheckCatalogue(Options.Create(new ReviewSettings { IncludeSeeds = false }),
                    NullLogger<ReviewCheckCatalogue>.Instance))
                .AddSingleton(Options.Create(new ReviewContextSelectionSettings
                    { Verify = new() { Mode = mode, BudgetTokens = budget, Scorers = scorers ?? [], Pool = pool } }))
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
            var workflow = ReviewWorkflowYaml.LoadDefault();
            candidate ??= new FindingCandidate("C1", "core", "lease", ReviewSeverity.Major, 0.9, "Lease.cs", 2, null, true,
                "Unlock()", "Release timing", "Release runs too early.", null, [], "+ finding hunk");
            var collate = new ReviewNodeExecution
            {
                NodeId = workflow.Nodes.Single(node => node.Run == ReviewWorkflowSteps.CollateFindings).Id,
                Sequence = 1, Iteration = 1, Status = ReviewNodeStatus.Succeeded,
                OutputJson = ReviewWalk.ToJson(new CollateOutput([candidate], [], [])),
            };
            var run = new ReviewRun
            {
                Nodes = [collate],
                Iterations = PreviousIteration is { } previous ? [previous] : [],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = "base", HeadSha = "moved" },
            };
            var walk = new ReviewWalk(_services, null!, run, new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head" },
                workflow, TimeProvider.System);
            var result = await ReviewReviewSteps.VerifyAsync(walk, workflow.Node("verify")!, new(), CancellationToken.None);
            return result.Output.ShouldBeOfType<VerifyOutput>();
        }

        public void Dispose() => _services.Dispose();
    }
}
