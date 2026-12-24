using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private static readonly string BaseMergeSha = new('1', 40);
    private static readonly string FixLeaseSha = new('2', 40);
    private static readonly string FixTestSha = new('3', 40);
    private static readonly string FixFlagSha = new('4', 40);
    private const string FlagAnchor = "_released = true;";

    private const string ChangelogDiff = """
        diff --git a/docs/CHANGELOG.md b/docs/CHANGELOG.md
        --- a/docs/CHANGELOG.md
        +++ b/docs/CHANGELOG.md
        @@ -1,1 +1,2 @@
         # Changes
        +- Base: a change from main
        """;

    // F1: the anchor line stays where it was; the fix edits the line above it.
    private const string FixLeaseDiff = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -11,3 +11,3 @@ public sealed class Lease
             {
        -        try { await _db.SaveChangesAsync(ct); }
        +        try { await _db.SaveChangesAsync(ct); await _flush; }
                 finally { _lock.Release(); }
        """;

    // F2: a test is added; the anchor line moves down.
    private const string FixTestDiff = """
        diff --git a/tests/LeaseTests.cs b/tests/LeaseTests.cs
        --- a/tests/LeaseTests.cs
        +++ b/tests/LeaseTests.cs
        @@ -1,2 +1,5 @@
        +using Xunit;
        +
         // covers the release
         public class LeaseTests { }
        +public class LeaseReleaseTests { [Fact] public void Save_releases_after_flush() { } }
        """;

    // F3: the flagged line is rewritten.
    private const string FixFlagDiff = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -12,3 +12,3 @@ public sealed class Lease
                 try { await _db.SaveChangesAsync(ct); await _flush; }
                 finally { _lock.Release(); }
        -        _released = true;
        +        Volatile.Write(ref _released, true);
        """;

    // GitHub #163: the PR's whole diff after the merge and the three fixes (the base's changelog is not in it).
    private const string FixedPrDiff = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -10,4 +10,6 @@ public sealed class Lease
             public async Task SaveAsync(CancellationToken ct)
             {
        -        await _db.SaveChangesAsync(ct);
        +        try { await _db.SaveChangesAsync(ct); await _flush; }
        +        finally { _lock.Release(); }
        +        Volatile.Write(ref _released, true);
             }
        diff --git a/tests/LeaseTests.cs b/tests/LeaseTests.cs
        new file mode 100644
        --- /dev/null
        +++ b/tests/LeaseTests.cs
        @@ -0,0 +1,5 @@
        +using Xunit;
        +
        +// covers the release
        +public class LeaseTests { }
        +public class LeaseReleaseTests { [Fact] public void Save_releases_after_flush() { } }
        """;

    /// <summary>
    /// GitHub #115 acceptance: round 1 posts three findings (two with threads, one nit in the summary only). The author merges
    /// the base into the PR, then pushes one fix commit per finding. Delta scopes the round to the files whose PR diff changed
    /// against round 1's (GitHub #163: the base moved, so an interdiff), and
    /// fix-verify still checks every open finding against the author's own commits, leaving the merge's base files out: all
    /// three end Fixed, each with its commit and line, the two threads are resolved, the summary-only finding's verdict is in
    /// the round's PR summary, and route counts no open finding.
    /// </summary>
    [Test]
    public async Task A_base_merge_and_three_fix_commits_end_with_three_fixed_findings_with_evidence_and_resolved_threads()
    {
        const int number = 11501;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."),
            new ScriptedFinding("SEED-0006", "minor", 0.9, "tests/LeaseTests.cs", TestsAnchor, "No test covers the release",
                "Add a test that saves and asserts the release."),
            new ScriptedFinding("SEED-0001", "nit", 0.8, "src/Lease.cs", FlagAnchor, "Flag write needs a barrier",
                "Use Volatile.Write so readers see it."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var run = await WaitForAsync(client, id, "AwaitingFixes");
        Node(run, 1, "fix-verify").GetProperty("status").GetString().ShouldBe("Skipped", "nothing to verify on the first iteration");
        var findings = await FindingsAsync(client, id);
        findings.Keys.Order().ShouldBe(["F1", "F2", "F3"]);
        findings["F3"].GetProperty("severity").GetString().ShouldBe("Nit");
        pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.Count).ShouldBe(2, "F3 is a round-1 nit, listed in the summary only");

        // The author merges the base into the PR, then pushes one fix per finding.
        pr.Commits.AddRange(
        [
            new CodeHostCommit(BaseSha, [], "Base"),
            new CodeHostCommit(HeadSha, [BaseSha], "Release the lease after the save"),
            new CodeHostCommit(MovedBaseSha, [BaseSha], "Changelog on main"),
            new CodeHostCommit(BaseMergeSha, [HeadSha, MovedBaseSha], "Merge branch 'main' into fix/pr-11501"),
            new CodeHostCommit(FixLeaseSha, [BaseMergeSha], "Flush before releasing the lease"),
            new CodeHostCommit(FixTestSha, [FixLeaseSha], "Test that the save releases after the flush"),
            new CodeHostCommit(FixFlagSha, [FixTestSha], "Write the released flag with Volatile.Write"),
        ]);
        IReadOnlyList<CodeHostChangedFile> changelog = [new("docs/CHANGELOG.md", CodeHostFileStatus.Modified, 1, 0)];
        pr.Ranges[(HeadSha, BaseMergeSha)] = (changelog, ChangelogDiff);
        pr.Ranges[(HeadSha, MovedBaseSha)] = (changelog, ChangelogDiff);
        pr.Ranges[(BaseMergeSha, FixLeaseSha)] = ([new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixLeaseDiff);
        pr.Ranges[(FixLeaseSha, FixTestSha)] = ([new("tests/LeaseTests.cs", CodeHostFileStatus.Modified, 3, 0)], FixTestDiff);
        pr.Ranges[(FixTestSha, FixFlagSha)] = ([new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixFlagDiff);
        factory.Decisions
            .Pick(ReviewFixVerifier.VerdictName("F1"), "fixed", DecisionQuestionKind.Choice).Pick(ReviewFixVerifier.CiteName("F1"), "src/Lease.cs:12", DecisionQuestionKind.Choice)
            .Pick(ReviewFixVerifier.VerdictName("F2"), "fixed", DecisionQuestionKind.Choice).Pick(ReviewFixVerifier.CiteName("F2"), "tests/LeaseTests.cs:5", DecisionQuestionKind.Choice)
            .Pick(ReviewFixVerifier.VerdictName("F3"), "fixed", DecisionQuestionKind.Choice);
        // GitHub #163: round 1's PR diff (base...head), and the PR's diff now, which both files' fixes changed.
        pr.Ranges[(BaseSha, HeadSha)] = (Files, Diff);
        pr.Diff = FixedPrDiff;
        pr.MergeBaseIn(MovedBaseSha, FixFlagSha);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        run = await WaitForGateAsync(client, id, "MergeGate");
        Node(run, 2, "delta").GetProperty("outcome").GetString().ShouldBe("incremental", "the base moved: the round reviews the author's change (interdiff)");
        Node(run, 2, "delta").GetProperty("summary").GetString()!
            .ShouldContain($"base moved; reviewing 2 files the author changed since {HeadSha[..7]} (0 files unchanged against the previous round)");
        var fixVerify = Node(run, 2, "fix-verify");
        fixVerify.GetProperty("status").GetString().ShouldBe("Succeeded");
        fixVerify.GetProperty("summary").GetString()!.ShouldContain("3 fixed");
        fixVerify.GetProperty("model").GetString().ShouldBe(ScriptedDecisions.Model);
        Node(run, 2, "route").GetProperty("outcome").GetString().ShouldBe("clean", "route counts findings after the fix check");
        var order = Outcomes(run, 2).Select(o => o.Node).ToList();
        order.IndexOf("fix-verify").ShouldBeLessThan(order.IndexOf("route"));

        // Each finding is Fixed with a bot event naming its own fix commit and line.
        findings = await FindingsAsync(client, id);
        foreach (var (key, commit, line) in new[] { ("F1", FixLeaseSha, "src/Lease.cs:12"), ("F2", FixTestSha, "tests/LeaseTests.cs:5"), ("F3", FixFlagSha, "src/Lease.cs:14") })
        {
            findings[key].GetProperty("status").GetString().ShouldBe("Fixed", key);
            var fixedEvent = findings[key].GetProperty("events").EnumerateArray().Single(e => e.GetProperty("action").GetString() == "Fixed");
            fixedEvent.GetProperty("text").GetString()!.ShouldContain($"In `{commit[..7]}` at `{line}`", Case.Sensitive, key);
        }

        // The two threads get the verdict and are resolved; the summary-only finding has no thread to sync to.
        await WaitForFindingAsync(client, id, "F1", f => f.GetProperty("syncState").GetString() == "Synced");
        await WaitForFindingAsync(client, id, "F2", f => f.GetProperty("syncState").GetString() == "Synced");
        pr.Read(p => p.Resolved.ToList()).ShouldBe(["t1", "t2"], ignoreOrder: true);
        pr.Read(p => p.Replies.Where(r => r.Body.StartsWith("Fixed.", StringComparison.Ordinal)).Select(r => r.CommentId).ToList())
            .ShouldBe(["c1", "c2"], ignoreOrder: true);
        (await FindingsAsync(client, id))["F3"].GetProperty("events").EnumerateArray()
            .Single(e => e.GetProperty("action").GetString() == "Fixed").GetProperty("syncState").GetString().ShouldBe("NotApplicable");

        // The round's PR summary carries every verdict, the summary-only F3's included, though round 2 raised nothing new.
        var reviews = pr.Read(p => p.Reviews.ToList());
        reviews.Count.ShouldBe(2, "round 2 posts its summary for the fix verdicts");
        var summary = reviews[1].Body;
        summary.ShouldContain($"F1 fixed in `{FixLeaseSha[..7]}` at `src/Lease.cs:12`");
        summary.ShouldContain($"F3 fixed in `{FixFlagSha[..7]}` at `src/Lease.cs:14`");
        var verifiedLine = $"Verified fixed: F1 ({FixLeaseSha[..7]}, src/Lease.cs:12)";
        factory.Reviewer.Requests.Where(r => r.PrNumber == number && r.Round == 2)
            .ShouldAllBe(r => r.Pack.Contains(verifiedLine));

        // The node records each verdict with its evidence and model; the merge's base files are not evidence.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var runId = Guid.Parse(id);
            var row = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.RunId == runId && n.NodeId == "fix-verify" && n.Iteration == 2);
            var report = ReviewWalk.Output<FixVerifyReport>(row).ShouldNotBeNull();
            report.Method.ShouldBe("interdiff");
            report.Note!.ShouldContain("1 commits the merges brought in were left out");
            report.Verdicts.Select(v => (v.Key, v.Verdict)).ShouldBe([("F1", "fixed"), ("F2", "fixed"), ("F3", "fixed")]);
            foreach (var verdict in report.Verdicts)
            {
                verdict.Confidence.ShouldBe(0.9);
                verdict.Model.ShouldBe(ScriptedDecisions.Model);
                var evidence = verdict.Evidence.ShouldNotBeNull();
                evidence.Commits.ShouldNotBeEmpty(verdict.Key);
                evidence.Hunks.ShouldNotBeEmpty(verdict.Key);
                evidence.Hunks.ShouldNotContain(h => h.Path == "docs/CHANGELOG.md");
                evidence.Commits.ShouldNotContain(c => c.Sha == BaseMergeSha, "the merge brought only base files");
            }

            report.Verdicts.Single(v => v.Key == "F1").Evidence!.RelatedFiles.ShouldBe(["tests/LeaseTests.cs"], "the test file of src/Lease.cs");
        }

        factory.Decisions.Requests.ShouldContain(r => r.Questions.Any(q => q.Name == ReviewFixVerifier.VerdictName("F3"))
            && !r.State.Contains("CHANGELOG", StringComparison.Ordinal));
    }

    /// <summary>
    /// GitHub #115 item 6: the finish check runs the fix check before the anchor rule. The flagged line is still in the file at
    /// the merged head, so the anchor rule alone would keep the finding open; the fix check's confident verdict fixes it and
    /// resolves its thread, and the finish report carries the fix check.
    /// </summary>
    [Test]
    public async Task On_merge_the_fix_check_fixes_a_finding_whose_line_stayed_and_resolves_its_thread()
    {
        const int number = 11502;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");

            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[(FixedHeadSha, "src/Lease.cs")] = "namespace Leasing;\n\nawait _flush;\n" + LeaseAnchor + "\n";
            factory.Decisions.Pick(ReviewFixVerifier.VerdictName("F1"), "fixed", DecisionQuestionKind.Choice);
            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            pr.Merge();
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

            var run = await WaitForAsync(client, id, "Merged");
            var f1 = await WaitForFindingAsync(client, id, "F1", f => f.GetProperty("syncState").GetString() == "Synced");
            f1.GetProperty("status").GetString().ShouldBe("Fixed", "the line stayed, but the fix check says the defect is gone");
            f1.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("action").GetString() == "Fixed")
                .GetProperty("text").GetString()!.ShouldContain($"In `{FixedHeadSha[..7]}` at `src/Lease.cs:12`");
            pr.Read(p => p.Resolved.ToList()).ShouldBe(["t1"]);
            var finish = run.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == "review-run-finish");
            finish.GetProperty("summary").GetString()!.ShouldContain("1 fixed, 0 still open");

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var runId = Guid.Parse(id);
            var row = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.RunId == runId && n.NodeId == "review-run-finish");
            var report = JsonSerializer.Deserialize<ReviewFinishReport>(row.OutputJson!).ShouldNotBeNull();
            var check = report.FixCheck.ShouldNotBeNull();
            check.Method.ShouldBe("range", "the scripted host lists no commits, so one diff since the reviewed head is used");
            check.Verdicts.ShouldHaveSingleItem().Evidence!.Anchor.State.ShouldBe("moved", "the flagged line is still there, on another line");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }

    /// <summary>
    /// GitHub #384: the flagged line is gone at the merged head, which used to be enough for Fixed, but the fix check said "possibly partly
    /// fixed (p=0.49)". The finding stays open, marked partly fixed, and its thread is not resolved.
    /// </summary>
    [Test]
    public async Task GH384_a_merge_does_not_fix_a_finding_last_rated_possibly_partly_fixed()
    {
        const int number = 38401;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");

            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[(FixedHeadSha, "src/Lease.cs")] = "namespace Leasing;\n\nawait _flush;\n";
            factory.Decisions.Pick(ReviewFixVerifier.VerdictName("F1"), "partly", DecisionQuestionKind.Choice, confidence: 0.49);
            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            pr.Merge();
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

            var run = await WaitForAsync(client, id, "Merged");
            var f1 = await WaitForFindingAsync(client, id, "F1", f => f.GetProperty("syncState").GetString() == "Synced");
            f1.GetProperty("status").GetString().ShouldBe("Open");
            f1.GetProperty("partlyFixed").GetBoolean().ShouldBeTrue();
            f1.GetProperty("events").EnumerateArray().ShouldNotContain(e => e.GetProperty("action").GetString() == "Fixed");
            pr.Read(p => p.Resolved.ToList()).ShouldBeEmpty();
            pr.Read(p => p.Replies.Count(r => r.CommentId == "c1")).ShouldBe(1, "the fix check's own reply is the last word; the merge adds no second one");
            run.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == "review-run-finish")
                .GetProperty("summary").GetString()!.ShouldContain("0 fixed, 1 still open");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }
}
