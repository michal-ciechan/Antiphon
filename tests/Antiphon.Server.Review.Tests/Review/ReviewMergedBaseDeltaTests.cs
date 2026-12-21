using System.Diagnostics;
using System.Net;
using System.Text.Json;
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
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #347. Exercise the real comparison, delta node and pack inputs over two rounds.</summary>
[Category("Unit")]
public sealed class ReviewMergedBaseDeltaTests
{
    private const string Repo = "acme/widgets", A = "app/A.cs", Carry = "app/Carry.cs";
    private const string Endpoint = "api/Endpoint.cs", Controller = "api/Controller.cs";
    private static readonly string M0 = new('0', 40), B = new('b', 40), S = new('a', 40), X = new('c', 40), H = new('d', 40);
    private static readonly WorkflowDefinition Workflow = ReviewWorkflowYaml.LoadDefault();

    private static CodeHostChangedFile Edit(string path) => new(path, CodeHostFileStatus.Modified, 1, 1);

    private static string Section(string path, string marker, int line = 1, string removed = "original") =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -{line} +{line} @@\n-{removed}\n+{marker}\n";

    private static string Delete(string path, string text) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ /dev/null\n@@ -1 +0,0 @@\n-{text}\n";

    private static readonly string OldA = Section(A, "AUTHOR_OLD"), NewA = Section(A, "AUTHOR_NEW");
    private static readonly string EditA = Section(A, "AUTHOR_NEW", removed: "AUTHOR_OLD");
    private static readonly string Foreign = Section(Endpoint, "BASE_API_1") + Section(Controller, "BASE_API_2");

    private sealed record Change(CodeHostChangedFile[] Files, string Diff);
    private static readonly Change Before = new([Edit(A), Edit(Carry)], OldA + Section(Carry, "CARRIED"));
    private static readonly Change Current = new([Edit(A), Edit(Carry)], NewA + Section(Carry, "CARRIED", 50));
    private static readonly Change Push = new([Edit(A)], EditA);

    // OldGap and Gap both count from the new base. The earlier recorded tip may be M0.
    private sealed record History(string Previous, string Base, int OldGap, int Gap, Change Old, Change Now, Change Increment,
        bool Rewrite = false)
    {
        public string Fork => Gap == 0 ? Base : Gap == OldGap ? M0 : BaseCommit(OldGap - Gap);
        public static string BaseCommit(int n) => new((char)('0' + n), 40);
    }

    private static readonly History Merge = new(B, B, 2, 0, Before, Current,
        new([Edit(A), Edit(Endpoint), Edit(Controller)], EditA + Foreign));
    private static readonly History Linear = new(M0, M0, 0, 0, Before, Current, Push);

    [Test]
    public async Task C2652_StableTip()
    {
        Merge.Old.Diff.ShouldContain("AUTHOR_OLD");
        Merge.Increment.Diff.ShouldContain("BASE_API_1");
        Merge.Increment.Diff.ShouldContain("BASE_API_2");
        Merge.Now.Diff.ShouldNotContain("BASE_API");
        using var merged = new World(Merge);
        await merged.RunAsync();
        merged.Scope.Interdiff.ShouldBe(new DeltaInterdiff(B, S, 1), "stable-link");
        merged.Scope.Description.ShouldNotContain("base moved");
        merged.Scope.Note!.ShouldNotContain("base moved", Case.Insensitive);
        merged.Scope.Note.ShouldContain("merged the base");
        merged.Scope.Note.ShouldContain("Left out 2 base commits");
        await merged.CheckPacksAsync();
        merged.Expect([Edit(A)], unchanged: 1);

        using var empty = new World(Merge with
        {
            Now = Current with { Diff = OldA + Section(Carry, "CARRIED", 50) },
            Increment = new([Edit(Endpoint), Edit(Controller)], Foreign),
        });
        await empty.RunAsync();
        empty.Delta.Outcome.ShouldBe("incremental", "empty-mode");
        empty.Expect([], unchanged: 2);
        (await empty.Walk.DiffAsync(empty.Scope, default)).ShouldBe("");
        (await ReviewCoverage.UnreviewedAsync(empty.Walk, default)).ShouldNotBeNull().ShouldContain("iteration 1");
    }

