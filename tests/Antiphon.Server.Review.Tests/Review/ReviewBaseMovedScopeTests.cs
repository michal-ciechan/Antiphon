using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #163: after the base moved (a merge of the base, or a rebase), the next round reviews only the files whose PR diff
/// changed against the previous round's (an interdiff by patch id), says so in delta, falls back to the whole change only when the
/// previous round's diff cannot be read, keeps fix-verify on the open findings, and <c>Review:Policy:BaseMovedScope=full</c>
/// restores the whole-change review.
/// </summary>
[Category("Unit")]
public class ReviewBaseMovedScopeTests
{
    private static readonly string PreviousBase = new('a', 40);
    private static readonly string PreviousHead = new('b', 40);
    private static readonly string MovedBase = new('c', 40);
    private static readonly string Head = new('d', 40);

    /// <summary>A file's section: one hunk at <paramref name="start"/>, a context line, then the added lines.</summary>
    private static string Section(string path, int start, string context, params string[] added) =>
        $"diff --git a/{path} b/{path}\nindex 1111111..2222222 100644\n--- a/{path}\n+++ b/{path}\n"
        + $"@@ -{start},1 +{start},{added.Length + 1} @@ class Owner\n {context}\n" + string.Concat(added.Select(line => $"+{line}\n"));

    private static string Path(int i) => $"src/Area{i / 10}/File{i:00}.cs";

    /// <summary>
    /// The issue's PR: 58 files. Against the previous round, 52 only moved (the base added lines above them and changed their
    /// context), 4 have new author changes, and 2 are new to the PR. The round reviews the 6 and says so in delta.
    /// </summary>
    [Test]
    public async Task A_moved_base_round_reviews_only_the_six_files_the_author_changed_out_of_fifty_eight()
    {
        var previous = string.Concat(Enumerable.Range(0, 56).Select(i => Section(Path(i), 10, "old context", $"var a{i} = {i};")));
        var current = string.Concat(Enumerable.Range(0, 58).Select(i => i switch
        {
            < 52 => Section(Path(i), 40, "context from the base", $"var a{i} = {i};"),
            < 56 => Section(Path(i), 40, "context from the base", $"var a{i} = {i};", $"var fix{i} = true;"),
            _ => Section(Path(i), 1, "first line", $"var added{i} = {i};"),
        }));
        using var world = new World(current, Enumerable.Range(0, 58).Select(i => Path(i)).ToList());
        world.Pr.Ranges[(PreviousBase, PreviousHead)] = ([], previous);
        var walk = world.Walk();

        var scope = await walk.ScopeAsync(CancellationToken.None);

        scope.Files.Select(f => f.Path).ShouldBe(Enumerable.Range(52, 6).Select(Path));
        scope.Description.ShouldBe($"base moved; reviewing 6 files the author changed since {PreviousHead[..7]} (52 files unchanged against the previous round)");
        scope.Interdiff.ShouldNotBeNull().Unchanged.ShouldBe(52);
        scope.Range.ShouldBe(new CodeHostRange(MovedBase, Head), "the files are read over the whole change");
        var diff = (await walk.DiffAsync(scope, CancellationToken.None)).ShouldNotBeNull();
        ReviewDiffAnchors.Sections(diff).Keys.ShouldBe(Enumerable.Range(52, 6).Select(Path), "the scope's diff holds only its own files");

        var delta = await ReviewIntakeSteps.DeltaAsync(walk, walk.Workflow.Node("delta")!, new ReviewNodeExecution(), CancellationToken.None);
        delta.Outcome.ShouldBe("incremental");
        delta.Summary.ShouldStartWith("6 files, ");
        delta.Summary.ShouldContain($", base moved; reviewing 6 files the author changed since {PreviousHead[..7]} (52 files unchanged against the previous round)\n");
    }

