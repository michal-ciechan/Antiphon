using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #350 (CARD-2649): one walk across delta scope (#347), placement (#348) and disputes (#349) for a PR branch that merges its
/// base, where the base added an unrelated endpoint. A real repository answers every range, comparison and commit list through the Local
/// git adapter (<see cref="ScriptedGitBacking"/>), so merge bases are git's own; reviews, threads and replies stay scripted. The reviewer
/// reports a finding on every added line carrying a marker in the pack it was sent, and in round 2 also reports two findings on the merged
/// files it was never sent (read from outside its pack). Under CARD-2651's placement, the one the verifier rates unrelated stays open as
/// summary advice (counted in openAdvice, never a thread, never blocking) rather than vanishing from the counts.
/// </summary>
public partial class ReviewEndToEndApiTests
{
    private const string AuthorFile = "app/A.cs", BaseEndpoint = "api/Endpoint.cs", BaseController = "api/Controller.cs";
    private const string AuthorMarker = "AUTHOR_MARKER", BaseMarker = "BASE_MARKER";
    private const string UnrelatedTitle = "Delete has no authorization check", FooledTitle = "Controller ignores the cancellation token";
    private const string NotThisPr = "Not due to this PR.";

    /// <summary>A real merge-from-base history: M0 on main, H1 on the PR branch, base commits M1 and M2, the merge X and H2.</summary>
    private sealed record MergedHistory(string M0, string H1, string M2, string X, string H2, string H1Rebased, string H2Rebased);

    [GeneratedRegex(@"^diff --git a/(?<path>\S+) b/\S+$")]
    private static partial Regex PackFileHeader();