    [Test]
    public async Task C2652_MovedTip()
    {
        using var moved = new World(Merge with { Previous = M0 });
        await moved.RunAsync();
        moved.Delta.Summary.ShouldContain("Left out 2 base commits", customMessage: "moved-count");
        moved.Scope.Note!.ShouldContain("Left out 2 base commits");
        moved.Scope.Description.ShouldBe($"base moved; reviewing 1 file the author changed since {S[..7]} (1 file unchanged against the previous round)");
        await moved.CheckPacksAsync();
        moved.Expect([Edit(A)], unchanged: 1);

        using var tip = new World(Linear with { Base = B, OldGap = 2, Gap = 2 });
        await tip.RunAsync();
        tip.Scope.Interdiff.ShouldBe(new DeltaInterdiff(M0, S, 1), "tip-only-link");
        tip.Delta.Summary.ShouldNotContain("base commits");
        tip.Scope.Description.ShouldStartWith("base moved");
        await tip.CheckPacksAsync();
        tip.Expect([Edit(A)], unchanged: 1);

        using var rewrite = new World(Linear with { Rewrite = true, Increment = Current });
        await rewrite.RunAsync();
        rewrite.Scope.Interdiff.ShouldBe(new DeltaInterdiff(M0, S, 1), "rewrite-link");
        rewrite.Delta.Summary.ShouldNotContain("base commits");
        await rewrite.CheckPacksAsync();
        rewrite.Expect([Edit(A)], unchanged: 1);
    }

    [Test]
    public async Task C2652_OverlapOnly()
    {
        var raw = EditA + "@@ -500 +500 @@\n-old API\n+BASE_HUNK\n";
        using var partial = new World(new History(B, B, 5, 2, new([Edit(A)], OldA), new([Edit(A)], NewA),
            new([Edit(A) with { Additions = 2, Deletions = 2 }], raw)));
        await partial.RunAsync();
        await partial.CheckPacksAsync();
        partial.Delta.Summary.ShouldContain("Left out 3 base commits", customMessage: "partial-count");
        partial.Expect([Edit(A)], unchanged: 0);
    }

