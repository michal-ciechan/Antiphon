using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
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
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #211: a changed reader parses JSON that an unchanged module writes. The writer shares no symbol with the reader (only the
/// key, as a string literal), so the context plan's producer search puts it in the pack, the verifier gets the same units, and a
/// delta round that changes failure classification holds the unchanged throw sites that reach the changed handler.
/// </summary>
[Category("Unit")]
public class ReviewParsedDataProducerTests
{
    private const string Reader = "src/Checks/CoverageReader.cs";
    private const string Writer = "src/Reports/CoverageWriter.cs";
    private const string Unrelated = "src/Reports/Banner.cs";
    private const string Handler = "src/Checks/CoverageCheck.cs";
    private const string Callee = "src/Checks/SummaryParser.cs";

    private static readonly Dictionary<string, string> Files = new(StringComparer.Ordinal)
    {
        [Reader] = "namespace Checks;\n\npublic class CoverageReader\n{\n    public string Read(JsonElement root)\n    {\n"
            + "        if (root.TryGetProperty(\"fallbackReason\", out _))\n            return root.GetProperty(\"fallbackReason\").GetRawText();\n"
            + "        return \"\";\n    }\n}\n",
        [Writer] = "namespace Reports;\n\npublic class CoverageWriter\n{\n    public void WriteFallback(Utf8JsonWriter writer)\n    {\n"
            + "        writer.WriteStartObject();\n        writer.WriteNull(\"fallbackReason\");\n        writer.WriteEndObject();\n    }\n\n"
            + "    public string Title() => \"Coverage\";\n}\n",
        [Unrelated] = "namespace Reports;\n\npublic class Banner\n{\n    public string Text() => \"fallback\";\n}\n",
        [Handler] = "namespace Checks;\n\npublic class CoverageCheck\n{\n    public string Run(string json)\n    {\n        try\n        {\n"
            + "            var totals = SummaryParser.ParseTotals(json);\n            return ReadSummary(json) + totals;\n        }\n"
            + "        catch (Exception ex)\n        {\n            return \"could not run: \" + ex.Message;\n        }\n    }\n\n"
            + "    private static string ReadSummary(string json)\n    {\n        var root = JsonDocument.Parse(json).RootElement;\n"
            + "        return root.GetProperty(\"summary\").GetString() ?? \"\";\n    }\n\n"
            + $"    public string Padding() => \"{new string('x', 1200)}\";\n}}\n",
        [Callee] = "namespace Checks;\n\npublic static class SummaryParser\n{\n    public static int ParseTotals(string json)\n    {\n"
            + "        if (json.Length == 0)\n            throw new FormatException(\"empty\");\n        return json.Length;\n    }\n}\n",
    };

    private const string ReaderDiff = $"diff --git a/{Reader} b/{Reader}\n--- a/{Reader}\n+++ b/{Reader}\n@@ -7 +7 @@\n-old\n"
        + "+        if (root.TryGetProperty(\"fallbackReason\", out _))\n";

    [Test]
    public async Task The_plan_holds_the_unchanged_writer_of_a_key_the_changed_reader_parses()
    {
        using var world = new World([new(Reader, CodeHostFileStatus.Modified, 1, 1)], ReaderDiff);
        var walk = world.Walk();

        var result = await ReviewContextPlanSteps.PlanAsync(walk, walk.Workflow.Node("context-plan")!, new(), CancellationToken.None);

        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        var plan = result.Output.ShouldBeOfType<ReviewContextPlanOutput>();
        var writer = plan.PlanLedger.Single(e => e.Path == Writer);
        (writer.Role, writer.Decision, writer.By).ShouldBe((ReviewContextPlanRoles.Producer, ReviewContextPlanDecision.Snippet, ReviewContextPlanner.RuleProducer));
        writer.Keys.ShouldNotBeNull().ShouldBe(["fallbackReason"]);
        writer.Units.ShouldNotBeNull().ShouldContain(u => u.Name.EndsWith("WriteFallback", StringComparison.Ordinal));
        writer.Reason.ShouldContain("writes fallbackReason");
        plan.PlanLedger.ShouldNotContain(e => e.Path == Unrelated && e.Role == ReviewContextPlanRoles.Producer);
        var producers = plan.Producers.ShouldNotBeNull();
        producers.Status.ShouldBe(ReviewContextPlanProducers.Searched);
        producers.Readers.ShouldHaveSingleItem().Keys.ShouldBe(["fallbackReason"]);
        producers.Producers.ShouldHaveSingleItem().Path.ShouldBe(Writer);
        result.Summary.ShouldContain("Producers of parsed data: 1 reader parses 1 key (fallbackReason); 1 producer");

        var pack = await ReviewContextPlanPack.BuildAsync(walk, plan, [], CancellationToken.None);
        pack.Shared.ShouldContain($"### {Writer} (production, producer; snippet)");
        pack.Shared.ShouldContain("writer.WriteNull(\"fallbackReason\");", Case.Sensitive, "the writer's fallback shape is in the pack");
        var coverage = ReviewContextPlanCoverage.Of(plan, pack.Held);
        coverage.Sufficient.ShouldBeTrue(coverage.Reason);
        coverage.Reason.ShouldContain("the 1 producer of the data the changed readers parse");

        var unheld = ReviewContextPlanCoverage.Of(plan, pack.Held.Where(p => p != Writer).ToHashSet(StringComparer.Ordinal));
        unheld.Sufficient.ShouldBeFalse();
        unheld.Reason.ShouldContain("1 of 1 producers of parsed data outside the pack");
    }

