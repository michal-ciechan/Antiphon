using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #336: a finding escalated to the disputed findings gate and then dismissed from its page leaves the gate at once: the
    /// response marks it settled (dismissed, by lee) and, as the last finding on it, closes the gate as superseded. No sync needed.
    /// </summary>
    [Test]
    public async Task GH336_dismissing_a_listed_finding_from_its_page_settles_it_on_the_gate_at_once_and_closes_the_gate()
    {
        const int number = 3361;
        var (client, poller, id, _) = await DisputableRunAsync(number);
        factory.Host.Threads[number] = [DisputeThread("T3361", "c1", "33611")];
        await PassAsync(poller);
        var gate = await DisputedGateAsync(client, id);
        gate.GetProperty("status").GetString().ShouldNotBe("Done");

        var f1 = await FindingAsync(client, id, "F1");
        using (var dismiss = Request(HttpMethod.Post, $"/api/review-findings/{f1.GetProperty("id").GetString()}/responses", "lee",
            new { action = "Dismiss", reasonCategory = "AcceptedRisk", text = "Fine for this release." }))
        using (var dismissed = await client.SendAsync(dismiss))
            dismissed.EnsureSuccessStatusCode();

        gate = await DisputedGateAsync(client, id);
        gate.GetProperty("status").GetString().ShouldBe("Done");
        gate.GetProperty("reasons").EnumerateArray().Last().GetString().ShouldBe("superseded: every disputed finding on it was settled");
        var reason = gate.GetProperty("reasonDetails").EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "disputed-finding");
        (reason.GetProperty("findingKey").GetString(), reason.GetProperty("settled").GetString(), reason.GetProperty("settledBy").GetString())
            .ShouldBe(("F1", "dismissed", "lee"));

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// GitHub #336: the escalated finding's thread is resolved on GitHub by lee. The next sync accepts the finding with an event that
    /// says who resolved it, and the gate shows it settled by lee and closes as superseded.
    /// </summary>
    [Test]
    public async Task GH336_a_resolved_thread_settles_a_listed_finding_with_an_event_saying_who_resolved_it()
    {
        const int number = 3362;
        var (client, poller, id, _) = await DisputableRunAsync(number);
        factory.Host.Threads[number] = [DisputeThread("T3362", "c1", "33621")];
        await PassAsync(poller);
        (await DisputedGateAsync(client, id)).GetProperty("status").GetString().ShouldNotBe("Done");

        factory.Host.Threads[number] = [DisputeThread("T3362", "c1", "33621") with { IsResolved = true, ResolvedBy = "lee" }];
        await PassAsync(poller);

        var f1 = await FindingAsync(client, id, "F1");
        f1.GetProperty("status").GetString().ShouldBe("Accepted");
        var evt = f1.GetProperty("events").EnumerateArray().Last();
        (evt.GetProperty("actorLogin").GetString(), evt.GetProperty("text").GetString()).ShouldBe(("lee",
            "The thread was resolved on GitHub by lee, so the finding is accepted and its dispute settled. (code host thread T3362 resolved)"));
        var gate = await DisputedGateAsync(client, id);
        gate.GetProperty("status").GetString().ShouldBe("Done");
        var reason = gate.GetProperty("reasonDetails").EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "disputed-finding");
        (reason.GetProperty("settled").GetString(), reason.GetProperty("settledBy").GetString()).ShouldBe(("accepted", "lee"));

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// GitHub #336: two findings on one disputed findings gate, decided opposite ways in one decision: lee agrees with the author on F1
    /// (dismissed) and with the review on F2 (kept open). Each outcome is on its finding's reason, by lee.
    /// </summary>
    [Test]
    public async Task GH336_two_findings_on_one_gate_are_decided_opposite_ways()
    {
        const int number = 3363;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."),
            new ScriptedFinding("SEED-0006", "major", 0.8, "tests/LeaseTests.cs", "public class LeaseTests { }", "The test class has no test",
                "Add a test that saves and asserts the release."));
        using var client = factory.CreateClient();
        var poller = factory.Services.GetRequiredService<ReviewPoller>();
        await PassAsync(poller);
        var id = (await RunsByPrAsync(client, number))[number];
        await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
        var comments = pr.Read(p => p.Reviews[0].Comments.ToList());
        string CommentOf(string key) => $"c{comments.FindIndex(c => c.Body.StartsWith($"**{key} ·", StringComparison.Ordinal)) + 1}";
        factory.Host.Threads[number] = [DisputeThread("T33631", CommentOf("F1"), "336311"), DisputeThread("T33632", CommentOf("F2"), "336321")];
        await PassAsync(poller);
        var gate = await DisputedGateAsync(client, id);
        gate.GetProperty("reasonDetails").EnumerateArray().Select(r => r.GetProperty("findingKey").GetString()).Order().ShouldBe(["F1", "F2"]);

        using (var decide = Request(HttpMethod.Post, $"/api/review-gates/{gate.GetProperty("id").GetString()}/decision", "lee",
            new { decision = "Close", findings = new Dictionary<string, string> { ["F1"] = "Approve", ["F2"] = "AnotherRound" } }))
        using (var decided = await client.SendAsync(decide))
            decided.EnsureSuccessStatusCode();

        (await FindingAsync(client, id, "F1")).GetProperty("status").GetString().ShouldBe("Dismissed");
        (await FindingAsync(client, id, "F2")).GetProperty("status").GetString().ShouldBe("Open");
        gate = await DisputedGateAsync(client, id);
        gate.GetProperty("status").GetString().ShouldBe("Done");
        gate.GetProperty("reasonDetails").EnumerateArray().Where(r => r.GetProperty("kind").GetString() == "disputed-finding")
            .Select(r => (r.GetProperty("findingKey").GetString(), r.GetProperty("settled").GetString(), r.GetProperty("settledBy").GetString()))
            .OrderBy(r => r.Item1).ShouldBe([("F1", "upheld", "lee"), ("F2", "kept", "lee")]);

        using (var unknown = Request(HttpMethod.Post, $"/api/review-gates/{gate.GetProperty("id").GetString()}/decision", "lee",
            new { decision = "Close", findings = new Dictionary<string, string> { ["F9"] = "Approve" } }))
        using (var refused = await client.SendAsync(unknown))
            ((int)refused.StatusCode).ShouldBeGreaterThanOrEqualTo(400, "a decided gate, or a key it does not list, is refused");

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    [Test]
    public async Task C2599_manual_fix_settles_the_gate_in_the_same_request()
    {
        const int number = 25991;
        var (client, poller, id, _) = await DisputableRunAsync(number);
        using var http = client;
        var gateId = await EscalateAsync(client, poller, id, number);
        var host = factory.Host;
        var capabilities = host.Capabilities;
        var file = (HeadSha, "src/Lease.cs");
        host.FileContents.TryGetValue(file, out var original);
        try
        {
            host.Capabilities = capabilities with { CanReadFiles = true };
            host.FileContents[file] = "await FlushPendingWrites();\n" + LeaseAnchor;
            factory.Decisions.Reset();
            factory.Decisions.Pick("fix_cite_f1", "src/Lease.cs:2", DecisionQuestionKind.Choice);

            await CheckAsync("not-fixed");
            (await ReadFindingAsync(client, id, "F1")).Status.ShouldBe(ReviewFindingStatus.Disputed);
            var waiting = await ReadDisputeAsync(client, id);
            waiting.Id.ShouldBe(gateId);
            waiting.ReasonDetails.ShouldHaveSingleItem().Settled.ShouldBeNull();
            waiting.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);

            await CheckAsync("fixed");
            (await ReadFindingAsync(client, id, "F1")).Status.ShouldBe(ReviewFindingStatus.Fixed);
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
            run.GetProperty("status").GetString().ShouldBe("AwaitingFixes");
            var checks = run.GetProperty("nodes").EnumerateArray()
                .Where(n => n.GetProperty("iteration").GetInt32() == 0 && n.GetProperty("nodeId").GetString() == "fix-check").ToList();
            checks.Count.ShouldBe(2);
            var at = AssertSettled(await ReadDisputeAsync(client, id), gateId, "fixed");
            at.ShouldBe(checks[1].GetProperty("startedAt").GetDateTime());
        }
        finally
        {
            host.Capabilities = capabilities;
            RestoreFile(file, original);
            factory.Decisions.Reset();
        }

        async Task CheckAsync(string verdict)
        {
            factory.Decisions.Pick("fix_f1", verdict, DecisionQuestionKind.Choice);
            using var request = Request(HttpMethod.Post, $"/api/review-runs/{id}/fix-check", "lee", new { });
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var report = (await response.Content.ReadFromJsonAsync<FixVerifyReport>()).ShouldNotBeNull();
            report.Head.ShouldBe(HeadSha);
            report.Verdicts.Single(v => v.Key == "F1").Verdict.ShouldBe(verdict);
        }
    }

    [Test]
    public async Task C2599_reconcile_settles_a_gate_opened_in_its_own_sync()
    {
        const int number = 25992;
        var (client, _, id, _) = await DisputableRunAsync(number);
        using var http = client;
        var before = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        before.GetProperty("gates").EnumerateArray().ShouldNotContain(g => g.GetProperty("kind").GetString() == "DisputedFindings");
        var host = factory.Host;
        host.Threads[number] = [DisputeThread("T25992", "c1", "259921")];
        var capabilities = host.Capabilities;
        var missing = host.MissingFilesReadAsNull;
        var file = (HeadSha, "src/Lease.cs");
        host.FileContents.TryRemove(file, out var original);
        try
        {
            host.Capabilities = capabilities with { CanReadFiles = true };
            host.MissingFilesReadAsNull = true;
            using var response = await client.PostAsJsonAsync($"/api/review-runs/{id}/reconcile", new { });
            response.EnsureSuccessStatusCode();
            var report = (await response.Content.ReadFromJsonAsync<ReviewFinishReport>()).ShouldNotBeNull();
            report.HeadMoved.ShouldBeFalse();
            report.FinalHead.ShouldBe(HeadSha);
            report.Verdicts.Single(v => v.Key == "F1").Verdict.ShouldBe("outdated");
            var f1 = await ReadFindingAsync(client, id, "F1");
            f1.Status.ShouldBe(ReviewFindingStatus.Outdated);
            f1.Events.ShouldContain(e => e.Action == ReviewFindingAction.Dispute);
            f1.Events.ShouldContain(e => e.Text != null && e.Text.StartsWith("Escalated:"));
            f1.Events.ShouldNotContain(e => e.Action == ReviewFindingAction.Fixed);

            await using var scope = factory.Services.CreateAsyncScope();
            var runId = Guid.Parse(id);
            var stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewGates.AsNoTracking()
                .SingleAsync(g => g.RunId == runId && g.Kind == ReviewGateKind.DisputedFindings);
            ReviewGateReasons.Read(stored.ReasonDetailsJson, stored.Reasons).Single(r => r.Kind == ReviewGateReasons.DisputedFinding)
                .FindingKey.ShouldBe("F1");
            var at = AssertSettled(await ReadDisputeAsync(client, id), stored.Id, "outdated");
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            at.ShouldBe(Node(run, 0, "review-run-reconcile").GetProperty("startedAt").GetDateTime());
        }
        finally
        {
            host.Capabilities = capabilities;
            host.MissingFilesReadAsNull = missing;
            RestoreFile(file, original);
        }
    }

    private void RestoreFile((string, string) file, string? original)
    {
        if (original is null)
            factory.Host.FileContents.TryRemove(file, out _);
        else
            factory.Host.FileContents[file] = original;
    }

    private async Task<Guid> EscalateAsync(HttpClient client, ReviewPoller poller, string id, int number)
    {
        factory.Host.Threads[number] = [DisputeThread($"T{number}", "c1", $"{number}1")];
        await PassAsync(poller);
        (await ReadFindingAsync(client, id, "F1")).Status.ShouldBe(ReviewFindingStatus.Disputed);
        var gate = await ReadDisputeAsync(client, id);
        gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        var detail = gate.ReasonDetails.ShouldHaveSingleItem();
        detail.FindingKey.ShouldBe("F1");
        detail.Settled.ShouldBeNull();
        return gate.Id;
    }

    private static async Task<ReviewFindingDto> ReadFindingAsync(HttpClient client, string id, string key) =>
        (await FindingAsync(client, id, key)).Deserialize<ReviewFindingDto>(ReviewWalk.Json)!;

    private static async Task<ReviewGateDto> ReadDisputeAsync(HttpClient client, string id) =>
        (await DisputedGateAsync(client, id)).Deserialize<ReviewGateDto>(ReviewWalk.Json)!;

    private static DateTime AssertSettled(ReviewGateDto gate, Guid gateId, string status)
    {
        gate.Id.ShouldBe(gateId);
        gate.Status.ShouldBe(ReviewQueueItemStatus.Done);
        gate.Decision.ShouldBeNull();
        gate.DecidedAt.ShouldNotBeNull();
        var detail = gate.ReasonDetails.Single(r => r.Kind == ReviewGateReasons.DisputedFinding);
        (detail.FindingKey, detail.Settled, detail.SettledBy).ShouldBe(("F1", status, "antiphon[bot]"));
        const string reason = "superseded: every disputed finding on it was settled";
        gate.Reasons.Count(r => r == reason).ShouldBe(1);
        gate.Reasons[^1].ShouldBe(reason);
        gate.ReasonDetails.Count(r => r.Text == reason).ShouldBe(1);
        gate.ReasonDetails[^1].ShouldBe(new ReviewGateReason(ReviewGateReasons.Text, reason));
        var at = detail.SettledAt.ShouldNotBeNull().ToUniversalTime();
        return at.AddTicks(-(at.Ticks % 10)); // The node is persisted at PostgreSQL microsecond precision.
    }

    [Test]
    public async Task C2599_wait_recheck_settles_the_original_dispute()
    {
        const int number = 25993;
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        var gateId = await EscalateAsync(client, poller, id, number);
        var parked = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        Node(parked, 1, "await-fixes").GetProperty("status").GetString().ShouldBe("Waiting");
        parked.GetProperty("behindHeadSha").ValueKind.ShouldBe(JsonValueKind.Null);
        factory.Reviewer.Reset();
        pr.Push(FixedHeadSha, FixFiles, FixDiff);

        var runId = Guid.Parse(id);
        var collate = await ProbeStepAsync(runId, Probe.Collate);
        var open = await ProbeStepAsync(runId, Probe.InitiallyOpen);
        var history = await ProbeStepAsync(runId, Probe.Settled);
        var delta = await ProbeStepAsync(runId, Probe.Delta);
        var external = await ProbeStepAsync(runId, Probe.External);

        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Decisions.Pick("fix_f1", "fixed", DecisionQuestionKind.Choice);
        using var response = await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { });
        response.EnsureSuccessStatusCode();

        var run = await WaitForVerifiedIterationAsync(client, id);
        Node(run, 1, "await-fixes").GetProperty("outcome").GetString().ShouldBe("recheck");
        var next = Iteration(run, 2);
        next.GetProperty("trigger").GetString().ShouldBe("recheck");
        next.GetProperty("round").GetInt32().ShouldBe(Iteration(parked, 1).GetProperty("round").GetInt32());
        next.GetProperty("headSha").GetString().ShouldBe(FixedHeadSha);
        var verify = Node(run, 2, "fix-verify");
        verify.GetProperty("status").GetString().ShouldBe("Succeeded");
        verify.GetProperty("summary").GetString()!.ShouldContain("1 fixed");
        (await ReadFindingAsync(client, id, "F1")).Status.ShouldBe(ReviewFindingStatus.Fixed);
        var at = AssertSettled(await ReadDisputeAsync(client, id), gateId, "fixed");
        at.ShouldBeInRange(verify.GetProperty("startedAt").GetDateTime(), verify.GetProperty("completedAt").GetDateTime());

        collate.AssertFixed(ReviewQueueItemStatus.Unassigned);
        collate.Details.Single(d => d.FindingKey == "F2").ShouldBe(WaitingF2());
        collate.AfterFullReconcile!.Single(d => d.FindingKey == "F2").Settled.ShouldBe("removed");
        collate.AfterFullStatus.ShouldBe(ReviewQueueItemStatus.Done);
        open.Status.ShouldBe(ReviewFindingStatus.Fixed);
        open.Details.ShouldHaveSingleItem().Settled.ShouldBeNull();
        open.GateStatus.ShouldBe(ReviewQueueItemStatus.Unassigned);
        history.Status.ShouldBe(ReviewFindingStatus.Fixed);
        history.Details.ShouldHaveSingleItem().Settled.ShouldBe("dismissed");
        history.Details.Single().SettledBy.ShouldBe("lee");
        delta.Result!.Outcome.ShouldBe("incremental");
        delta.Result.Summary.ShouldContain("rechecked 1, fixed 1");
        delta.AssertFixed(ReviewQueueItemStatus.Done);
        var verdict = ((IReadOnlyList<ReviewFinishVerdict>)external.Result!.Output!).ShouldHaveSingleItem();
        (verdict.Key, verdict.Verdict).ShouldBe(("F1", "addressed"));
        verdict.Detail.ShouldContain("resolved");
        external.AssertFixed(ReviewQueueItemStatus.Done);
    }

    private static async Task<JsonElement> WaitForVerifiedIterationAsync(HttpClient client, string id)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (true)
        {
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}", deadline.Token);
            var status = run.GetProperty("status").GetString();
            status.ShouldNotBe("Failed", run.ToString());
            // Wait for the persisted node and the executor to park. Gate state plays no part in readiness.
            if (status is "AtGate" or "AwaitingFixes" && run.GetProperty("nodes").EnumerateArray().Any(n =>
                    n.GetProperty("iteration").GetInt32() == 2 && n.GetProperty("nodeId").GetString() == "fix-verify"
                    && n.GetProperty("completedAt").ValueKind == JsonValueKind.String))
                return run;
            await tick.WaitForNextTickAsync(deadline.Token);
        }
    }

    private enum Probe { Collate, InitiallyOpen, Settled, Delta, External }

    private sealed record StepObservation(ReviewFindingStatus Status, DateTime UpdatedAt, ReviewQueueItemStatus GateStatus,
        IReadOnlyList<ReviewGateReason> Details, NodeResult? Result, IReadOnlyList<ReviewGateReason>? AfterFullReconcile,
        ReviewQueueItemStatus? AfterFullStatus)
    {
        public void AssertFixed(ReviewQueueItemStatus expected)
        {
            Status.ShouldBe(ReviewFindingStatus.Fixed);
            var detail = Details.Single(d => d.FindingKey == "F1");
            detail.Settled.ShouldBe("fixed");
            detail.SettledBy.ShouldBe("antiphon[bot]");
            detail.SettledAt.ShouldBe(UpdatedAt);
            GateStatus.ShouldBe(expected);
        }
    }

    private static ReviewGateReason WaitingF2() => new(ReviewGateReasons.DisputedFinding, "F2 disputed", FindingKey: "F2");

    // Each alternative step sees the parked run in a fresh scope. None saves its simulated iteration.
    private async Task<StepObservation> ProbeStepAsync(Guid id, Probe probe)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.Include(r => r.Subject).Include(r => r.Nodes).Include(r => r.Iterations)
            .Include(r => r.Gates).AsSplitQuery().SingleAsync(r => r.Id == id);
        var finding = await db.ReviewFindings.Include(f => f.Events).SingleAsync(f => f.RunId == id && f.Key == "F1");
        var gate = run.Gates.Single(g => g.Kind == ReviewGateKind.DisputedFindings);
        IReadOnlyList<ReviewGateReason> Details() => ReviewGateReasons.Read(gate.ReasonDetailsJson, gate.Reasons);
        var clock = new FakeTimeProvider(new DateTimeOffset(finding.Events.Max(e => e.CreatedAt).AddSeconds(1)))
        {
            AutoAdvanceAmount = TimeSpan.FromSeconds(1),
        };
        var iteration = new ReviewIteration
        {
            Id = Guid.NewGuid(), RunId = id, Iteration = 2, Round = run.Round, Trigger = "recheck",
            BaseSha = BaseSha, HeadSha = FixedHeadSha, StartedAt = clock.GetUtcNow().UtcDateTime,
        };
        run.Iterations.Add(iteration);
        run.Subject.HeadSha = FixedHeadSha;
        var graph = sp.GetRequiredService<ReviewWorkflowService>().Default;
        if (probe == Probe.Delta)
            graph = graph with { Nodes = graph.Nodes.Where(n => n.Run != ReviewFixVerifySteps.Step).ToList() };
        if (probe == Probe.External)
        {
            finding.Flags = [.. finding.Flags, ReviewThreadSync.ExternalFlag];
            var layer = new ReviewPolicyLayerInput(ReviewPolicyLayering.RunLayer, "probe",
                new JsonObject { ["autoThreadVerdicts"] = true, ["resolveOthersThreads"] = true }, Strict: true);
            run.EffectivePolicy = ReviewPolicyLayering.StampOf(ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), Repo, [layer]));
        }
        var walk = new ReviewWalk(sp, sp.GetRequiredService<IReviewWalkStore>(), sp.GetRequiredService<IUnitOfWork>(),
            run, iteration, graph, clock);
        NodeResult? result = null;
        if (probe is Probe.Delta or Probe.External)
        {
            var host = factory.Host;
            var capabilities = host.Capabilities;
            var file = (FixedHeadSha, "src/Lease.cs");
            host.FileContents.TryGetValue(file, out var original);
            try
            {
                host.Capabilities = capabilities with { SupportsCommitStatuses = false, CanReadFiles = true };
                host.FileContents[file] = string.Join("\n", Enumerable.Repeat(LeaseAnchor, 20));
                factory.Decisions.Yes("still_present_f1", 0.05).Yes("addressed_f1", 0.9);
                var node = graph.Node(probe == Probe.Delta ? "delta" : "thread-verdicts")!;
                var execution = walk.NewExecution(node.Id, node.Kind);
                result = probe == Probe.Delta
                    ? await ReviewIntakeSteps.DeltaAsync(walk, node, execution, default)
                    : await ReviewThreadVerdictSteps.ThreadVerdictsAsync(walk, node, execution, default);
            }
            finally
            {
                host.Capabilities = capabilities;
                RestoreFile(file, original);
                factory.Decisions.Reset();
            }
        }
        else
        {
            if (probe == Probe.InitiallyOpen)
                finding.Status = ReviewFindingStatus.Open;
            if (probe == Probe.Settled)
                ReviewDisputes.MarkDecided(gate, "F1", "dismissed", "lee", walk.Now());
            if (probe == Probe.Collate)
            {
                var details = Details().Append(WaitingF2()).ToList();
                gate.Reasons = details.Select(d => d.Text).ToList();
                gate.ReasonDetailsJson = ReviewGateReasons.Serialize(details);
            }
            var output = new ReviewerOutput([], [], null, []) { Outstanding = [new AbfOutstanding("F1", "fixed", null, 1)] };
            await ReviewFixVerifySteps.ApplyReviewerRowsAsync(walk, [(MixedGroup, output)], default);
        }

        var observed = new StepObservation(finding.Status, finding.UpdatedAt, gate.Status, Details(), result, null, null);
        if (probe != Probe.Collate)
            return observed;
        ReviewDisputes.Reconcile(gate, [finding], walk.Now());
        return observed with { AfterFullReconcile = Details(), AfterFullStatus = gate.Status };
    }

    [Test]
    public async Task C2599_old_gate_default_skips_a_new_dispute()
    {
        const int number = 25994;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."),
            new ScriptedFinding("SEED-0006", "major", 0.8, "tests/LeaseTests.cs", "public class LeaseTests { }", "The test class has no test",
                "Add a test that saves and asserts the release."));
        using var client = factory.CreateClient();
        var poller = factory.Services.GetRequiredService<ReviewPoller>();
        await PassAsync(poller);
        var id = (await RunsByPrAsync(client, number))[number];
        await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
        var comments = pr.Read(p => p.Reviews[0].Comments.ToList());
        string CommentOf(string key) => $"c{comments.FindIndex(c => c.Body.StartsWith($"**{key} ·", StringComparison.Ordinal)) + 1}";
        CommentOf("F1").ShouldNotBe("c0");
        CommentOf("F2").ShouldNotBe("c0");
        factory.Host.Threads[number] = [DisputeThread("T259941", CommentOf("F1"), "2599411"), DisputeThread("T259942", CommentOf("F2"), "2599421")];
        await PassAsync(poller);
        var gate = await ReadDisputeAsync(client, id);
        gate.ReasonDetails.Select(r => r.FindingKey).Order().ShouldBe(["F1", "F2"]);
        var f1 = await ReadFindingAsync(client, id, "F1");
        await RespondAsync(new { action = "Dismiss", reasonCategory = "AcceptedRisk", text = "Accepted for this release." });
        await RespondAsync(new { action = "Dispute", text = "The new flush still looks wrong." });
        var disputed = await ReadFindingAsync(client, id, "F1");
        disputed.Status.ShouldBe(ReviewFindingStatus.Disputed);
        var dispute = disputed.Events.Single(e => e.Action == ReviewFindingAction.Dispute && e.Text == "The new flush still looks wrong.");
        var f2 = await ReadFindingAsync(client, id, "F2");
        f2.Status.ShouldBe(ReviewFindingStatus.Disputed);
        var pending = await ReadDisputeAsync(client, id);
        pending.Id.ShouldBe(gate.Id);
        pending.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        var history = pending.ReasonDetails.Single(r => r.FindingKey == "F1");
        (history.Settled, history.SettledBy).ShouldBe(("dismissed", "lee"));
        history.SettledAt.ShouldNotBeNull();
        pending.ReasonDetails.Single(r => r.FindingKey == "F2").Settled.ShouldBeNull();

        using (var unknown = await DecideAsync(gate.Id, new Dictionary<string, string> { ["F9"] = "Approve" }))
        {
            unknown.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            var problem = await unknown.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("errors").GetProperty("findings").GetArrayLength().ShouldBe(1);
        }
        var unchanged = await ReadDisputeAsync(client, id);
        unchanged.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        unchanged.ReasonDetails.ShouldBe(pending.ReasonDetails);
        await AssertUnchangedAsync(disputed);
        await AssertUnchangedAsync(f2);

        using (var decided = await DecideAsync(gate.Id, new Dictionary<string, string> { ["F2"] = "AnotherRound" }))
            decided.EnsureSuccessStatusCode();
        await AssertUnchangedAsync(disputed);
        var kept = await ReadFindingAsync(client, id, "F2");
        kept.Status.ShouldBe(ReviewFindingStatus.Open);
        var done = await ReadDisputeAsync(client, id);
        done.Id.ShouldBe(gate.Id);
        done.Status.ShouldBe(ReviewQueueItemStatus.Done);
        done.Decision.ShouldBe(ReviewGateDecision.Approve);
        done.ReasonDetails.Single(r => r.FindingKey == "F1").ShouldBe(history);
        var other = done.ReasonDetails.Single(r => r.FindingKey == "F2");
        (other.Settled, other.SettledBy).ShouldBe(("kept", "lee"));

        var secondId = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.ReviewLearnSignals.AnyAsync(s => s.FindingEventId == dispute.Id && s.Kind == ReviewDisputes.SignalKind))
                .ShouldBeFalse();
            var waiting = WaitingF2();
            db.ReviewGates.Add(new ReviewGate
            {
                Id = secondId, RunId = gate.RunId, Kind = ReviewGateKind.DisputedFindings, Iteration = 1,
                Status = ReviewQueueItemStatus.Unassigned, OpenedAt = DateTime.UtcNow,
                Reasons = [history.Text, waiting.Text], ReasonDetailsJson = ReviewGateReasons.Serialize([history, waiting]),
            });
            await db.SaveChangesAsync();
        }
        using (var second = await DecideAsync(secondId, new Dictionary<string, string> { ["F1"] = "Approve", ["F2"] = "Approve" }))
            second.EnsureSuccessStatusCode();
        await AssertUnchangedAsync(disputed);
        await AssertUnchangedAsync(kept);
        var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        var finished = run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == secondId)
            .Deserialize<ReviewGateDto>(ReviewWalk.Json)!;
        finished.Status.ShouldBe(ReviewQueueItemStatus.Done);
        finished.ReasonDetails.Single(d => d.FindingKey == "F1").ShouldBe(history);
        finished.ReasonDetails.Single(d => d.FindingKey == "F2").Settled.ShouldBe("open");

        async Task RespondAsync(object body)
        {
            using var request = Request(HttpMethod.Post, $"/api/review-findings/{f1.Id}/responses", "lee", body);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
        }

        async Task<HttpResponseMessage> DecideAsync(Guid gateId, Dictionary<string, string> findings)
        {
            using var request = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", "lee", new { decision = "Approve", findings });
            return await client.SendAsync(request);
        }

        async Task AssertUnchangedAsync(ReviewFindingDto before)
        {
            var current = await ReadFindingAsync(client, id, before.Key);
            current.Status.ShouldBe(before.Status);
            current.Events.Select(e => e.Id).ShouldBe(before.Events.Select(e => e.Id), ignoreOrder: true);
        }
    }

    private static CodeHostReviewThread DisputeThread(string threadId, string commentId, string replyId) =>
        new(threadId, IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
        [
            new CodeHostThreadComment(commentId, "antiphon-bot", "**F** finding", DateTime.UtcNow.AddMinutes(-3), null),
            new CodeHostThreadComment(replyId, "dana", "This is by design: the flush is synchronous.", DateTime.UtcNow, null),
        ]);

    private static async Task<JsonElement> DisputedGateAsync(HttpClient client, string id) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("gates").EnumerateArray()
            .Single(g => g.GetProperty("kind").GetString() == "DisputedFindings");
}