    /// <summary>A file whose PR diff changed only by its hunk offset and base context lines has the same patch id: it stays out.</summary>
    [Test]
    public async Task A_file_whose_diff_changed_only_by_base_context_stays_out_of_scope()
    {
        var previous = Section("src/Lease.cs", 12, "    {", "        await _flush;") + Section("src/Clock.cs", 3, "using System;", "var now = 1;");
        var current = Section("src/Lease.cs", 57, "    { // reformatted on main", "        await  _flush;")
            + Section("src/Clock.cs", 3, "using System;", "var now = 2;");
        using var world = new World(current, ["src/Lease.cs", "src/Clock.cs"]);
        world.Pr.Ranges[(PreviousBase, PreviousHead)] = ([], previous);

        var scope = await world.Walk().ScopeAsync(CancellationToken.None);

        scope.Files.Select(f => f.Path).ShouldBe(["src/Clock.cs"]);
        scope.Description.ShouldBe($"base moved; reviewing 1 file the author changed since {PreviousHead[..7]} (1 file unchanged against the previous round)");
    }

    /// <summary>A force push that rewrote history out of reach: the previous round's diff cannot be read, so the whole change is reviewed, with the reason.</summary>
    [Test]
    public async Task A_force_push_that_rewrote_history_falls_back_to_the_whole_change_with_the_reason()
    {
        using var world = new World(Section("src/Lease.cs", 1, "x", "y"), ["src/Lease.cs", "src/Clock.cs"]);
        world.Host.DiffFailure = range => range.HeadSha == PreviousHead
            ? new CodeHostException(CodeHostFailureKind.NotFound, "No commit found for SHA: " + PreviousHead) : null;
        var walk = world.Walk();

        var scope = await walk.ScopeAsync(CancellationToken.None);

        scope.Description.ShouldBe("full review");
        scope.Interdiff.ShouldBeNull();
        scope.Files.Count.ShouldBe(2);
        scope.Note.ShouldBe($"The base moved ({PreviousBase[..7]} -> {MovedBase[..7]}) and the previous round's diff could not be compared "
            + $"(the last reviewed head {PreviousHead[..7]} is not reachable: No commit found for SHA: {PreviousHead}); reviewing the whole change.");
        var delta = await ReviewIntakeSteps.DeltaAsync(walk, walk.Workflow.Node("delta")!, new ReviewNodeExecution(), CancellationToken.None);
        delta.Outcome.ShouldBe("full");
    }

    /// <summary>Fix-verify (#115) keeps checking the open findings when the round is scoped by interdiff, and delta's own recheck stays out of its way.</summary>
    [Test]
    public async Task Fix_verify_still_checks_the_open_findings_of_an_interdiff_round()
    {
        using var world = new World(Section("src/Lease.cs", 4, "{", "fix();"), ["src/Lease.cs"]);
        world.Pr.Ranges[(PreviousBase, PreviousHead)] = ([], Section("src/Lease.cs", 4, "{", "bug();"));
        var walk = world.Walk();

        var delta = await ReviewIntakeSteps.DeltaAsync(walk, walk.Workflow.Node("delta")!, new ReviewNodeExecution(), CancellationToken.None);

        walk.NodesOf(ReviewFixVerifySteps.Step).ShouldNotBeEmpty("the default workflow has a fix-verify node");
        (await walk.ScopeAsync(CancellationToken.None)).Interdiff.ShouldNotBeNull();
        delta.Summary.ShouldContain("Open findings are checked by fix-verify against the author's own change.");
        ((Dictionary<string, object?>)delta.Output!).ShouldNotContainKey("rechecked", "fix-verify, not delta, checks the findings");
        ((Dictionary<string, object?>)delta.Output!)["interdiff"].ShouldBe(new DeltaInterdiff(PreviousBase, PreviousHead, 0));
    }

