using System.Net;
using System.Net.Http.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #228: one disputed-findings gate per run, decided by Approve or Close without moving the run.
/// </summary>
[Category("Integration")]
[NotInParallel("c2413-dispute-gate")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ReviewDisputeGateApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewDisputeGateApiTests(ReviewDisputeGateApiTests.Factory factory)
{
    private static readonly DateTime Stamp = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private const string Behind = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Test]
    public async Task Sync_opens_one_gate_for_a_disputed_major()
    {
        var seeded = await SeedAsync(241301, ReviewFindingStatus.Disputed, openGate: false);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = await db.ReviewRuns.Include(r => r.Subject).SingleAsync(r => r.Id == seeded.RunId);
            var service = Service(scope.ServiceProvider);
            await service.SyncThreadsAsync(run, Stamp.AddHours(2), CancellationToken.None);
            if (db.ChangeTracker.HasChanges())
                await db.SaveChangesAsync();
            await service.SyncThreadsAsync(run, Stamp.AddHours(3), CancellationToken.None);
            if (db.ChangeTracker.HasChanges())
                await db.SaveChangesAsync();
        }

        var (finding, gates, runStatus, behind) = await ReadAsync(seeded);
        finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
        var opened = gates.Where(g => g.Kind == ReviewGateKind.DisputedFindings).ToList();
        opened.Count.ShouldBe(1);
        opened[0].Reasons.ShouldBe(["F1"]);
        opened[0].Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        runStatus.ShouldBe(ReviewRunStatus.AwaitingFixes);
        behind.ShouldBeNull();
    }

    [Test]
    public async Task Summary_dispute_in_the_same_sync_opens_the_gate()
    {
        var seeded = await SeedAsync(241302, ReviewFindingStatus.Open, openGate: false, comment: "F1: by design.");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = await db.ReviewRuns.Include(r => r.Subject).SingleAsync(r => r.Id == seeded.RunId);
            await Service(scope.ServiceProvider).SyncThreadsAsync(run, Stamp.AddHours(2), CancellationToken.None);
            if (db.ChangeTracker.HasChanges())
                await db.SaveChangesAsync();
        }

        var (finding, gates, _, _) = await ReadAsync(seeded);
        finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
        var opened = gates.Where(g => g.Kind == ReviewGateKind.DisputedFindings).ToList();
        opened.Count.ShouldBe(1);
        opened[0].Reasons.ShouldBe(["F1"]);
    }

    [Test]
    public async Task Approve_dismisses_the_finding_and_the_run_stays_put(CancellationToken ct)
    {
        var seeded = await SeedAsync(241303, ReviewFindingStatus.Disputed, openGate: true);

        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync($"/api/review-gates/{seeded.GateId}/decision", new { decision = "Approve" }, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        var (finding, _, runStatus, behind) = await ReadAsync(seeded);
        finding.Status.ShouldBe(ReviewFindingStatus.Dismissed);
        runStatus.ShouldBe(ReviewRunStatus.AwaitingFixes);
        behind.ShouldBeNull();
    }

    [Test]
    public async Task Close_upholds_and_the_run_stays_put(CancellationToken ct)
    {
        var seeded = await SeedAsync(241304, ReviewFindingStatus.Disputed, openGate: true, behindHead: Behind);

        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync($"/api/review-gates/{seeded.GateId}/decision", new { decision = "Close" }, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        var (finding, _, runStatus, behind) = await ReadAsync(seeded);
        finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
        finding.Events.Any(e => e.Text != null && e.Text.Contains("(dispute settlement F1 upheld)", StringComparison.Ordinal)).ShouldBeTrue();
        runStatus.ShouldBe(ReviewRunStatus.AwaitingFixes);
        behind.ShouldBe(Behind);
    }

    [Test]
    public async Task Author_cannot_decide_a_disputed_findings_gate(CancellationToken ct)
    {
        var seeded = await SeedAsync(241305, ReviewFindingStatus.Disputed, openGate: true);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Review-Viewer", "author");
        using var response = await client.PostAsJsonAsync($"/api/review-gates/{seeded.GateId}/decision", new { decision = "Approve" }, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden, body);
        body.ShouldContain("You are the author");

        var (finding, _, runStatus, _) = await ReadAsync(seeded);
        finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
        runStatus.ShouldBe(ReviewRunStatus.AwaitingFixes);
    }

    /// <summary>
    /// The other decision commits after this request has read the gate and before
    /// <see cref="ReviewService.BeforeDecideWriteLockAsync"/> returns into the run write lock.
    /// </summary>
    [Test]
    [NotInParallel("card-2410-hold-seam")]
    public async Task Decided_gate_lost_under_the_run_lock_is_refused(CancellationToken ct)
    {
        var seeded = await SeedAsync(241306, ReviewFindingStatus.Disputed, openGate: true);
        ReviewService.BeforeDecideWriteLockAsync = async (gateId, token) =>
        {
            if (gateId != seeded.GateId)
                return;
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.ReviewGates.SingleAsync(g => g.Id == gateId, token);
            row.Status = ReviewQueueItemStatus.Done;
            row.Decision = ReviewGateDecision.Approve;
            row.DecidedAt = DateTime.UtcNow;
            row.DecidedBy = "other";
            await db.SaveChangesAsync(token);
        };
        try
        {
            using var client = factory.CreateClient();
            using var response = await client.PostAsJsonAsync($"/api/review-gates/{seeded.GateId}/decision", new { decision = "Approve" }, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Conflict, body);
            body.ShouldContain("review_gate_decided");

            var (finding, _, runStatus, _) = await ReadAsync(seeded);
            finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
            runStatus.ShouldBe(ReviewRunStatus.AwaitingFixes);
        }
        finally
        {
            ReviewService.BeforeDecideWriteLockAsync = null;
        }
    }

    private async Task<Seeded> SeedAsync(int number, ReviewFindingStatus status, bool openGate, string? behindHead = null, string? comment = null)
    {
        var host = factory.Host;
        host.ListReviewThreadsFailure = null;
        host.PostingLoginFailure = null;
        host.PullRequestFailure = null;
        host.ListConversationCommentsFailure = null;
        host.ListSubmittedReviewsFailure = null;
        host.Open(number, "widgets", "author", new string('a', 40), new string('b', 40), [], "");
        if (comment is not null)
            host.Comment(number, "c-" + number, "author", "OWNER", comment, Stamp.AddMinutes(5));

        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            Status = ReviewRunStatus.AwaitingFixes,
            Stage = ReviewStage.Review,
            DryRun = false,
            Round = 1,
            BehindHeadSha = behindHead,
            StartedAt = Stamp,
            UpdatedAt = Stamp,
            Subject = new ReviewSubject
            {
                Id = Guid.NewGuid(),
                Host = ReviewHost.GitHub,
                Repo = "acme/widgets",
                PrNumber = number,
                Title = "widgets",
                AuthorLogin = "author",
                CreatedAt = Stamp,
                BaseSha = new string('a', 40),
                HeadSha = new string('b', 40),
            },
        };
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            Key = "F1",
            Severity = ReviewSeverity.Major,
            FilePath = "src/Lease.cs",
            LineStart = 12,
            Anchor = "await _flush",
            Title = "the flush can throw after the save",
            Body = "The save is committed before the flush is awaited.",
            Status = status,
            CreatedAt = Stamp,
            UpdatedAt = Stamp,
        };
        if (status == ReviewFindingStatus.Disputed)
        {
            finding.Events.Add(new ReviewFindingEvent
            {
                Id = Guid.NewGuid(),
                FindingId = finding.Id,
                Action = ReviewFindingAction.Dispute,
                ActorLogin = "author",
                Intent = ReviewReplyIntent.ByDesign,
                Text = "F1: by design.",
                SyncState = ReviewSyncState.NotApplicable,
                CreatedAt = Stamp.AddMinutes(1),
            });
        }

        run.Findings.Add(finding);
        ReviewGate? gate = null;
        if (openGate)
        {
            gate = new ReviewGate
            {
                Id = Guid.NewGuid(),
                RunId = run.Id,
                Kind = ReviewGateKind.DisputedFindings,
                Status = ReviewQueueItemStatus.Unassigned,
                OpenedAt = Stamp,
                Reasons = ["F1"],
            };
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewRuns.Add(run);
        if (gate is not null)
            db.ReviewGates.Add(gate);
        await db.SaveChangesAsync();
        return new Seeded(run.Id, finding.Id, gate?.Id ?? Guid.Empty);
    }

    private async Task<(ReviewFinding Finding, List<ReviewGate> Gates, ReviewRunStatus Status, string? Behind)> ReadAsync(Seeded seeded)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var finding = await db.ReviewFindings.AsNoTracking().Include(f => f.Events).SingleAsync(f => f.Id == seeded.FindingId);
        var gates = await db.ReviewGates.AsNoTracking().Where(g => g.RunId == seeded.RunId).ToListAsync();
        var run = await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == seeded.RunId);
        return (finding, gates, run.Status, run.BehindHeadSha);
    }

    private static ReviewService Service(IServiceProvider provider) =>
        ActivatorUtilities.CreateInstance<ReviewService>(provider, new ReviewViewer("ops", null, []));

    private sealed record Seeded(Guid RunId, Guid FindingId, Guid GateId);

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal ScriptedCodeHost Host { get; } = new();

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
            });
        }
    }
}