    [Test]
    public async Task C2652_CompareLimit()
    {
        var inventory = new[] { Edit(A) }.Concat(Enumerable.Range(2, 300).Select(i => Edit($"src/F{i}.cs"))).ToArray();
        var cut = new Change(inventory[..300], EditA);
        using var small = new World(Linear with { Increment = cut, Old = new([.. cut.Files, Edit(Carry)], Before.Diff) });
        await small.RunAsync();
        small.Delta.Outcome.ShouldBe("full", "cut-mode");
        small.Warning(S, "300", "whole");
        small.Expect(Current.Files);

        var complete = new Change(inventory[..299], NewA);
        using var below = new World(Linear with { Increment = complete, Now = complete });
        await below.RunAsync();
        below.Expect(complete.Files, increment: true);
        below.Walk.Warnings.ShouldBeEmpty();

        var large = new Change(inventory, NewA);
        using var both = new World(Linear with { Increment = cut, Now = large });
        await both.RunAsync();
        both.Scope.Files.Count.ShouldBe(301, "paged-pr");
        both.Warning(S, "300", "whole");
        both.Warning(M0, "300", "paged");
        both.Expect(inventory, pages: 4);

        var last = new Change([inventory[^1]], Section(inventory[^1].Path, "LAST"));
        using var paged = new World(Linear with { Increment = last, Now = large });
        await paged.RunAsync();
        paged.Warning(M0, "300", "paged");
        paged.Expect(last.Files, increment: true, pages: 4);

        foreach (var pin in new[] { true, false })
        {
            using var unsafeRead = new World(Linear with { Now = cut });
            await unsafeRead.AdvanceAsync();
            unsafeRead.Rebind(pin);
            var error = await Should.ThrowAsync<CodeHostException>(() => unsafeRead.Walk.ScopeAsync(default), "pin-refusal");
            error.Kind.ShouldBe(CodeHostFailureKind.TooLarge, "pin-refusal");
            error.Message.ShouldContain("incomplete");
            unsafeRead.Reads.ShouldNotContain(r => r.StartsWith("page"));
        }

        using var missing = new World(Linear) { OmitFiles = true };
        await missing.RunAsync();
        missing.Warning(S, "0", "whole");
        missing.Expect(Current.Files);
        using var merged = new World(Merge) { OmitFiles = true };
        await merged.RunAsync();
        merged.Warning(S, "0", "interdiff");
        merged.Expect([Edit(A)], unchanged: 1);
        await merged.CheckPacksAsync();

        // Another host can vouch for a complete list at GitHub's cut.
        var host = new ScriptedCodeHost();
        var pr = host.Open(1, "Complete change", "dev", M0, S, Before.Files, Before.Diff);
        host.PrComparisons[(Repo, S, H)] = new(S, H, S, 1, 0, cut.Files);
        host.PrComparisons[(Repo, M0, H)] = new(M0, H, M0, 2, 0, cut.Files);
        using var other = new World(Linear with { Now = cut, Increment = cut }, host: host);
        await other.AdvanceAsync();
        pr.Push(H, cut.Files, cut.Diff);
        pr.Files = cut.Files;
        pr.Diff = cut.Diff;
        await other.EvaluateAsync();
        other.Expect(cut.Files, increment: true, scripted: true);
        other.Walk.Warnings.ShouldBeEmpty();
    }

    [Test]
    public async Task C2652_PathBackstop()
    {
        const string restored = "src/gone.cs", gone = "src/Gone.cs", z = "src/Z.cs", old = "src/Old.cs";
        var rename = new CodeHostChangedFile(z, CodeHostFileStatus.Renamed, 1, 1, old);
        var removed = new CodeHostChangedFile(gone, CodeHostFileStatus.Deleted, 0, 1);
        var extra = removed with { Path = restored };
        var renamed = $"diff --git a/{old} b/{z}\nrename from {old}\nrename to {z}\n--- a/{old}\n+++ b/{z}\n@@ -1 +1 @@\n-old\n+RENAME_KEPT\n";
        var deletion = Delete(gone, "DELETION_KEPT");
        var back = Delete(restored, "RESTORED_ONLY");
        var history = Linear with
        {
            Old = new([new(restored, CodeHostFileStatus.Added, 1, 0)], $"diff --git a/{restored} b/{restored}\n--- /dev/null\n+++ b/{restored}\n@@ -0,0 +1 @@\n+RESTORED_ONLY\n"),
            Now = new([removed with { Deletions = 4 }, rename with { Additions = 3 }], renamed + deletion),
            Increment = new([rename, extra, removed], renamed + back + deletion),
        };
        using var paths = new World(history);
        await paths.RunAsync();
        paths.Scope.Files.Select(f => f.Path).ShouldBe([z, gone], "kept-paths");
        paths.Expect([rename, removed], increment: true);
        var warning = paths.Walk.Warnings.Single();
        warning.ShouldContain("1 path");
        warning.ShouldNotContain(restored);
        var walk = paths.Walk;
        var raw = (await walk.DiffAsync(paths.Scope.Range, default)).ShouldNotBeNull();
        raw.ShouldContain("RESTORED_ONLY");
        var scoped = (await walk.DiffAsync(paths.Scope, default)).ShouldNotBeNull();
        CheckText(scoped, "scoped-text");
        ReviewDiffAnchors.Sections(scoped).Keys.ShouldBe([z, gone]);
        (await walk.DiffAsync(paths.Scope.Range, default)).ShouldBe(raw);

        using var deadline = new CancellationTokenSource();
        async Task<string> RenderAsync(string template, string label)
        {
            var rendered = await ReviewStateTemplate.TryBuildAsync(walk, "select", default, paths.Scope, preview: template,
                renderDeadline: deadline.Token);
            var text = JsonSerializer.Deserialize<string>(rendered.ShouldNotBeNull()["Untrusted data (JSON string): ".Length..])!;
            CheckText(text, label);
            return text;
        }

        await RenderAsync("{{ diff.since_last_review() }}", "plain-text");
        var ordered = await RenderAsync("{{ diff.since_last_review({\"order\":\"path\"}) }}", "ordered-text");
        ordered.IndexOf(gone, StringComparison.Ordinal).ShouldBeLessThan(ordered.IndexOf(z, StringComparison.Ordinal));
        (await walk.TemplateInterdiffAsync(default)).ShouldNotBeNull().Method.ShouldBe("interdiff");

        using var none = new World(history with { Increment = new([extra], back), Now = new([], "") });
        await none.RunAsync();
        none.Expect([], increment: true);
        (await none.Walk.DiffAsync(none.Scope, default)).ShouldBe("");

        static void CheckText(string text, string label)
        {
            text.ShouldNotContain("RESTORED_ONLY", customMessage: label);
            text.ShouldNotContain(restored, Case.Sensitive);
            text.ShouldContain(gone, Case.Sensitive);
            text.ShouldContain(z, Case.Sensitive);
            text.ShouldContain("RENAME_KEPT");
            text.ShouldContain("DELETION_KEPT");
        }
    }