    [Test]
    public async Task The_verifier_gets_the_plans_producer_units_for_a_finding_about_a_parsed_value_and_searches_itself_without_a_plan()
    {
        using var world = new World([new(Reader, CodeHostFileStatus.Modified, 1, 1)], ReaderDiff);
        var settings = new ReviewContextPlanSettings();
        var finding = Finding("c1", Reader, 7, "A present null fallbackReason throws");
        var elsewhere = Finding("c2", Unrelated, 5, "Banner text is hard-coded");

        // Without a plan (the plan off): the verifier searches the finding's reader unit itself.
        var unplanned = world.Walk();
        var own = await ReviewParsedData.VerifyContextsAsync(unplanned, [finding, elsewhere], settings, CancellationToken.None);
        var context = own.ShouldHaveSingleItem();
        context.Selection.CandidateId.ShouldBe("c1");
        context.Selection.Scorer.ShouldBe(ReviewParsedData.Scorer);
        context.Selection.Units.ShouldContain(u => u.Path == Writer && u.Name.EndsWith("WriteFallback", StringComparison.Ordinal));
        context.Text.ShouldContain("writer.WriteNull(\"fallbackReason\");");
        context.Text.ShouldContain("keys: fallbackReason");

        // With the run's plan: the plan's producer units, the same ones the packs hold.
        var planned = world.Walk();
        var plan = (await ReviewContextPlanSteps.PlanAsync(planned, planned.Workflow.Node("context-plan")!, new(), CancellationToken.None))
            .Output.ShouldBeOfType<ReviewContextPlanOutput>();
        planned.Run.Nodes.Add(new ReviewNodeExecution
        {
            NodeId = "context-plan", Kind = ReviewNodeKind.Decision, Status = ReviewNodeStatus.Succeeded, Iteration = 1, Sequence = 3,
            OutputJson = ReviewWalk.ToJson(plan),
        });
        ReviewContextPlanSteps.PlanOf(planned).ShouldNotBeNull().Producers.ShouldNotBeNull().Producers.ShouldHaveSingleItem();
        var fromPlan = (await ReviewParsedData.VerifyContextsAsync(planned, [finding, elsewhere], settings, CancellationToken.None)).ShouldHaveSingleItem();
        fromPlan.Selection.Units.Select(u => u.Id).ShouldBe(plan.Producers!.Producers.Single().Units.Select(u => u.Id));
        fromPlan.Text.ShouldContain("writer.WriteNull(\"fallbackReason\");");

        (await ReviewParsedData.VerifyContextsAsync(unplanned, [finding], new ReviewContextPlanSettings { ProducerMaxFiles = 0 }, CancellationToken.None))
            .ShouldBeEmpty("ProducerMaxFiles 0 turns the search off");
    }

    [Test]
    public async Task A_delta_round_that_changes_a_catch_holds_the_unchanged_throw_sites_that_reach_it()
    {
        const string diff = $"diff --git a/{Handler} b/{Handler}\n--- a/{Handler}\n+++ b/{Handler}\n@@ -12,3 +12,3 @@\n-old\n"
            + "+        catch (Exception ex)\n         {\n-old2\n+            return \"could not run: \" + ex.Message;\n";
        using var world = new World([new(Handler, CodeHostFileStatus.Modified, 2, 2)], diff);
        var walk = world.Walk();
        var whole = await walk.ScopeAsync(CancellationToken.None);
        var settings = new ReviewContextPlanSettings { Mode = ReviewContextPlanMode.Rules, FullFileMaxChars = 1_000 };
        var sections = ReviewDiffAnchors.Sections(diff);

        async Task<(List<ReviewContextPlanCandidate> Candidates, ReviewContextPlanFailurePaths? Failure)> GatherAsync(DeltaScope scope)
        {
            ReviewContextPlanFailurePaths? failure = null;
            var candidates = await ReviewContextPlanSteps.GatherAsync(walk, scope, sections, ReviewFileClassifier.Default, [], settings, [],
                CancellationToken.None, failurePaths: f => failure = f);
            return (candidates, failure);
        }

        var (delta, failure) = await GatherAsync(whole with { Range = new CodeHostRange("base", "head", "previous"), Description = "changes since previous" });
        var paths = failure.ShouldNotBeNull();
        paths.Handlers.ShouldHaveSingleItem().ShouldEndWith("Run");
        paths.ThrowSites.ShouldContain(s => s.StartsWith(Handler, StringComparison.Ordinal) && s.EndsWith("ReadSummary", StringComparison.Ordinal));
        paths.ThrowSites.ShouldContain(s => s.StartsWith(Callee, StringComparison.Ordinal) && s.EndsWith("ParseTotals", StringComparison.Ordinal));

        var ledger = ReviewContextPlanner.Rules(delta, ReviewFileClassifier.Default, settings).ToDictionary(e => e.Path);
        var handler = ledger[Handler];
        handler.Decision.ShouldBe(ReviewContextPlanDecision.Snippet, handler.Reason);
        handler.Units.ShouldNotBeNull().ShouldContain(u => u.Name.EndsWith("ReadSummary", StringComparison.Ordinal),
            "the unchanged reader that throws reaches the changed catch");
        handler.Units.ShouldNotContain(u => u.Name.EndsWith("Padding", StringComparison.Ordinal));
        handler.Reason.ShouldContain("throw sites reaching the changed handler");
        (ledger[Callee].Role, ledger[Callee].Decision).ShouldBe((ReviewContextPlanRoles.ThrowSite, ReviewContextPlanDecision.Snippet));
        ledger[Callee].Units.ShouldNotBeNull().ShouldContain(u => u.Name.EndsWith("ParseTotals", StringComparison.Ordinal));

        // A full review round of the same change is not a delta: nothing is added.
        var (full, none) = await GatherAsync(whole);
        none.ShouldBeNull();
        full.Single(c => c.Path == Handler).ThrowSites.ShouldBeEmpty();
        full.ShouldNotContain(c => c.Role == ReviewContextPlanRoles.ThrowSite);
    }

