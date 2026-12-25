using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string ScopeRepo = "acme/widgets";
    private const string ScopeFlag = "out-of-diff-advice";
    private const string Endpoint = "api/Endpoint.cs";
    private const string Guide = "docs/lease.md";
    private const string StaleGuide = "The guide describes the old release order";
    private const string LeasePath = "src/Lease.cs";
    private const string TestPath = "tests/LeaseTests.cs";

    private sealed record Report(ScriptedFinding Finding, double? Facts, double? Worth, string? Flag = null, string? Duplicate = null);

    private static string ScopeSha(int number, int step = 1) => $"{number:x6}{step:x2}".PadRight(40, '0');

    // Only the named iteration gets the injected findings. Preserve the reviewer's checks section, including passes.
    private async Task WithOutsideAsync(int number, int iteration, string picker, Report[] reports,
        Dictionary<string, string> files, Func<HttpClient, Task> test, ScriptedFinding? initial = null,
        bool inlineAdvice = false, bool oneLine = false, double? worthAdviceBelow = null, string? outOfDiff = "block", string? outOfDiffAtLeast = null)
    {
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var prior = (policy.ProxyAnchor, policy.ProxyAnchorPicker, policy.WorthDemotedInline, policy.SummaryOnlyDetails);
        var layout = (policy.SummaryShape, policy.SummaryLayout);
        var respond = factory.Reviewer.Respond;
        var prompted = factory.Completions.Prompted;
        var head = ScopeSha(number, iteration);
        factory.Services.GetRequiredService<IOptions<ReviewModelCacheSettings>>().Value.NormalizedMode.ShouldBe("off");
        policy.WorthAdviceBelow.ShouldBeNull();
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(0.9, 0.8, 0.8, 0.8);
        try
        {
            policy.ProxyAnchorPicker = picker;
            policy.WorthAdviceBelow = worthAdviceBelow;
            policy.WorthDemotedInline = inlineAdvice;
            policy.SummaryOnlyDetails = !oneLine;
            if (oneLine)
            {
                // The default footer has its own coverage fold (#327), independent of finding details.
                policy.SummaryShape = "layout";
                policy.SummaryLayout = new() { Collapsed = false, Sections = ["findings"] };
            }
            foreach (var (path, body) in files)
                factory.Host.FileContents[(head, path)] = body;
            factory.Reviewer.Respond = request =>
            {
                if (request.PrNumber != number)
                    return null;
                if (request.Iteration != iteration)
                    return initial is not null && request.AssignedChecks.Contains(initial.Check)
                        ? ReviewAgentResult.Completed(ScriptedReviewer.Document(request.AssignedChecks, [initial])) : null;
                var assigned = reports.Where(r => request.AssignedChecks.Contains(r.Finding.Check)).ToList();
                var document = ScriptedReviewer.Document(request.AssignedChecks, assigned.Select(r => r.Finding).ToList());
                foreach (var report in assigned.Where(r => r.Flag is not null))
                    document = document.Replace($"title: {report.Finding.Title}\n", $"title: {report.Finding.Title}\nflags: {report.Flag}\n");
                return ReviewAgentResult.Completed(document);
            };
            factory.Completions.Prompted = (request, options, _) =>
                Task.FromResult(ScopeAnswer(request, options, reports, iteration));
            await WithProxyAnchorAsync("any-file", test, outOfDiff, outOfDiffAtLeast);
        }
        finally
        {
            (policy.ProxyAnchor, policy.ProxyAnchorPicker, policy.WorthDemotedInline, policy.SummaryOnlyDetails) = prior;
            policy.WorthAdviceBelow = null;
            (policy.SummaryShape, policy.SummaryLayout) = layout;
            factory.Completions.Prompted = prompted;
            factory.Reviewer.Respond = respond;
            foreach (var path in files.Keys)
                factory.Host.FileContents.TryRemove((head, path), out _);
        }
    }

    private static CompletionResult? ScopeAnswer(CompletionRequest request, CompletionOptions options, Report[] reports, int iteration)
    {
        if (request.CorrelationId?.EndsWith($"-{iteration}", StringComparison.Ordinal) != true)
            return null;
        CompletionResult Reply(string id, string answers) => new($"@abf 1 decision-response/1.0\n=== response {id}\n{answers}=== end\n",
            new DecisionUsage(40, 20), 0.001m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model));
        if (request.Instructions.Contains(ReviewCrossCheckDedupe.SemanticMarker))
            return Reply(ReviewCrossCheckDedupe.SemanticRequestId, string.Concat(SameQuestion().Matches(request.Instructions)
                .Select(m => $"=== answer {m.Value}\nvalue: 0.01\nconfidence: 0.9\nreason: different defects\n")));

        var input = request.Inputs.SingleOrDefault(i => i.Name == "findings")?.Body;
        if (input is null)
            return null;
        if (request.Instructions.Contains(ReviewProxyModelPicker.Marker))
        {
            var choices = new StringBuilder();
            var used = new HashSet<string>();
            // A folded finding can itself contain a blank line before "Also raised by".
            foreach (var block in input.Split("host_f", StringSplitOptions.RemoveEmptyEntries))
            {
                var lines = ProxyCandidateLine().Matches(block).ToDictionary(m => m.Groups["at"].Value, m => m.Groups["id"].Value);
                var pick = block.Contains(StaleGuide) ? lines[$"{TestPath}:1"] : lines.Values.First(v => !used.Contains(v));
                used.Add(pick);
                var other = lines.Values.First(v => v != pick);
                choices.Append($"=== answer host_f{block.Split(':')[0]}\nvalue: {pick}\nconfidence: 0.90\nreason: exercises the release\n{pick} 0.80\n{other} 0.20\n");
            }
            return Reply(ReviewProxyModelPicker.RequestId, choices.ToString());
        }
        if (!request.Instructions.Contains("facts_"))
            return null;
        var rows = reports.Where(r => input.Contains(r.Finding.Title)).ToDictionary(r => CidBefore(input, r.Finding.Title).ToLowerInvariant());
        double? Score(string question)
        {
            var row = rows[question.Split('_')[1]];
            return question.StartsWith("facts_", StringComparison.Ordinal) ? row.Facts : row.Worth;
        }
        var answer = ScriptedCompletions.VerifyAnswer(request, options, name => Score(name)!.Value, name => Score(name) is not null);
        var text = answer.Text;
        foreach (var (cid, row) in rows)
        {
            if (row.Facts is null)
                text = text.Replace("=== end", $"=== answer facts_{cid}\nrefused: true\nreason: no context\n=== end");
            if (row.Duplicate is { } title)
            {
                var at = text.IndexOf($"=== answer worth_{cid}\n", StringComparison.Ordinal);
                text = text.Insert(text.IndexOf("scripted evidence", at, StringComparison.Ordinal), $"duplicate of {CidBefore(input, title)}. ");
            }
        }
        return answer with { Text = text };
    }

    private sealed record ScopeRound(CollateOutput Collate, VerifyOutput Verify, ReviewNodeExecution VerifyNode, PublishOutput Publish,
        RouteOutput Route, string? Outcome, List<ReviewFinding> Findings, ScriptedReviewReceipt Receipt, List<string> Picks)
    {
        public void CheckRoute(ScriptedPr pr, params string[] blocking)
        {
            Route.BlockingKeys.ShouldBe(blocking, ignoreOrder: true);
            Outcome.ShouldBe(blocking.Length == 0 ? "clean" : "findings");
            pr.Status("antiphon/review", Receipt.Review.CommitSha)!.State.ShouldBe(
                blocking.Length == 0 ? CodeHostStatusState.Success : CodeHostStatusState.Failure);
        }
    }

    private async Task<ScopeRound> ReadScopeAsync(HttpClient client, string id, int iteration, ScriptedPr pr, Report[] reports)
    {
        await WaitForNodeAsync(client, id, iteration, "route");
        var run = Guid.Parse(id);
        await using var reader = factory.Services.CreateAsyncScope();
        var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
        var nodes = await db.ReviewNodeExecutions.AsNoTracking().Where(n => n.RunId == run && n.Iteration == iteration && n.ItemKey == null)
            .OrderBy(n => n.Sequence).ToListAsync();
        ReviewNodeExecution Latest(string name) => nodes.Last(n => n.NodeId == name);
        var collate = ReviewWalk.Output<CollateOutput>(Latest("collate")).ShouldNotBeNull();
        var verify = ReviewWalk.Output<VerifyOutput>(Latest("verify")).ShouldNotBeNull();
        var publish = ReviewWalk.Output<PublishOutput>(Latest("publish")).ShouldNotBeNull();
        var route = Latest("route");
        var stored = await db.ReviewFindings.AsNoTracking().Where(f => f.RunId == run).ToListAsync();
        var receipt = pr.Read(p => p.AcceptedReviews[publish.ReviewId.ShouldNotBeNull()]);
        receipt.Target.Repo.ShouldBe(ScopeRepo);
        receipt.Target.PrNumber.ShouldBe(pr.Number);
        receipt.Review.CommitSha.ShouldBe(ScopeSha(pr.Number, iteration));
        var questions = factory.Completions.Requests.Single(r => r.CorrelationId == $"verify-{run:N}-{iteration}").Instructions;
        foreach (var report in reports)
        {
            var source = report.Finding;
            factory.Reviewer.Requests.ShouldContain(r => r.RunId == run && r.Iteration == iteration && r.AssignedChecks.Contains(source.Check));
            (collate.ShadowChecks ?? []).ShouldNotContain(c => c.Check == source.Check);
            if (collate.Dropped.Any(d => d.Title == source.Title))
                continue;
            var candidate = collate.Candidates.Single(c => c.Title == source.Title);
            candidate.Check.ShouldBe(source.Check);
            candidate.File.ShouldBe(source.File);
            candidate.Anchor.ShouldBe(source.Anchor);
            questions.ShouldContain($"facts_{candidate.Cid.ToLowerInvariant()}");
            questions.ShouldContain($"worth_{candidate.Cid.ToLowerInvariant()}");
            if (report.Facts is not null)
            {
                var assessment = verify.Assessments![candidate.Cid];
                assessment.Facts.ShouldBe(report.Facts);
                assessment.Worth.ShouldBe(report.Worth);
            }
        }
        var picks = factory.Completions.Requests.Where(r => r.CorrelationId == $"proxy-line-{run:N}-{iteration}"
            && r.Instructions.Contains(ReviewProxyModelPicker.Marker)).Select(r => r.Inputs.Single(i => i.Name == "findings").Body).ToList();
        return new(collate, verify, Latest("verify"), publish, ReviewWalk.Output<RouteOutput>(route).ShouldNotBeNull(),
            route.Outcome, stored, receipt, picks);
    }

    private static async Task<JsonElement> ScopeCountsAsync(HttpClient client, string id, int open, int advice, int below, int majors,
        int minors = 0, string label = "counts")
    {
        var list = await client.GetFromJsonAsync<JsonElement>("/api/review-runs");
        var row = list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == Guid.Parse(id));
        int Count(string property) => row.GetProperty(property).GetInt32();
        (Count("openAdvice"), Count("openBelowBar")).ShouldBe((advice, below), label);
        Count("openMajors").ShouldBe(majors, label);
        (Count("openFindings"), Count("openBlockers"), Count("openMinors"), Count("openNits")).ShouldBe((open, 0, minors, 0));
        return row;
    }

    private static void AdviceOnly(ReviewFinding row, ScriptedReviewReceipt receipt, string reason)
    {
        row.Flags.Count(f => f == ScopeFlag).ShouldBe(1);
        row.Placement.ShouldBe("summary");
        row.Status.ShouldBe(ReviewFindingStatus.Open);
        row.Posted.ShouldBeTrue();
        row.ExternalCommentId.ShouldBeNull();
        row.ExternalThreadId.ShouldBeNull();
        row.HostAnchorJson.ShouldBeNull();
        row.ExternalThreadUrl.ShouldBe(receipt.Posted.Url);
        row.ExternalThreadUrl?.ShouldNotContain("#discussion");
        receipt.Review.Body.ShouldContain(row.Title);
        receipt.Review.Body.ShouldContain(reason, Case.Insensitive);
        receipt.Review.Body.ShouldNotContain("This finding is about");
        receipt.Review.Comments.ShouldNotContain(c => c.Body.Contains(row.Title));
    }

    private static CodeHostReviewComment ThreadAt(ScriptedReviewReceipt receipt, ReviewFinding row, string path, int line)
    {
        var comment = receipt.Review.Comments.Single(c => c.Path == path && c.Line == line);
        comment.Body.ShouldContain(row.Title);
        var posted = receipt.Posted.Comments.Single(c => c.Path == path && c.Line == line);
        row.ExternalCommentId.ShouldBe(posted.CommentId);
        row.ExternalThreadId.ShouldBe(posted.ThreadId);
        row.Placement.ShouldBe("inline");
        return comment;
    }

    [Test]
    [Arguments("rules", null)]
    [Arguments("model", null)]
    [Arguments("rules", "blockersGate")]
    public async Task C2651_Merged_endpoint(string picker, string? mode)
    {
        // GitHub #381: code a merge brought in stays advice in the mode that would ask a person about a linked major.
        var number = mode is not null ? 381005 : picker == "model" ? 265102 : 265101;
        var a = ScopeSha(number, 0);
        var b = ScopeSha(number, 3);
        var h1 = ScopeSha(number);
        var merge = ScopeSha(number, 4);
        var h2 = ScopeSha(number, 2);
        const string before = """
            diff --git a/tests/LeaseTests.cs b/tests/LeaseTests.cs
            new file mode 100644
            --- /dev/null
            +++ b/tests/LeaseTests.cs
            @@ -0,0 +1,5 @@
            +class LeaseTests
            +{
            +    void Saves() { Save(); }
            +
            +}
            """;
        const string delta = """
            diff --git a/tests/LeaseTests.cs b/tests/LeaseTests.cs
            --- a/tests/LeaseTests.cs
            +++ b/tests/LeaseTests.cs
            @@ -3,1 +3,1 @@
            -    void Saves() { Save(); }
            +    void Saves() { Save(); AssertReleased(); }
            """;
        const string endpoint = """
            diff --git a/api/Endpoint.cs b/api/Endpoint.cs
            new file mode 100644
            --- /dev/null
            +++ b/api/Endpoint.cs
            @@ -0,0 +1,2 @@
            +CheckAccess();
            +ReadPage();
            """;
        var after = before.Replace("Save();", "Save(); AssertReleased();");
        IReadOnlyList<CodeHostChangedFile> tests = [new(TestPath, CodeHostFileStatus.Added, 5, 0)];
        IReadOnlyList<CodeHostChangedFile> api = [new(Endpoint, CodeHostFileStatus.Added, 2, 0)];
        IReadOnlyList<CodeHostChangedFile> fix = [new(TestPath, CodeHostFileStatus.Modified, 1, 1)];
        var pr = factory.Host.Open(number, "Test release", "dana", b, h1, tests, before);
        pr.MergeBase = a;
        pr.Commits.AddRange([new(a, [], "Base"), new(h1, [a], "Test release"), new(b, [a], "Add endpoint"),
            new(merge, [h1, b], "Merge main"), new(h2, [merge], "Assert release")]);
        pr.Heads[h1] = pr.Ranges[(b, h1)] = (tests, before);
        pr.Heads[h2] = pr.Ranges[(b, h2)] = (tests, after);
        pr.Ranges[(h1, merge)] = pr.Ranges[(h1, b)] = (api, endpoint);
        pr.Ranges[(merge, h2)] = (fix, delta);
        pr.Ranges[(h1, h2)] = ([.. api, .. fix], endpoint + "\n" + delta);
        Report[] reports =
        [
            new(new("SEED-0002", "major", 0.55, Endpoint, "CheckAccess();", "Missing access check", "Check the role."), 0.50, 0.08),
            new(new("SEED-0001", "major", 0.75, Endpoint, "ReadPage();", "Page index wraps", "Check the offset."), 0.50, 0.08),
        ];
        CodeHostComparison[] comparisons = [new(h1, h2, h1, 3, 0, [.. api, .. fix]), new(b, h1, a, 1, 1, tests), new(b, h2, b, 3, 0, tests)];
        try
        {
            foreach (var c in comparisons)
                factory.Host.PrComparisons[(ScopeRepo, c.FromSha, c.ToSha)] = c;
            await WithOutsideAsync(number, 2, picker, reports, new() { [Endpoint] = "CheckAccess();\nReadPage();\n" }, async client =>
            {
                var id = await StartAsync(client, ScopeRepo, number);
                await WaitForAsync(client, id, "AwaitingFixes");
                var original = pr.Read(p => p.AcceptedReviews.Values.Single());
                original.Review.CommitSha.ShouldBe(h1);
                var thread = original.Posted.Comments.Single();
                (thread.Path, thread.Line).ShouldBe((TestPath, 3));
                factory.Decisions.Categorise(picker == "model" ? 0.90 : 0.10)
                    .Pick(ReviewFixVerifier.VerdictName("F1"), "fixed", DecisionQuestionKind.Choice)
                    .Pick(ReviewFixVerifier.CiteName("F1"), $"{TestPath}:3", DecisionQuestionKind.Choice);
                pr.MergeBaseIn(b, merge);
                pr.Diff = after;
                pr.Push(h2, fix, delta);
                (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

                var round = await ReadScopeAsync(client, id, 2, pr, reports);
                var candidates = round.Collate.Candidates;
                candidates.Select(c => (c.File, c.Line, c.InDiff)).ShouldBe([(Endpoint, 1, false), (Endpoint, 2, false)], ignoreOrder: true);
                round.Verify.Kept.ShouldBe(candidates.Select(c => c.Cid), ignoreOrder: true);
                round.Verify.Decisions!.Select(d => d.Outcome).ShouldBe(["advice", "advice"], "endpoint-verdicts");
                var rows = round.Findings.Where(f => f.RoundRaised == 2).ToList();
                rows.Count(f => f.Flags.Contains(ScopeFlag)).ShouldBe(2, "endpoint-markers");
                (round.Picks.Count, round.Receipt.Review.Comments.Count).ShouldBe((0, 0), "endpoint-threads");
                round.Publish.Inline.ShouldBeEmpty();
                round.Publish.Proxied.ShouldBeEmpty();
                round.Publish.ProxyHosts.ShouldBeEmpty();
                round.Publish.SummaryOnly.ShouldBe(rows.Select(f => f.Key).Distinct(), ignoreOrder: true);
                var apiRows = await FindingsAsync(client, id);
                foreach (var candidate in candidates)
                {
                    var row = rows.Single(f => f.Title == candidate.Title);
                    row.CheckId.ShouldBe(candidate.Check);
                    row.Confidence.ShouldBe(candidate.Check == "SEED-0002" ? 0.55 : 0.75);
                    row.Severity.ShouldBe(ReviewSeverity.Major);
                    row.BypassesRoundBar.ShouldBe(candidate.Check == "SEED-0002");
                    (row.FilePath, row.LineStart).ShouldBe((Endpoint, candidate.Line));
                    (row.VerifierFacts, row.VerifierWorth).ShouldBe((0.50, 0.08));
                    var assessment = round.Verify.Assessments![candidate.Cid];
                    assessment.ShouldBe(new ReviewVerification(0.50, 0.08, "scripted evidence", "scripted evidence"));
                    round.Publish.VerificationByFinding![row.Key].ShouldBe(assessment);
                    AdviceOnly(row, round.Receipt, "low worth 0.08");
                    apiRows[row.Key].GetProperty("placementReason").GetString().ShouldContain("low worth 0.08");
                }
                round.Receipt.Review.Body.Split("low worth 0.08").Length.ShouldBe(3);
                var first = round.Findings.Single(f => f.RoundRaised == 1);
                first.Status.ShouldBe(ReviewFindingStatus.Fixed);
                (first.ExternalCommentId, first.ExternalThreadId).ShouldBe((thread.CommentId, thread.ThreadId));
                await using var scope = factory.Services.CreateAsyncScope();
                var iterations = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewIterations.AsNoTracking()
                    .Where(i => i.RunId == first.RunId).OrderBy(i => i.Iteration).ToListAsync();
                iterations.Select(i => (i.BaseSha, i.HeadSha)).ShouldBe([(b, h1), (b, h2)]);
                await ScopeCountsAsync(client, id, 2, 2, 0, 0, label: "endpoint-advice");
                round.CheckRoute(pr);
                var run = await WaitForGateAsync(client, id, picker == "model" ? "ApprovalGate" : "MergeGate");
                if (picker == "model")
                {
                    OpenGate(run, "ApprovalGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString())
                        .ShouldContain("blast radius: external contract 5 >= 4 (HumanRequiredExternalContractAtLeast)");
                    pr.Read(p => p.Approvals.Count).ShouldBe(0);
                }
            }, initial: new("SEED-0001", "major", 0.95, TestPath, "void Saves() { Save(); }", "Missing assertion", "Assert release."), outOfDiff: mode, outOfDiffAtLeast: "major");
        }
        finally
        {
            foreach (var c in comparisons)
                factory.Host.PrComparisons.TryRemove((ScopeRepo, c.FromSha, c.ToSha), out _);
        }
    }

    [Test]
    public async Task C2651_Mixed_placement()
    {
        const int number = 265103;
        var pr = factory.Host.Open(number, "Release the lease", "dana", BaseSha, ScopeSha(number), Files, Diff);
        Report[] reports =
        [
            new(new("SEED-0002", "major", 0.90, LeasePath, "public async Task SaveAsync(CancellationToken ct)",
                "Save lacks authorization", "Check the caller."), 0.50, 0.08, ScopeFlag),
            new(new("SEED-0001", "major", 0.90, LeasePath, "public Lease(IDbContext db)",
                "Disposal can race construction", "Initialize the field."), 0.90, 0.08),
            new(new("SEED-0001", "major", 0.90, Guide, "Release before saving.", StaleGuide, "Correct the sequence."), 0.90, 0.50),
            new(new("SEED-0006", "minor", 0.80, TestPath, TestsAnchor, "Missing release example", "Show the steps."), 0.90, 0.08,
                Duplicate: StaleGuide),
        ];
        await WithOutsideAsync(number, 1, "model", reports, new() { [LeasePath] = LeaseFile, [Guide] = "Release before saving.\n" }, async client =>
        {
            var id = await StartAsync(client, ScopeRepo, number);
            var round = await ReadScopeAsync(client, id, 1, pr, reports);
            var context = round.Collate.Candidates.Single(c => c.Check == "SEED-0002");
            context.Flags.ShouldContain(ScopeFlag);
            context.InDiff.ShouldBeTrue();
            var security = round.Findings.Single(f => f.Title == context.Title);
            security.Flags.Count(f => f == ScopeFlag).ShouldBe(0, "trusted-marker");
            var docs = round.Findings.Single(f => f.Title == StaleGuide);
            round.Publish.AlsoChecksByFinding![docs.Key].ShouldContain("SEED-0006", "docs-provenance");
            round.Verify.Decisions!.Single(d => d.Title == reports[3].Finding.Title).Outcome.ShouldBe("merged");
            var survivor = round.Verify.Candidates!.Single(c => c.Title == StaleGuide);
            survivor.InDiff.ShouldBeFalse();
            survivor.AlsoChecks!.ShouldContain("SEED-0006");
            round.Verify.Kept.ShouldContain(survivor.Cid);
            (docs.FilePath, docs.LineStart, docs.VerifierWorth).ShouldBe((Guide, 1, 0.50));
            docs.Flags.ShouldNotContain(ScopeFlag);
            var outside = round.Findings.Single(f => f.Title == reports[1].Finding.Title);
            round.Collate.Candidates.Single(c => c.Title == outside.Title).InDiff.ShouldBeFalse();
            (outside.FilePath, outside.LineStart, outside.VerifierFacts, outside.VerifierWorth).ShouldBe((LeasePath, 5, 0.90, 0.08));
            round.Picks.SelectMany(p => p.Split('\n')).Where(l => l.StartsWith("host_f", StringComparison.Ordinal))
                .Select(l => l.Split("] ").Last()).ShouldBe([StaleGuide], "picker-subjects");
            round.Picks.Count.ShouldBe(1);
            round.Receipt.Review.Comments.Count.ShouldBe(2);
            security.BypassesRoundBar.ShouldBeTrue();
            ThreadAt(round.Receipt, security, LeasePath, 10).Body.ShouldNotContain("This finding is about");
            ThreadAt(round.Receipt, docs, TestPath, 1).Body.ShouldContain("docs/lease.md:1");
            ReviewProxyAnchor.Read(docs.HostAnchorJson).ShouldBe(new ReviewHostAnchor(TestPath, 1, "model, probability 0.8",
                Picker: "model", Probability: 0.8));
            round.Publish.SummaryOnly.ShouldBe([outside.Key]);
            AdviceOnly(outside, round.Receipt, "low worth 0.08");
            var sent = await FindingsAsync(client, id);
            sent[outside.Key].GetProperty("placementReason").GetString().ShouldContain("low worth 0.08");
            // Three majors by severity; the page is told which two hold the approval.
            sent.ToDictionary(f => f.Key, f => f.Value.GetProperty("blocksMerge").GetBoolean()).ShouldBe(
                new Dictionary<string, bool> { [security.Key] = true, [docs.Key] = true, [outside.Key] = false }, ignoreOrder: true);
            await ScopeCountsAsync(client, id, 3, 1, 0, 2, label: "real-majors");
            round.CheckRoute(pr, security.Key, docs.Key);
            await WaitForAsync(client, id, "AwaitingFixes");
            pr.Read(p => p.Approvals.Count).ShouldBe(0);
        }, inlineAdvice: true);
    }

    [Test]
    public async Task C2651_Folded_security_verdict()
    {
        const int number = 265109;
        var pr = factory.Host.Open(number, "Release the lease", "dana", BaseSha, ScopeSha(number), Files, Diff);
        Report[] reports =
        [
            new(new("SEED-0001", "major", 0.90, Guide, "Release before saving.", StaleGuide, "Correct the sequence."), 0.90, 0.50),
            new(new("SEED-0002", "minor", 0.85, TestPath, TestsAnchor, "Missing authorization example", "Check the caller."),
                0.95, 0.80, Duplicate: StaleGuide),
        ];
        await WithOutsideAsync(number, 1, "rules", reports, new() { [Guide] = "Release before saving.\n" }, async client =>
        {
            var id = await StartAsync(client, ScopeRepo, number);
            var round = await ReadScopeAsync(client, id, 1, pr, reports);
            var survivor = round.Verify.Candidates!.Single();
            survivor.Cid.ShouldBe(round.Collate.Candidates.Single(c => c.Title == StaleGuide).Cid);
            survivor.InDiff.ShouldBeFalse();
            survivor.AlsoChecks!.ShouldContain("SEED-0002");
            round.Verify.Kept.ShouldBe([survivor.Cid]);
            var decisions = round.Verify.Decisions!.ToDictionary(d => d.Title);
            decisions[reports[1].Finding.Title].Outcome.ShouldBe("merged");
            var docs = round.Findings.Single();
            docs.BypassesRoundBar.ShouldBeTrue();
            docs.Flags.ShouldContain("security");
            docs.Flags.ShouldNotContain("worth-advice");
            round.Publish.VerificationByFinding![docs.Key].ShouldBe(round.Verify.Assessments![survivor.Cid]);
            var host = ReviewProxyAnchor.Read(docs.HostAnchorJson).ShouldNotBeNull();
            ThreadAt(round.Receipt, docs, host.Path, host.Line).Body.ShouldContain("docs/lease.md:1");
            round.CheckRoute(pr, docs.Key);
            decisions[StaleGuide].Outcome.ShouldBe("kept", "folded-security-verdict");
        }, worthAdviceBelow: 0.70);
    }

    [Test]
    public async Task C2651_Bypass_drop()
    {
        const int number = 265104;
        var pr = factory.Host.Open(number, "Release the lease", "dana", BaseSha, ScopeSha(number), Files, Diff);
        const string disproved = "Endpoint rejects empty names";
        Report[] reports =
        [
            new(new("SEED-0001", "major", 0.85, Endpoint, "ReadName();", disproved, "Check the input."), 0.10, 0.90, "security"),
            new(new("SEED-0002", "major", 0.90, TestPath, TestsAnchor, "Test logs identifiers", "Remove logs."), 0.10, 0.90),
            new(new("SEED-0004", "major", 0.90, LeasePath, LeaseAnchor, LockTitle, "Wait for flush."), 0.10, 0.90),
            new(new("SEED-0002", "minor", 0.80, LeasePath, TryAnchor, LockTitleAgain, "Flush first."), 0.10, 0.90),
        ];
        await WithOutsideAsync(number, 1, "rules", reports, new() { [Endpoint] = "ReadName();\n" }, async client =>
        {
            var id = await StartAsync(client, ScopeRepo, number);
            var round = await ReadScopeAsync(client, id, 1, pr, reports);
            var outside = round.Collate.Candidates.Single(c => c.Title == disproved);
            outside.Flags.ShouldContain("security");
            outside.InDiff.ShouldBeFalse();
            var folded = round.Collate.Candidates.Single(c => c.Title == LockTitle);
            folded.AlsoChecks!.ShouldContain("SEED-0002");
            folded.Flags.ShouldNotContain("security");
            round.Verify.Dropped.Select(d => d.Title).ShouldBe([disproved], "verify-drops");
            round.Verify.Kept.ShouldBe(round.Collate.Candidates.Where(c => c.InDiff).Select(c => c.Cid), ignoreOrder: true);
            var drops = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped"))
                .GetProperty("items").EnumerateArray().ToList();
            drops.Single(d => d.GetProperty("stage").GetString() == "collate").GetProperty("title").GetString().ShouldBe(LockTitleAgain);
            var drop = drops.Single(d => d.GetProperty("stage").GetString() == "verify");
            drop.GetProperty("title").GetString().ShouldBe(disproved);
            drop.GetProperty("checkId").GetString().ShouldBe("SEED-0001");
            drop.GetProperty("filePath").GetString().ShouldBe(Endpoint);
            drop.GetProperty("line").GetInt32().ShouldBe(1);
            drop.GetProperty("confidence").GetDouble().ShouldBe(0.85);
            drop.GetProperty("verifierProbability").GetDouble().ShouldBe(0.10);
            var evidence = drop.GetProperty("verification");
            evidence.GetProperty("facts").GetDouble().ShouldBe(0.10);
            evidence.GetProperty("worth").GetDouble().ShouldBe(0.90);
            evidence.GetProperty("factsReason").GetString().ShouldBe("scripted evidence");
            evidence.GetProperty("worthReason").GetString().ShouldBe("scripted evidence");
            round.Receipt.Review.Body.ShouldNotContain(disproved);
            round.Receipt.Review.Comments.ShouldNotContain(c => c.Body.Contains(disproved));
            round.Findings.Select(f => f.CheckId).ShouldBe(["SEED-0002", "SEED-0004"], ignoreOrder: true);
            foreach (var row in round.Findings)
            {
                row.Flags.ShouldContain("security");
                row.BypassesRoundBar.ShouldBeTrue();
                row.VerifierFacts.ShouldBe(0.10);
                ThreadAt(round.Receipt, row, row.FilePath, row.Title == LockTitle ? 13 : 2);
            }
            await ScopeCountsAsync(client, id, 2, 0, 0, 2);
            round.CheckRoute(pr, round.Findings.Select(f => f.Key).ToArray());
            await WaitForAsync(client, id, "AwaitingFixes");
            await PublishOldVerifyAsync(client);
        });
    }

    private async Task PublishOldVerifyAsync(HttpClient client)
    {
        var disproved = PublishCandidate("C1", "Disproved bypass", 1) with { InDiff = false, Flags = ["security"] };
        var partial = PublishCandidate("C2", "Partial answer", 2) with { InDiff = false, Severity = ReviewSeverity.Minor, Confidence = 0.90 };
        var nit = PublishCandidate("C3", "Quiet nit", 3) with { InDiff = false, Severity = ReviewSeverity.Nit, Confidence = 0.30 };
        var posted = PublishCandidate("C4", "Old discussion", 4) with { InDiff = false };
        var convention = PublishCandidate("C5", "Convention", 5) with
            { InDiff = false, Group = ReviewFileConventions.Group, Severity = ReviewSeverity.Minor };
        var docs = PublishCandidate("C6", StaleGuide, 6) with { InDiff = false, File = Guide };
        var interrupted = disproved with { Cid = "C7", Anchor = "anchor-C7", Line = 7, Title = "Interrupted bypass" };
        FindingCandidate[] candidates = [disproved, partial, nit, posted, convention, docs, interrupted];
        var verify = new VerifyOutput(candidates.Select(c => c.Cid).ToArray(), [], false)
        {
            Assessments = new Dictionary<string, ReviewVerification>
            {
                ["C1"] = new(0.10, 0.90, "disproved", "important"), ["C2"] = new(null, 0.80, "refused", "important"),
                ["C3"] = new(0.90, 0.08, null, null), ["C4"] = new(0.90, 0.08, null, null), ["C6"] = new(0.90, 0.50, null, null),
                ["C7"] = new(0.10, 0.90, "disproved", "important"),
            },
        };
        var reusedId = Guid.NewGuid();
        var postedId = Guid.NewGuid();
        ReviewNodeExecution producer = null!;
        // Keep the default Publish -> Route edge so recovery exercises the persisted blocking keys.
        var fixture = await PostFixtureAsync(265105, ReviewWorkflowYaml.LoadDefault(), candidates, verify,
            ReviewNodeStatus.FailedContinued, arrange: run =>
            {
                producer = run.Nodes.Single(n => n.NodeId == "verify");
                run.Findings.Add(new ReviewFinding
                {
                    Id = Guid.NewGuid(), RunId = run.Id, RoundRaised = 1, Key = "F3", Status = ReviewFindingStatus.Open,
                    Title = interrupted.Title, Anchor = interrupted.Anchor, LineStart = interrupted.Line, FilePath = interrupted.File,
                    Severity = interrupted.Severity, Confidence = interrupted.Confidence, Flags = ["security"], BypassesRoundBar = true,
                    VerifierFacts = 0.10, VerifierWorth = 0.90, CreatedAt = run.StartedAt, UpdatedAt = run.StartedAt,
                });
                foreach (var c in new[] { partial, posted })
                {
                    var old = c == posted;
                    run.Findings.Add(new ReviewFinding
                    {
                        Id = old ? postedId : reusedId, RunId = run.Id, RoundRaised = 1, Key = old ? "F2" : "F1",
                        Title = c.Title, Anchor = c.Anchor, LineStart = c.Line, FilePath = c.File, Status = ReviewFindingStatus.Open,
                        Severity = c.Severity, Confidence = c.Confidence, Posted = old, Placement = old ? "inline" : null,
                        ExternalCommentId = old ? "previous-comment" : null, ExternalThreadId = old ? "previous-thread" : null,
                        Flags = old ? ["original"] : [], VerifierFacts = old ? 0.85 : null, VerifierWorth = old ? 0.90 : null,
                        CreatedAt = run.StartedAt, UpdatedAt = run.StartedAt,
                    });
                }
            });
        await using var reader = factory.Services.CreateAsyncScope();
        var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
        var same = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.RunId == fixture.RunId && n.NodeId == "verify");
        same.Id.ShouldBe(producer.Id);
        System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(same.OutputJson!),
            System.Text.Json.Nodes.JsonNode.Parse(producer.OutputJson!)).ShouldBeTrue();
        var receipt = Receipt(fixture.Pr, fixture.Output);
        fixture.Findings.Count(f => f.Title == disproved.Title).ShouldBe(0, "old-disproved");
        var reused = fixture.Findings.Single(f => f.Id == reusedId);
        reused.VerifierWorth.ShouldBe(0.80, "partial-worth");
        reused.VerifierFacts.ShouldBeNull();
        AdviceOnly(reused, receipt, "insufficient evidence");
        var original = fixture.Findings.Single(f => f.Id == postedId);
        original.VerifierWorth.ShouldBe(0.90, "posted-worth");
        original.VerifierFacts.ShouldBe(0.85);
        original.Flags.ShouldBe(["original"]);
        (original.ExternalCommentId, original.ExternalThreadId).ShouldBe(("previous-comment", "previous-thread"));
        var proven = fixture.Findings.Single(f => f.Title == convention.Title);
        receipt.Review.Comments.Count(c => c.Body.Contains(proven.Title)).ShouldBe(0, "convention-thread");
        proven.Flags.ShouldBeEmpty();
        proven.Placement.ShouldBe("summary");
        ReviewRoundsPolicy.IsBlocking(proven, 1, new()).ShouldBeTrue();
        receipt.Review.Body.ShouldContain(convention.Title);
        var quiet = fixture.Findings.Single(f => f.Title == nit.Title);
        quiet.Flags.ShouldBe([ScopeFlag]);
        quiet.Placement.ShouldBe("below-bar");
        quiet.Posted.ShouldBeFalse();
        foreach (var hidden in new[] { disproved, interrupted, nit, posted })
            receipt.Review.Body.ShouldNotContain(hidden.Title);
        receipt.Review.Comments.ShouldNotContain(c => c.Body.Contains(interrupted.Title));
        fixture.Output.VerificationByFinding!.Keys.ShouldNotContain("F3");
        var guide = fixture.Findings.Single(f => f.Title == docs.Title);
        (guide.FilePath, guide.LineStart).ShouldBe((Guide, 6));
        var anchor = ReviewProxyAnchor.Read(guide.HostAnchorJson).ShouldNotBeNull();
        anchor.Picker.ShouldBe("rules");
        receipt.Review.Comments.Count.ShouldBe(1);
        ThreadAt(receipt, guide, anchor.Path, anchor.Line).Body.ShouldContain("docs/lease.md:6");
        var route = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.RunId == fixture.RunId && n.NodeId == "route");
        ReviewWalk.Output<RouteOutput>(route)!.BlockingKeys.ShouldBe([original.Key, proven.Key, guide.Key], ignoreOrder: true);
        await ScopeCountsAsync(client, fixture.RunId.ToString(), 5, 1, 1, 2, 1, "count-once");
    }

    [Test]
    public async Task C2651_Capped_nit_approval()
    {
        const int number = 265110;
        var head = ScopeSha(number);
        var pr = factory.Host.Open(number, "Release the lease", "dana", BaseSha, head, Files, Diff);
        var reports = Enumerable.Range(1, 6).Select(i => new Report(
            new("SEED-0001", "nit", 0.90, $"docs/step{i}.md", $"Release step {i}.", $"Clarify release step {i}", "Add an example."),
            0.90, 0.08)).ToArray();
        var files = reports.ToDictionary(r => r.Finding.File, r => r.Finding.Anchor + "\n");
        await WithOutsideAsync(number, 1, "rules", reports, files, async client =>
        {
            var id = await StartAsync(client, ScopeRepo, number);
            var round = await ReadScopeAsync(client, id, 1, pr, reports);
            round.CheckRoute(pr);
            var capped = round.Findings.Single(f => f.Key == round.Publish.BelowBar.Single());
            capped.Placement.ShouldBe("below-bar");
            capped.Posted.ShouldBeFalse();
            capped.Flags.ShouldContain(ScopeFlag);
            capped.Confidence.ShouldBe(0.90);
            round.Receipt.Review.Body.ShouldNotContain(capped.Title);
            round.Publish.SummaryOnly.Count.ShouldBe(5);
            await ScopeCountsAsync(client, id, 6, 5, 1, 0);
            await WaitForGateAsync(client, id, "MergeGate");
            pr.Read(p => p.Approvals.ToArray()).ShouldBe([head]);
            var body = pr.Read(p => p.ApprovalBodies.Single());
            foreach (var key in round.Publish.SummaryOnly)
                body.ShouldContain($"{key} nit");
            // Case-sensitive and in the summary's "<key> nit" form: a bare "F6" matches a run link's GUID one run in eight.
            body.ShouldNotContain($"{capped.Key} nit", Case.Sensitive);
            body.ShouldNotContain(capped.FilePath);
            body.ShouldNotContain(capped.Title);
        });
    }

    [Test]
    [Arguments("tie")]
    [Arguments("missing-worth")]
    [Arguments("continued")]
    public async Task C2651_Insufficient_evidence(string scenario)
    {
        var number = scenario switch { "tie" => 265106, "missing-worth" => 265107, _ => 265108 };
        var head = ScopeSha(number);
        var pr = factory.Host.Open(number, "Release the lease", "dana", BaseSha, head, Files, Diff);
        var continued = scenario == "continued";
        double? facts = continued ? null : scenario == "tie" ? 0.50 : 0.90;
        double? worth = scenario == "tie" ? 0.90 : null;
        Report[] reports = [new(new("SEED-0001", "blocker", 0.95, Endpoint, "ReadPage();", "Page count overflows",
            "Check the size."), facts, worth)];
        await WithOutsideAsync(number, 1, "rules", reports, new() { [Endpoint] = "ReadPage();\n" }, async client =>
        {
            var id = await StartAsync(client, ScopeRepo, number);
            var round = await ReadScopeAsync(client, id, 1, pr, reports);
            var candidate = round.Collate.Candidates.Single();
            candidate.InDiff.ShouldBeFalse();
            var blocker = round.Findings.Single();
            blocker.Severity.ShouldBe(ReviewSeverity.Blocker);
            blocker.Flags.Count(f => f == ScopeFlag).ShouldBe(1, "blocker-marker");
            round.Verify.Verified.ShouldBe(!continued);
            round.Verify.Kept.ShouldBe([candidate.Cid]);
            round.Verify.Decisions!.Single().Outcome.ShouldBe(continued ? "unverified" : "advice");
            round.VerifyNode.Status.ShouldBe(continued ? ReviewNodeStatus.FailedContinued : ReviewNodeStatus.Succeeded);
            if (continued)
            {
                round.VerifyNode.Summary.ShouldContain("No verifier answered");
                round.Verify.Assessments.ShouldBeNull();
            }
            (blocker.VerifierFacts, blocker.VerifierWorth).ShouldBe((facts, worth));
            round.Receipt.Review.Comments.ShouldBeEmpty();
            round.Publish.ProxyHosts.ShouldBeEmpty();
            round.Publish.SummaryOnly.ShouldBe([blocker.Key]);
            AdviceOnly(blocker, round.Receipt, "insufficient evidence");
            round.Receipt.Review.Body.ShouldNotContain("<details>");
            round.Receipt.Review.Body.Split('\n').Single(line => line.Contains(blocker.Title))
                .ShouldContain("insufficient evidence", Case.Insensitive);
            (await FindingsAsync(client, id))[blocker.Key].GetProperty("placementReason").GetString()
                .ShouldContain("insufficient evidence", Case.Insensitive);
            await ScopeCountsAsync(client, id, 1, 1, 0, 0);
            round.CheckRoute(pr);
            var run = await WaitForGateAsync(client, id, "MergeGate");
            run.GetProperty("needsHumanApproval").GetBoolean().ShouldBeFalse();
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("checks-passed");
            pr.Read(p => p.Approvals.ToArray()).ShouldBe([head], "approved-head");
            pr.Read(p => p.ApprovalBodies.Single()).ShouldContain($"{blocker.Key} blocker");
            Node(run, 1, "bot-approve").GetProperty("status").GetString().ShouldBe("Succeeded");
            pr.Status("antiphon/approval", head)!.State.ShouldBe(CodeHostStatusState.Success);
            var list = await ScopeCountsAsync(client, id, 1, 1, 0, 0);
            list.GetProperty("checks").GetProperty("state").GetString().ShouldBeOneOf("passed", "none");
            list.GetProperty("clean").GetBoolean().ShouldBeTrue();
        }, oneLine: true);
    }
}