    /// <param name="variant">
    /// <c>behind</c>: the recorded base is already M2 in round 1 (the PR is behind when it opens). <c>moved</c>: the base moves to M2 only
    /// after round 1. <c>rebase</c>: the author rebases onto M2 and force-pushes instead of merging (the #163 interdiff path).
    /// </param>
    [Test]
    [Arguments("behind")]
    [Arguments("moved")]
    [Arguments("rebase")]
    public async Task C2649_Merged_base_endpoint(string variant)
    {
        var number = variant switch { "behind" => 264901, "moved" => 264902, _ => 264903 };
        using var repo = new ScratchGitRepo("c2649");
        var history = await MergedHistoryAsync(repo, baseAtM2: variant == "behind");
        var local = new LocalGitCodeHost(factory.Services.GetRequiredService<GitWorkspaceService>());
        var git = new ScriptedGitBacking(local, repo.Path);
        var roundOneBase = variant == "behind" ? history.M2 : history.M0;
        var roundOneTarget = new CodeHostTarget("github", ReviewHost.Local, ScopeRepo, LocalPath: repo.Path);
        var opening = new CodeHostRange(roundOneBase, history.H1);
        var pr = factory.Host.Open(number, "Value accessor", "dana", roundOneBase, history.H1,
            await local.ListChangedFilesAsync(roundOneTarget, opening, default), await local.GetDiffAsync(roundOneTarget, opening, default));
        pr.Git = git;
        pr.BaseTip = pr.MergeBase = roundOneBase;
        pr.Files.Select(f => f.Path).ShouldBe([AuthorFile], "round-1-inventory");

        var head = variant == "rebase" ? history.H2Rebased : history.H2;
        var authorLine = await LineOfAsync(repo, history.H1, AuthorFile, AuthorMarker);
        var endpointLine = await LineOfAsync(repo, history.M2, BaseEndpoint, BaseMarker);
        var controllerLine = await LineOfAsync(repo, history.M2, BaseController, BaseMarker);
        Report[] injected =
        [
            // Rated unrelated (the live verdict): summary advice, never a thread, never blocking (#348).
            new(new("SEED-0002", "major", 0.55, BaseEndpoint, endpointLine.Text, UnrelatedTitle, "Check the caller's role."), 0.50, 0.08),
            // A fooled verifier: the finding earns a thread, and the author's "not this PR" dispute must still be conceded (#349).
            new(new("SEED-0001", "major", 0.90, BaseController, controllerLine.Text, FooledTitle, "Pass the token through."), 0.90, 0.90),
        ];

        await WithMergedBaseAsync(number, injected, async client =>
        {
            var id = await StartAsync(client, ScopeRepo, number);
            await WaitForAsync(client, id, "AwaitingFixes");
            var first = pr.Read(p => p.AcceptedReviews.Values.Single());
            first.Review.CommitSha.ShouldBe(history.H1);
            var authorThread = first.Posted.Comments.Single();
            (authorThread.Path, authorThread.Line).ShouldBe((AuthorFile, authorLine.Line), "round-1-thread");
            RoundPacks(1).ShouldAllBe(pack => !pack.Contains(BaseMarker), "round-1-packs");

            if (variant != "behind")
                await repo.GitAsync("branch", "-f", "main", history.M2);
            var fixedLine = await LineOfAsync(repo, head, AuthorFile, "Value()");
            factory.Decisions.Categorise(externalContract: 0.1)
                .Pick(ReviewFixVerifier.VerdictName("F1"), "fixed", DecisionQuestionKind.Choice)
                .Pick(ReviewFixVerifier.CiteName("F1"), $"{AuthorFile}:{fixedLine.Line}", DecisionQuestionKind.Choice);
            lock (pr)
            {
                pr.BaseSha = pr.BaseTip = pr.MergeBase = history.M2;
                pr.HeadSha = head;
            }
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            await WaitForNodeAsync(client, id, 2, "route");

            await using var reader = factory.Services.CreateAsyncScope();
            var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
            var runId = Guid.Parse(id);
            var nodes = await db.ReviewNodeExecutions.AsNoTracking().Where(n => n.RunId == runId && n.Iteration == 2 && n.ItemKey == null)
                .OrderBy(n => n.Sequence).ToListAsync();
            ReviewNodeExecution Latest(string name) => nodes.Last(n => n.NodeId == name);

            // 1. Scope: round 2 reviews the author's own change, whichever way the base arrived.
            var delta = Latest("delta");
            delta.Outcome.ShouldBe("incremental", "delta-mode");
            using (var output = JsonDocument.Parse(delta.OutputJson!))
            {
                output.RootElement.GetProperty("files").GetInt32().ShouldBe(1, $"delta-scope {delta.Summary}");
                output.RootElement.TryGetProperty("interdiff", out _).ShouldBeTrue($"delta-interdiff {delta.Summary}");
            }
            delta.Summary!.ShouldContain(AuthorFile);
            delta.Summary.ShouldNotContain(BaseEndpoint);
            delta.Summary.ShouldNotContain(BaseController);
            var packs = RoundPacks(2);
            packs.ShouldNotBeEmpty();
            packs.ShouldContain(pack => pack.Contains(AuthorFile), "round-2-author-pack");
            foreach (var pack in packs)
            {
                pack.ShouldNotContain(BaseEndpoint, Case.Sensitive, "round-2-packs");
                pack.ShouldNotContain(BaseController, Case.Sensitive, "round-2-packs");
                pack.ShouldNotContain(BaseMarker, Case.Sensitive, "round-2-packs");
            }

            // 2. Findings: nothing from the packs touches api/*; only the two injected findings do.
            var collate = ReviewWalk.Output<CollateOutput>(Latest("collate")).ShouldNotBeNull();
            collate.Candidates.Where(c => c.File.StartsWith("api/", StringComparison.Ordinal)).Select(c => c.Title)
                .ShouldBe([UnrelatedTitle, FooledTitle], ignoreOrder: true, "api-candidates");
            collate.Candidates.ShouldAllBe(c => !c.InDiff || c.File == AuthorFile, "api-out-of-diff");
            var publish = ReviewWalk.Output<PublishOutput>(Latest("publish")).ShouldNotBeNull();
            var route = ReviewWalk.Output<RouteOutput>(Latest("route")).ShouldNotBeNull();
            var findings = await db.ReviewFindings.AsNoTracking().Where(f => f.RunId == runId).ToListAsync();
            findings.Single(f => f.RoundRaised == 1).Status.ShouldBe(ReviewFindingStatus.Fixed, "round-1-fixed");
            findings.Where(f => f.RoundRaised == 2).Select(f => f.Title).ShouldBe([UnrelatedTitle, FooledTitle], ignoreOrder: true);

            // 3. Placement: the finding the verifier rated unrelated is summary advice: no thread, no proxy, not open blocking work.
            var unrelated = findings.Single(f => f.Title == UnrelatedTitle);
            var receipt = pr.Read(p => p.AcceptedReviews[publish.ReviewId.ShouldNotBeNull()]);
            receipt.Review.CommitSha.ShouldBe(head);
            AdviceOnly(unrelated, receipt, "low worth 0.08");
            publish.Proxied.ShouldNotContain(unrelated.Key);
            publish.Inline.ShouldNotContain(unrelated.Key);
            route.BlockingKeys.ShouldNotContain(unrelated.Key);

            // 4. Disputes: the fooled verifier's finding got a thread; "not this PR" on it is conceded as out of scope.
            var fooled = findings.Single(f => f.Title == FooledTitle);
            route.BlockingKeys.ShouldBe([fooled.Key], "fooled-blocks-before-dispute");
            var host = ReviewProxyAnchor.Read(fooled.HostAnchorJson).ShouldNotBeNull("fooled-proxied");
            host.Path.ShouldBe(AuthorFile);
            var posted = receipt.Posted.Comments.Single(c => c.Path == host.Path && c.Line == host.Line);
            await WaitForAsync(client, id, "AwaitingFixes");
            factory.Host.Threads[number] =
            [
                new CodeHostReviewThread(posted.ThreadId, IsResolved: false, IsOutdated: false, host.Path, host.Line,
                [
                    new CodeHostThreadComment(posted.CommentId, ReviewWalk.BotLogin, $"**{fooled.Key}** {FooledTitle}", DateTime.UtcNow.AddMinutes(-2), null),
                    new CodeHostThreadComment("r264900", "dana", NotThisPr, DateTime.UtcNow.AddMinutes(-1), null, "MEMBER"),
                ]),
            ];
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var dismissed = await WaitForFindingAsync(client, id, fooled.Key, f => f.GetProperty("status").GetString() != "Open");
            dismissed.GetProperty("status").GetString().ShouldBe("Dismissed", "dispute-conceded");
            var settlement = dismissed.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("text").GetString() ?? "").ToList();
            settlement.ShouldContain(text => text.Contains(NotThisPr), "dispute-imported");
            settlement.ShouldContain(text => text.Contains($"{BaseController}:{controllerLine.Line}") && text.Contains("outside"), "dispute-reason");
            await ScopeCountsAsync(client, id, 1, 1, 0, 0, label: "after-dispute");
        });