    [Test]
    public void Reads_and_writes_are_matched_by_key_literal_constant_and_json_name()
    {
        var reader = Unit("Reader.cs", "const string Key = \"retryCount\";\nvoid Read(JsonElement e) { e.TryGetProperty(Key, out var v); var x = e.GetProperty(\"lastError\"); }\n");
        ReviewParsedData.ReadKeys(reader, reader.Source).ShouldBe(["lastError", "retryCount"], ignoreOrder: true);

        ReviewParsedData.Writes("w.WriteNumber(\"retryCount\", 3);", ["retryCount"]).ShouldHaveSingleItem();
        ReviewParsedData.Writes("[JsonPropertyName(\"lastError\")] public string? Error { get; init; }", ["lastError"]).ShouldHaveSingleItem();
        ReviewParsedData.Writes("var s = JsonSerializer.Serialize(dto);\npublic string LastError { get; init; }", ["lastError"]).ShouldHaveSingleItem();
        ReviewParsedData.Writes("public string LastError { get; init; }", ["lastError"]).ShouldBeEmpty("a property is a JSON name only where the file serializes");
        ReviewParsedData.Writes("if (e.TryGetProperty(\"lastError\", out _)) { }", ["lastError"]).ShouldBeEmpty("a read is not a write");
    }

    private static ReviewVerifyUnits.Unit Unit(string path, string text) =>
        ReviewVerifyUnits.Split(path, text, 10_000, (IReadOnlyList<ReviewUnitSpan>)[new ReviewUnitSpan("member", "Read", 0, text.Length)], CancellationToken.None).Single();

    private static FindingCandidate Finding(string cid, string file, int line, string title) =>
        new(cid, "deep", "data-loss", ReviewSeverity.Major, 0.8, file, line, null, true, "anchor", title, title, null, [], null);

    private sealed class World : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly ScriptedCodeHost _host = new();

        public World(IReadOnlyList<CodeHostChangedFile> changed, string diff)
        {
            _host.Capabilities = _host.Capabilities with { CanReadFiles = true };
            foreach (var (path, text) in Files)
                _host.FileContents[("head", path)] = text;
            _host.Open(7, "Coverage reader", "dev", "base", "head", changed.ToList(), diff);
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(new ReviewPolicySettings()))
                .AddSingleton(Options.Create(new ReviewContextPlanSettings { Mode = ReviewContextPlanMode.Rules }))
                .AddSingleton(Options.Create(new ReviewContextSelectionSettings()))
                .AddSingleton(new ReviewCheckCatalogue(Options.Create(new ReviewSettings { IncludeSeeds = false }), NullLogger<ReviewCheckCatalogue>.Instance))
                .AddSingleton(new CodeHostRouter([_host], Options.Create(hosts)))
                .AddSingleton<IReviewUnitSplitter, ReviewCSharpUnitSplitter>()
                .AddSingleton<IReviewUnitSplitter, ReviewTextUnitSplitter>()
                .BuildServiceProvider();
        }

        public ReviewWalk Walk()
        {
            var select = new ReviewNodeExecution
            {
                NodeId = "select", Kind = ReviewNodeKind.Decision, Status = ReviewNodeStatus.Succeeded, Iteration = 1, Sequence = 2,
                OutputJson = ReviewWalk.ToJson(new SelectOutput("fixture", [], [])),
            };
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = 1, Nodes = [select],
                Subject = new ReviewSubject
                {
                    Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, Title = "Coverage reader", AuthorLogin = "dev", BaseSha = "base", HeadSha = "head",
                },
            };
            return new ReviewWalk(_services, null!, null!, run, new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head", Trigger = "opened" },
                ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        }

        public void Dispose() => _services.Dispose();
    }
}