    [Test]
    public async Task C2652_RenameThenDelete()
    {
        const string original = "src/Original.cs", renamed = "src/Renamed.cs";
        var rename = new CodeHostChangedFile(renamed, CodeHostFileStatus.Renamed, 0, 0, original);
        var deletion = new CodeHostChangedFile(original, CodeHostFileStatus.Deleted, 0, 1);
        var patch = Delete(original, "DELETED_AFTER_RENAME");
        using var world = new World(Linear with
        {
            Old = new([rename], $"diff --git a/{original} b/{renamed}\nsimilarity index 100%\nrename from {original}\nrename to {renamed}\n"),
            Increment = new([deletion with { Path = renamed }], Delete(renamed, "DELETED_AFTER_RENAME")),
            Now = new([deletion], patch),
        });
        await world.RunAsync();
        world.Scope.Files.ShouldBe([deletion], "the PR deletion is keyed by the original path");
        await world.CheckPacksAsync(deletion, patch);
    }

    [Test]
    public async Task C2652_FullPolicy()
    {
        using var full = new World(Merge, full: true);
        await full.RunAsync();
        full.Delta.Outcome.ShouldBe("full", "policy-mode");
        full.Scope.Note!.ShouldContain("BaseMovedScope full");
        full.Scope.Note.ShouldContain("Left out 2 base commits");
        full.Reads.ShouldNotContain($"diff {B}...{S}");
        await full.CheckPacksAsync(whole: true);
        full.Expect(Current.Files);
    }