        async Task<(int Line, string Text)> LineOfAsync(ScratchGitRepo at, string sha, string path, string marker)
        {
            var lines = (await at.GitReadAsync("show", $"{sha}:{path}")).Split('\n');
            var index = Array.FindIndex(lines, l => l.Contains(marker, StringComparison.Ordinal));
            index.ShouldBeGreaterThanOrEqualTo(0, $"{marker} in {path} at {sha}");
            return (index + 1, lines[index].Trim());
        }

        List<string> RoundPacks(int iteration) =>
            factory.Reviewer.Requests.Where(r => r.PrNumber == number && r.Iteration == iteration).Select(r => r.Pack).ToList();
    }

    /// <summary>
    /// The history, with real SHAs: M0 (main) holds <see cref="AuthorFile"/> and <see cref="BaseController"/>; H1 (the PR branch) marks
    /// a line of A; M1 adds <see cref="BaseEndpoint"/> and M2 edits the controller, both with <see cref="BaseMarker"/>; X merges M2 into
    /// the branch and H2 replaces A's marked line. H1' and H2' are the same two author commits rebased onto M2.
    /// </summary>
    private static async Task<MergedHistory> MergedHistoryAsync(ScratchGitRepo repo, bool baseAtM2)
    {
        async Task<string> CommitAsync(string message, params (string Path, string Text)[] files)
        {
            foreach (var (path, text) in files)
            {
                var full = Path.Combine(repo.Path, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, text);
                await repo.GitAsync("add", "--", path);
            }
            await repo.GitAsync("commit", "-q", "-m", message);
            return (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        }

        static string Author(string body) => $"namespace App;\n\npublic sealed class A\n{{\n{body}\n    public int Count {{ get; set; }}\n}}\n";
        await repo.GitAsync("checkout", "-q", "-B", "main");
        var m0 = await CommitAsync("Base", (AuthorFile, Author("    public int Size() => 0;")),
            (BaseController, "namespace Api;\n\npublic sealed class Controller\n{\n    public void Read() { }\n}\n"));
        await repo.GitAsync("checkout", "-q", "-b", "pr");
        var h1 = await CommitAsync("Add a marked accessor", (AuthorFile, Author($"    public int Size() => 0; // {AuthorMarker}")));
        await repo.GitAsync("checkout", "-q", "-b", "upstream", m0);
        await CommitAsync("Add the delete endpoint", (BaseEndpoint, $"namespace Api;\n\npublic sealed class Endpoint\n{{\n    public void Delete() {{ }} // {BaseMarker}\n}}\n"));
        var m2 = await CommitAsync("Read with a token",
            (BaseController, $"namespace Api;\n\npublic sealed class Controller\n{{\n    public void Read(CancellationToken ct) {{ }} // {BaseMarker}\n}}\n"));
        await repo.GitAsync("checkout", "-q", "pr");
        await repo.GitAsync("merge", "-q", "--no-ff", "-m", "Merge main", "upstream");
        var x = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        var h2 = await CommitAsync("Replace the marked accessor", (AuthorFile, Author("    public int Value() => 0;")));
        await repo.GitAsync("checkout", "-q", "-b", "rebased", m2);
        await repo.GitAsync("cherry-pick", h1);
        var h1Rebased = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        await repo.GitAsync("cherry-pick", h2);
        var h2Rebased = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        await repo.GitAsync("checkout", "-q", "--detach", m0);
        await repo.GitAsync("branch", "-f", "main", baseAtM2 ? m2 : m0);
        return new(m0, h1, m2, x, h2, h1Rebased, h2Rebased);
    }

    /// <summary>
    /// The reviewer and verifier for <paramref name="number"/>: every reviewer group of the correctness check reports a finding on each
    /// added line with a marker in the diff it was sent; in round 2 the groups also report <paramref name="injected"/>, which they were not
    /// sent. The verifier answers the injected findings' facts and worth; everything else holds at 0.9.
    /// </summary>
    private async Task WithMergedBaseAsync(int number, Report[] injected, Func<HttpClient, Task> test)
    {
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var prior = (policy.ProxyAnchorPicker, policy.WorthDemotedInline, policy.SummaryOnlyDetails, policy.WorthAdviceBelow);
        var respond = factory.Reviewer.Respond;
        var prompted = factory.Completions.Prompted;
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(0.9, 0.8, 0.8, 0.8);
        try
        {
            (policy.ProxyAnchorPicker, policy.WorthDemotedInline, policy.SummaryOnlyDetails, policy.WorthAdviceBelow) = ("rules", false, true, null);
            factory.Reviewer.Respond = request =>
            {
                if (request.PrNumber != number)
                    return null;
                var found = new List<ScriptedFinding>();
                if (request.AssignedChecks.Contains("SEED-0001"))
                    found.AddRange(MarkedLines(request.Pack));
                if (request.Iteration == 2)
                    found.AddRange(injected.Select(r => r.Finding).Where(f => request.AssignedChecks.Contains(f.Check)));
                return ReviewAgentResult.Completed(ScriptedReviewer.Document(request.AssignedChecks, found));
            };
            // A marker finding on any file holds (0.9); so a wrong scope that sends api/* reaches the scope assertions, not a verify fault.
            Report[] answered = [.. injected, .. new[] { AuthorFile, BaseEndpoint, BaseController }
                .Select(file => new Report(new("SEED-0001", "major", 0.95, file, "", MarkerTitle(file), ""), 0.9, 0.9))];
            factory.Completions.Prompted = (request, options, _) => Task.FromResult(ScopeAnswer(request, options, answered, 2));
            await WithProxyAnchorAsync("any-file", test);
        }
        finally
        {
            (policy.ProxyAnchorPicker, policy.WorthDemotedInline, policy.SummaryOnlyDetails, policy.WorthAdviceBelow) = prior;
            factory.Completions.Prompted = prompted;
            factory.Reviewer.Respond = respond;
        }
    }

    private static string MarkerTitle(string file) => $"Marker left in {file}";

    /// <summary>A finding on each added line that carries a marker, in whatever diff the pack holds, named by its file.</summary>
    private static IEnumerable<ScriptedFinding> MarkedLines(string pack)
    {
        string? file = null;
        foreach (var raw in pack.ReplaceLineEndings("\n").Split('\n'))
        {
            if (PackFileHeader().Match(raw) is { Success: true } header)
                file = header.Groups["path"].Value;
            else if (file is not null && raw.StartsWith('+') && !raw.StartsWith("+++", StringComparison.Ordinal) && raw.Contains("_MARKER", StringComparison.Ordinal))
                yield return new ScriptedFinding("SEED-0001", "major", 0.95, file, raw[1..].Trim(), MarkerTitle(file), "Remove the marker.");
        }
    }
}
