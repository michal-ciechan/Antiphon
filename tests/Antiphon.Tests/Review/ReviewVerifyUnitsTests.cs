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
            relatedFiles: [Support.cs]
            ---
            # @model: Check
            Check the release timing.
            """;

        var (request, output) = await world.VerifyAsync();
        output.ContextSelections.ShouldNotBeNull().Single().Units.Any(unit => unit.Path == "Support.cs").ShouldBe(includesRelated);
        request.Inputs.Single(input => input.Name == "head-context.C1").Body.ShouldNotContain("old support");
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

    private sealed class VerifyWorld : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly ScriptedCompletions _model = new();
        public ScriptedCodeHost Host { get; } = new();

        public VerifyWorld(ReviewVerifyContextMode mode, int budget, string? template = null,
            ScriptedDecisions? decisions = null, ReviewContextScorerSettings[]? scorers = null,
            ReviewContextPool pool = ReviewContextPool.ChangedFiles)
        {
            Host.Capabilities = Host.Capabilities with { CanReadFiles = true };
            Host.Open(1, "Title", "author", "base", "moved",
                [new("Lease.cs", CodeHostFileStatus.Modified, 1, 0), new("Caller.cs", CodeHostFileStatus.Modified, 1, 0),
                 new("Noise.cs", CodeHostFileStatus.Modified, 1, 0)],
                "diff --git a/Lease.cs b/Lease.cs\n--- a/Lease.cs\n+++ b/Lease.cs\n@@ -2 +2,2 @@\n  Release();\n+ Unlock();\n");
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            var completions = new ReviewCompletionSettings();
            completions.Providers["fake"] = new() { Dialect = "scripted" };
            completions.Chains["completions-cheap"] = [new() { Provider = "fake" }];
            var decisionSettings = new ReviewDecisionSettings
            {
                StateTemplates = template is null ? new() : new() { ["verify"] = template },
            };
            decisionSettings.Providers["fake"] = new() { Dialect = "scripted" };
            decisionSettings.Chains["context-relevance"] = [new() { Provider = "fake" }];

            _services = new ServiceCollection()
                .AddSingleton(new CompletionChain([_model], Options.Create(completions), NullLogger<CompletionChain>.Instance))
                .AddSingleton(Options.Create(decisionSettings))
                .AddSingleton(new DecisionChain([decisions ?? new ScriptedDecisions()], Options.Create(decisionSettings),
                    TimeProvider.System, NullLogger<DecisionChain>.Instance))
                .AddSingleton(Options.Create(new ReviewPolicySettings()))
                .AddSingleton(new ReviewCheckCatalogue(Options.Create(new ReviewSettings { IncludeSeeds = false }),
                    NullLogger<ReviewCheckCatalogue>.Instance))
                .AddSingleton(Options.Create(new ReviewContextSelectionSettings
                    { Verify = new() { Mode = mode, BudgetTokens = budget, Scorers = scorers ?? [], Pool = pool } }))
                .AddSingleton(new CodeHostRouter([Host], Options.Create(hosts)))
                .AddSingleton<IReviewCSharpUnitSplitter, ReviewCSharpUnitSplitter>()
                .BuildServiceProvider();
        }

        public async Task<(CompletionRequest Request, VerifyOutput Output)> VerifyAsync()
        {
            var workflow = ReviewWorkflowYaml.LoadDefault();
            var candidate = new FindingCandidate("C1", "core", "lease", ReviewSeverity.Major, 0.9, "Lease.cs", 2, null, true,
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
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = "base", HeadSha = "moved" },
            };
            var walk = new ReviewWalk(_services, null!, run, new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head" },
                workflow, TimeProvider.System);
            var result = await ReviewReviewSteps.VerifyAsync(walk, workflow.Node("verify")!, new(), CancellationToken.None);
            return (_model.Requests.Single(), result.Output.ShouldBeOfType<VerifyOutput>());
        }

        public void Dispose() => _services.Dispose();
    }
}