    [Test]
    public async Task C2652_PreviousDiffGone()
    {
        using var gone = new World(Merge) { OldDiffGone = true };
        await gone.RunAsync();
        gone.Delta.Outcome.ShouldBe("full", "gone-mode");
        gone.Scope.Note!.ShouldContain($"the last reviewed head {S[..7]} is not reachable");
        gone.Scope.Note.ShouldContain("Left out 2 base commits");
        gone.Reads.Count(r => r == $"diff {B}...{S}").ShouldBe(1);
        await gone.CheckPacksAsync(whole: true);
        gone.Expect(Current.Files);

        foreach (var failure in new[] { Failure.Unknown, Failure.Gone, Failure.Invalid, Failure.Unsupported })
        {
            using var unknown = new World(Linear) { Fault = failure };
            await unknown.RunAsync();
            unknown.Delta.Outcome.ShouldBe("full", "unknown-mode");
            unknown.Scope.Note!.ShouldContain("whole change");
            unknown.Delta.Summary.ShouldNotContain("base commits");
            unknown.Expect(Current.Files);
        }

        using var moved = new World(Linear with { Base = B, OldGap = 2, Gap = 2 }) { Fault = Failure.Unknown };
        await moved.RunAsync();
        moved.Expect([Edit(A)], unchanged: 1);
        moved.Delta.Summary.ShouldNotContain("base commits");
        await moved.CheckPacksAsync();

        foreach (var failure in new[] { Failure.Rate, Failure.Unavailable, Failure.Cancel })
        {
            using var outage = new World(Linear) { Fault = failure };
            await outage.AdvanceAsync();
            if (failure == Failure.Cancel)
            {
                await Should.ThrowAsync<OperationCanceledException>(() => outage.Walk.ScopeAsync(outage.Token));
                outage.Token.IsCancellationRequested.ShouldBeTrue();
                continue;
            }

            var error = await Should.ThrowAsync<CodeHostException>(() => outage.Walk.ScopeAsync(default), "rate-limit");
            error.Kind.ShouldBe(failure == Failure.Rate ? CodeHostFailureKind.RateLimited : CodeHostFailureKind.Unavailable, "rate-limit");
        }
    }

    private enum Failure { None, Unknown, Gone = 404, Invalid = 422, Rate = 429, Unavailable = 503, Unsupported, Cancel }

    private sealed class World : HttpMessageHandler
    {
        private readonly History _history;
        private readonly FakeTimeProvider _clock = new();
        private readonly CancellationTokenSource _caller = new();
        private readonly HttpClient _client;
        private readonly ServiceProvider _services;
        private readonly List<string> _firstReads = [];
        public List<string> Reads { get; } = [];
        public CancellationToken Token => _caller.Token;
        public bool OmitFiles { get; init; }
        public bool OldDiffGone { get; init; }
        public Failure Fault { get; init; }
        public ReviewWalk Walk { get; private set; }
        public DeltaScope Scope { get; private set; } = null!;
        public NodeResult Delta { get; private set; } = null!;