    /// <summary>Review:Policy:BaseMovedScope=full restores the whole-change review with today's note, reading no earlier diff.</summary>
    [Test]
    public async Task Full_restores_the_whole_change_review()
    {
        using var world = new World(Section("src/Lease.cs", 1, "x", "y"), ["src/Lease.cs", "src/Clock.cs"],
            new ReviewPolicySettings { BaseMovedScope = ReviewBaseMovedScope.Full });
        var reads = new List<CodeHostRange>();
        world.Host.DiffFailure = range => { reads.Add(range); return null; };
        var walk = world.Walk();

        var scope = await walk.ScopeAsync(CancellationToken.None);

        scope.Description.ShouldBe("full review");
        scope.Interdiff.ShouldBeNull();
        scope.Files.Select(f => f.Path).ShouldBe(["src/Lease.cs", "src/Clock.cs"]);
        scope.Note.ShouldBe($"The base moved ({PreviousBase[..7]} -> {MovedBase[..7]}), so the change since {PreviousHead[..7]} would include "
            + "the base's own commits; reviewing the whole change.");
        reads.ShouldBeEmpty("full never reads the previous round's diff");
        (await walk.DiffAsync(scope, CancellationToken.None)).ShouldBe(world.Pr.Diff);
    }

    [Test]
    public void BaseMovedScope_is_validated_and_layers_like_other_policy_keys()
    {
        new ReviewPolicySettings().BaseMovedScope.ShouldBe("interdiff");
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings
        {
            BaseMovedScope = "partial",
            Repos = { ["acme/*"] = new() { BaseMovedScope = "Full" } },
        }).ShouldBe(["Review:Policy:BaseMovedScope 'partial' is not interdiff, full.", "Review:Policy:Repos:acme/*:BaseMovedScope 'Full' is not interdiff, full."]);
        new ReviewPolicySettings { Repos = { ["acme/*"] = new() { BaseMovedScope = "full" } } }.ForRepo("acme/widgets").Policy.BaseMovedScope.ShouldBe("full");

        var resolved = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
            [new("repo", "acme/widgets", JsonNode.Parse("""{ "baseMovedScope": "full" }""")!.AsObject())]);
        ReviewPolicyLayering.ToSettings(resolved.Policy).BaseMovedScope.ShouldBe("full");
        resolved.Values.Single(v => v.Path == "baseMovedScope").Source.ShouldBe("repo");
        Should.Throw<BadRequestException>(() => ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
                [new("run", "overrides", JsonNode.Parse("""{ "baseMovedScope": "sometimes" }""")!.AsObject(), Strict: true)]))
            .Message.ShouldContain("BaseMovedScope 'sometimes' is not interdiff, full.");
    }

    /// <summary>A PR whose base moved from <see cref="PreviousBase"/> to <see cref="MovedBase"/> between iteration 1 and 2.</summary>
    private sealed class World : IDisposable
    {
        private readonly ServiceProvider _services;
        public ScriptedCodeHost Host { get; } = new();
        public ScriptedPr Pr { get; }

        public World(string currentDiff, IReadOnlyList<string> paths, ReviewPolicySettings? policy = null)
        {
            // No commit statuses: delta posts none, so the walk needs no audit store.
            Host.Capabilities = Host.Capabilities with { SupportsCommitStatuses = false };
            Pr = Host.Open(1, "Release the lease", "dana", MovedBase, Head,
                paths.Select(p => new CodeHostChangedFile(p, CodeHostFileStatus.Modified, 2, 0)).ToList(), currentDiff);
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(policy ?? new ReviewPolicySettings()))
                .AddSingleton(new CodeHostRouter([Host], Options.Create(hosts)))
                .BuildServiceProvider();
        }

        public ReviewWalk Walk()
        {
            var first = new ReviewIteration { Iteration = 1, Round = 1, BaseSha = PreviousBase, HeadSha = PreviousHead };
            var second = new ReviewIteration { Iteration = 2, Round = 2, BaseSha = MovedBase, HeadSha = Head };
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = 2,
                Iterations = [first, second],
                // CARD-2523: round 1 published, so delta reads its head as the last reviewed one.
                Nodes = [new ReviewNodeExecution { Id = Guid.NewGuid(), Iteration = 1, Sequence = 1, NodeId = "publish", Status = ReviewNodeStatus.Succeeded }],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = MovedBase, HeadSha = Head },
            };
            return new ReviewWalk(_services, null!, null!, run, second, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        }

        public void Dispose() => _services.Dispose();
    }
}