        public World(History history, bool full = false, ICodeHost? host = null)
        {
            _history = history;
            _client = new HttpClient(this, disposeHandler: false);
            var settings = new ReviewCodeHostSettings();
            settings.Hosts["github"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = "https://github.example/" };
            var options = Options.Create(settings);
            host ??= new GitHubCodeHost(_client, options, new CodeHostResponseCache(), time: _clock);
            var policy = new ReviewPolicySettings();
            if (full)
                policy.Repos[Repo] = new() { BaseMovedScope = ReviewBaseMovedScope.Full };
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(policy))
                .AddSingleton(Options.Create(new ReviewSettings { PublicBaseUrl = "https://review.example/" }))
                .AddSingleton(new CodeHostRouter([host], options)).BuildServiceProvider();
            var first = new ReviewIteration { Iteration = 1, Round = 1, Trigger = "opened", BaseSha = history.Previous, HeadSha = S };
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), DryRun = true, Round = 1, Iterations = [first],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = Repo, PrNumber = 1, Title = "Edit", BaseSha = history.Previous, HeadSha = S },
            };
            Walk = new ReviewWalk(_services, null!, null!, run, first, Workflow, _clock);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _client.Dispose();
                _services.Dispose();
                _caller.Dispose();
            }
            base.Dispose(disposing);
        }

        public async Task RunAsync()
        {
            await AdvanceAsync();
            await EvaluateAsync();
        }

        public async Task AdvanceAsync()
        {
            var first = await Walk.ScopeAsync(Token);
            first.Range.ShouldBe(new CodeHostRange(_history.Previous, S));
            first.Files.ShouldBe(_history.Old.Files);
            first.Interdiff.ShouldBeNull();
            var run = Walk.Run;
            run.Nodes.Add(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Sequence = 1, NodeId = "publish", Status = ReviewNodeStatus.Succeeded,
            });
            run.Round = 2;
            run.Subject.BaseSha = _history.Base;
            run.Subject.HeadSha = H;
            var next = new ReviewIteration { Iteration = 2, Round = 2, Trigger = "push", BaseSha = _history.Base, HeadSha = H };
            run.Iterations.Add(next);
            Walk.MoveTo(next);
        }

        public void Rebind(bool pinned)
        {
            var run = Walk.Run;
            if (pinned)
                run.Nodes.Add(new ReviewNodeExecution
                {
                    NodeId = "intake", Iteration = 2, Sequence = 2, Status = ReviewNodeStatus.Succeeded,
                    OutputJson = ReviewWalk.ToJson(new ReviewIntake.IntakeOutput(null, Pin: new(_history.Base, H, X))),
                });
            else
                run.Subject.PrNumber = null;
            Walk = new ReviewWalk(_services, null!, null!, run, Walk.Iteration, Workflow, _clock);
            Walk.Binding.Target.PinnedRange.ShouldBe(pinned);
            Walk.Binding.Target.PrNumber.ShouldBe(pinned ? 1 : (int?)null);
        }

        public async Task EvaluateAsync()
        {
            var warm = await Walk.ScopeAsync(Token);
            var readCount = Reads.Count;
            Walk.Warnings.Clear();
            Delta = await ReviewIntakeSteps.DeltaAsync(Walk, Workflow.Node("delta")!, new ReviewNodeExecution(), Token);
            Scope = await Walk.ScopeAsync(Token);
            Scope.ShouldBeSameAs(warm);
            Reads.Count.ShouldBe(readCount, "consumers reuse the cached decision");
        }

        public void Expect(CodeHostChangedFile[] files, int? unchanged = null, bool increment = false, int pages = 0, bool scripted = false)
        {
            var range = new CodeHostRange(_history.Base, H, increment ? S : null);
            var link = unchanged is int n ? new DeltaInterdiff(_history.Previous, S, n) : null;
            Scope.Range.ShouldBe(range);
            Scope.Interdiff.ShouldBe(link);
            Scope.Files.ShouldBe(files);
            Delta.Outcome.ShouldBe(increment || link is not null ? "incremental" : "full");
            var output = Delta.Output.ShouldBeOfType<Dictionary<string, object?>>();
            output["range"].ShouldBe(range);
            output["files"].ShouldBe(files.Length);
            output.ContainsKey("interdiff").ShouldBe(link is not null);
            if (link is not null)
            {
                output["interdiff"].ShouldBe(link);
                Scope.Description.ShouldContain($"reviewing {files.Length} file");
                Scope.Description.ShouldContain($"since {S[..7]}");
                Scope.Note!.ShouldContain("interdiff");
            }
            else
                Scope.Description.ShouldBe(increment ? $"changes since {S[..7]}" : "full review");
            output["description"].ShouldBe(Scope.Description);
            var noun = files.Length == 1 ? "file" : "files";
            Delta.Summary.ShouldStartWith($"{files.Length} {noun}, +{files.Sum(f => f.Additions)} -{files.Sum(f => f.Deletions)}, ");
            Delta.Summary.ShouldContain(", " + Scope.Description);
            if (Scope.Note is { } note)
                Delta.Summary.ShouldContain(note);
            if (scripted)
                return;
            var expected = new List<string> { $"json {S}...{H}", $"json {_history.Base}...{H}" };
            if (!_history.Rewrite && Fault == Failure.None)
                expected.Add($"json {_history.Base}...{S}");
            Reads.Where(r => r.StartsWith("json")).Order().ShouldBe(expected.Order());
            Reads.Where(r => r.StartsWith("page")).ShouldBe(Enumerable.Range(1, pages).Select(i => $"page {i}"));
        }

        public void Warning(string from, string count, string recovery)
        {
            var comparison = $"{from[..7]}...{H[..7]}";
            var warnings = Walk.Warnings.Where(w => w.Contains(comparison)).ToArray();
            warnings.Length.ShouldBe(1, "cut-warning");
            var warning = warnings.Single();
            warning.ShouldContain($"{count} files");
            warning.ShouldContain(OmitFiles ? "missing" : "truncated");
            warning.ShouldContain(recovery);
            (Scope.Note ?? "").ShouldNotContain(comparison);
        }

        public Task CheckPacksAsync(bool whole = false) => CheckPacksAsync(Edit(A), NewA, whole);

        public async Task CheckPacksAsync(CodeHostChangedFile file, string patch, bool whole = false)
        {
            var scoped = await Walk.DiffAsync(Scope, Token);
            var spans = new List<ReviewPromptSpan>();
            var (prefix, ledger, diff) = ReviewSelectionSteps.Prefix(Walk, Scope, scoped, [], null, [], spans, includeDiff: true);
            string[] keys = ["correctness", "security"];
            var checks = keys.ToDictionary(k => k, k => new ReviewCheck(k, k, k, ReviewSeverity.Major, [], "active", false,
                new([], [], [], []), [], [], "", "seed:" + k));
            var packs = new List<(string Content, PackRef Ref)>();
            foreach (var key in keys)
                packs.Add(await ReviewSelectionSteps.ComposePackAsync(Walk, new ReviewGroup(key, [key], false, "deep", 100),
                    checks, prefix, spans, "policy", null, 4_000, Token, diff));

            packs.Count(p => p.Content.Contains("BASE_HUNK")).ShouldBe(0, "shared-hunk");
            packs.Select(p => p.Ref.Group).ShouldBe(keys);
            string[] expected = whole ? [file.Path, Carry] : [file.Path];
            ReviewDiffAnchors.Sections(scoped).Keys.ShouldBe(expected);
            ledger.Where(e => e.Source == "diff" && e.Included).Select(e => e.Path).Order().ShouldBe(expected.Order());
            foreach (var (body, reference) in packs)
            {
                body.ShouldStartWith(prefix);
                prefix.ShouldContain(Scope.Note.ShouldNotBeNull());
                body.ShouldContain(ReviewIntake.FileLine(file));
                var patches = string.Concat(reference.Spans!.Where(s => s.Source == "diff").Select(s => body.Substring(s.Start, s.Length)));
                patches.ReplaceLineEndings("\n").ShouldContain(patch.TrimEnd());
                body.Contains("CARRIED").ShouldBe(whole);
                body.ShouldNotContain(Endpoint);
                body.ShouldNotContain(Controller);
                body.ShouldNotContain("BASE_API");
                body.ShouldNotContain("AUTHOR_OLD");
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            const string root = "/repos/" + Repo + "/";
            if (request.Method != HttpMethod.Get || !uri.AbsolutePath.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidOperationException($"Unexpected request {request.Method} {uri}");
            var path = uri.PathAndQuery[root.Length..];
            var diff = request.Headers.Accept.Single().MediaType == GitHubCodeHost.DiffMediaType;
            var first = Walk.Run.Round == 1;
            var log = first ? _firstReads : Reads;
            var started = Stopwatch.GetTimestamp();
            var status = 0;
            try
            {
                const string pagePath = "pulls/1/files?per_page=100&page=";
                if (!diff && path.StartsWith(pagePath, StringComparison.Ordinal) && int.TryParse(path[pagePath.Length..], out var page))
                {
                    log.Add($"page {page}");
                    var files = (first ? _history.Old : _history.Now).Files;
                    return Reply(JsonSerializer.Serialize(files.Skip((page - 1) * 100).Take(100).Select(FileJson)));
                }
                if (diff && path == "pulls/1")
                {
                    log.Add("diff pr");
                    return Reply(first ? _history.Old.Diff : _history.Now.Diff);
                }
                if (path.StartsWith("compare/", StringComparison.Ordinal))
                {
                    var pair = path["compare/".Length..];
                    log.Add((diff ? "diff " : "json ") + pair);
                    if (pair == $"{S}...{H}")
                    {
                        if (diff)
                            return Reply(_history.Increment.Diff);
                        if (Fault == Failure.Unsupported)
                            throw new CodeHostException(CodeHostFailureKind.Unsupported, "Comparison unsupported");
                        if (Fault == Failure.Cancel)
                        {
                            _caller.Cancel();
                            ct.ThrowIfCancellationRequested();
                        }
                        if (Fault is Failure.Gone or Failure.Invalid or Failure.Rate or Failure.Unavailable)
                            return Reply("{}", (int)Fault);
                        return Reply(Compare(S, _history.Rewrite ? M0 : S, _history.Rewrite ? 1 : 0, _history.Increment, H));
                    }
                    if (pair == $"{_history.Base}...{H}")
                        return Reply(diff ? _history.Now.Diff : Compare(_history.Base, _history.Fork, _history.Gap, _history.Now, H));
                    if (pair == $"{_history.Base}...{S}" || pair == $"{_history.Previous}...{S}")
                    {
                        if (diff)
                            return OldDiffGone && !first ? Reply("{}", 404) : Reply(_history.Old.Diff);
                        var from = pair[..40];
                        return Reply(Compare(from, M0, from == M0 ? 0 : _history.OldGap, _history.Old, S));
                    }
                }
                throw new InvalidOperationException($"Unexpected GitHub read {path}");
            }
            finally
            {
                Console.WriteLine($"GitHub GET round={Walk.Run.Round} read={log.LastOrDefault()} status={status} elapsed={Stopwatch.GetElapsedTime(started)}");
            }

            Task<HttpResponseMessage> Reply(string body, int code = 200)
            {
                status = code;
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)code) { RequestMessage = request, Content = new StringContent(body) });
            }
        }

        private string Compare(string from, string fork, int behind, Change change, string head)
        {
            var commits = new List<object>();
            void Add(string sha, params string[] parents) => commits.Add(new { sha, parents = parents.Select(p => new { sha = p }) });
            if (from != S && (head == S || !_history.Rewrite))
                Add(S, M0);
            if (head == H && _history.OldGap > _history.Gap)
            {
                var parent = M0;
                if (from == S)
                {
                    for (var n = 1; n <= _history.OldGap - _history.Gap; n++)
                    {
                        var next = n == _history.OldGap ? B : History.BaseCommit(n);
                        Add(next, parent);
                        parent = next;
                    }
                }
                Add(X, S, _history.Fork);
                Add(H, X);
            }
            else if (head == H)
                Add(H, _history.Rewrite ? M0 : S);
            var json = new Dictionary<string, object>
            {
                ["base_commit"] = new { sha = from }, ["ahead_by"] = commits.Count, ["behind_by"] = behind, ["commits"] = commits,
            };
            if (from != S || Fault != Failure.Unknown)
                json["merge_base_commit"] = new { sha = fork };
            if (from != S || !OmitFiles)
                json["files"] = change.Files.Take(300).Select(FileJson);
            return JsonSerializer.Serialize(json);
        }

        private static object FileJson(CodeHostChangedFile file) => new
        {
            filename = file.Path, previous_filename = file.PreviousPath, additions = file.Additions, deletions = file.Deletions,
            status = file.Status == CodeHostFileStatus.Deleted ? "removed" : file.Status.ToString().ToLowerInvariant(),
        };
    }
}
