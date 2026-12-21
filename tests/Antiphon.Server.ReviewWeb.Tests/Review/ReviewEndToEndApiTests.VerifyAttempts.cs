using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2309 group B: every paid verifier attempt is saved under its own identity before the chain moves past it. A second
/// executor that takes the run over resumes from that ledger: it never asks an entry that already answered again, records the
/// attempt cut off in flight as interrupted (cost unknown), and books each charge once. A late answer the stale executor could not
/// commit still reaches the run total (D-4).
/// </summary>
public partial class ReviewEndToEndApiTests
{
    internal const string VerifyPrimary = "c2309-primary";
    internal const string VerifySecondary = "c2309-secondary";
    internal const string TwoEntryVerifyChain = "c2309-two";

    // B-1: price one token per batch. Both numeric(18,6) totals must reflect the sum of the exact ledger charges.
    [Test]
    [Arguments(23096, 2004, false, false, 401)]
    [Arguments(23097, 2006, false, false, 401)]
    [Arguments(23098, 2014, true, false, 403)]
    [Arguments(23099, 2024, false, true, 405)]
    public async Task C2309_V11c_pg_fractional_batches_round_only_the_cumulative_cost(
        int number, int priceTenths, bool fenced, bool reload, int expectedMicros)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var fixture = await SeedRunningVerifyAsync(number, ct);
        var claim = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IReviewWorkflowExecutorStore>();
        var now = fixture.Clock.GetUtcNow().UtcDateTime;
        (await store.ClaimAsync(fixture.Run.Id, claim, now, now - fixture.Lease, ct)).ShouldBe(1);

        async Task<ReviewVerifyLedger> LoadAsync()
        {
            var run = await store.TrackedWalkRunAsync(fixture.Run.Id, ct);
            var walk = new ReviewWalk(services, services.GetRequiredService<IReviewWalkStore>(), services.GetRequiredService<IUnitOfWork>(),
                run, run.Iterations.Single(), ReviewWorkflowYaml.LoadDefault(), fixture.Clock) { ClaimId = claim };
            return new(walk, run.Nodes.Single(n => n.Id == fixture.VerifyId), TwoEntryVerifyChain, "decision-response/1.0");
        }

        var price = ReviewTokenPricing.Price(new DecisionUsage(1, 0), priceTenths / 10m, 0m, null, null);
        var batch = NodeUsage.From([], price);
        var ledger = await LoadAsync();
        await ledger.BookSelectionAsync(batch, ct);
        if (reload)
        {
            services.GetRequiredService<AppDbContext>().ChangeTracker.Clear();
            ledger = await LoadAsync();
            ledger.Booked.ShouldBe(price);
        }
        if (fenced)
            await AddLateSpendAsync(fixture.Run.Id, ct);
        await ledger.BookSelectionAsync(batch, ct);

        var stored = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
        var verify = stored.Nodes.Single(n => n.Id == fixture.VerifyId);
        var attempts = Attempts(verify);
        attempts.Select(a => (decimal)a["costUsd"]!).ShouldBe([price, price]);
        attempts.Select(a => (Guid)a["id"]!).Distinct().Count().ShouldBe(2);
        var expected = expectedMicros / 1_000_000m;
        (stored.CostUsd, verify.CostUsd).ShouldBe((expected + (fenced ? 0.0099m : 0m), expected));
    }

    private async Task AddLateSpendAsync(Guid runId, CancellationToken ct)
    {
        await using var other = factory.Services.CreateAsyncScope();
        var db = other.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.ReviewRuns.Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CostUsd, r => r.CostUsd + 0.0099m), ct)).ShouldBe(1);
    }

    private sealed record PaymentRow(Guid AttemptId, Guid RunId, Guid ExecutionId, Guid ClaimId,
        decimal CostUsd, decimal ThroughUsd, bool RunOnly);

    private async Task<PaymentRow[]> PaymentsAsync(Guid runId, CancellationToken ct)
    {
        using var timing = TestTiming.BeginPhase(TestPhaseKind.DbSnapshot, "after");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ReviewVerifyPayments.AsNoTracking().Where(p => p.RunId == runId).OrderBy(p => p.ThroughUsd)
            .Select(p => new PaymentRow(p.AttemptId, p.RunId, p.ExecutionId, p.ClaimId, p.CostUsd, p.ThroughUsd, p.RunOnly))
            .ToArrayAsync(ct);
    }

    private static async Task<ReviewVerifyLedger> ClaimVerifyAsync(VerifyRecoveryFixture fixture, IServiceProvider services,
        Guid claim, CancellationToken ct)
    {
        using var timing = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "prepare");
        var store = services.GetRequiredService<IReviewWorkflowExecutorStore>();
        var now = fixture.Clock.GetUtcNow().UtcDateTime;
        (await store.ClaimAsync(fixture.Run.Id, claim, now, now - fixture.Lease, ct)).ShouldBe(1);
        var run = await store.TrackedWalkRunAsync(fixture.Run.Id, ct);
        var walk = new ReviewWalk(services, services.GetRequiredService<IReviewWalkStore>(), services.GetRequiredService<IUnitOfWork>(),
            run, run.Iterations.Single(), ReviewWorkflowYaml.LoadDefault(), fixture.Clock) { ClaimId = claim };
        var node = run.Nodes.Single(n => n.Id == fixture.VerifyId);
        node.Status = ReviewNodeStatus.Running;
        return new(walk, node, TwoEntryVerifyChain, "decision-response/1.0");
    }

    // Capture a real paid finish before rollback, then drop that tracker and take over the expired lease.
    private async Task<(VerifyPayment Payment, ReviewVerifyLedger Successor)> RolledBackSelectionAsync(
        VerifyRecoveryFixture fixture, decimal price, IServiceProvider successor, CancellationToken ct)
    {
        var claim = Guid.NewGuid();
        VerifyPayment payment;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var first = await ClaimVerifyAsync(fixture, scope.ServiceProvider, claim, ct);
            factory.VerifyCut.ArmSelection(fixture.VerifyId, true, _ => throw new InvalidOperationException(ReceiptCutMessage));
            try
            {
                var error = await Should.ThrowAsync<VerifyPaymentSaveException>(() => first.BookSelectionAsync(NodeUsage.From([], price), ct));
                error.Message.ShouldContain(ReceiptCutMessage);
                payment = factory.VerifyCut.Selection.ShouldNotBeNull();
                payment.AttemptId.ShouldNotBe(Guid.Empty);
                (payment.RunId, payment.ExecutionId, payment.ClaimId, payment.CostUsd, payment.PriorUsd)
                    .ShouldBe((fixture.Run.Id, fixture.VerifyId, claim, price, 0m));
            }
            finally
            {
                factory.VerifyCut.Clear();
            }
        }
        (await PaymentsAsync(payment.RunId, ct)).ShouldBeEmpty();
        (await ReadRecoveryRunAsync(payment.RunId, ct)).CostUsd.ShouldBe(0m);
        fixture.Clock.Advance(fixture.Lease + TimeSpan.FromSeconds(1));
        return (payment, await ClaimVerifyAsync(fixture, successor, Guid.NewGuid(), ct));
    }

    [Test]
    [Arguments(26441, true)]
    [Arguments(26442, false)]
    public async Task C2644_pg_fractional_recovery_keeps_unrelated_spend(int number, bool recoveryFirst)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        const decimal price = 0.0002004m;
        var fixture = await SeedRunningVerifyAsync(number, ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var (payment, successor) = await RolledBackSelectionAsync(fixture, price, scope.ServiceProvider, ct);
        using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture));
        await AddLateSpendAsync(payment.RunId, ct);
        if (!recoveryFirst)
            await successor.BookSelectionAsync(NodeUsage.From([], price), ct);
        var result = await executor.RecoverPaymentAsync(payment, ct);
        if (recoveryFirst)
            await successor.BookSelectionAsync(NodeUsage.From([], price), ct);

        var run = await ReadRecoveryRunAsync(payment.RunId, ct);
        var node = run.Nodes.Single(n => n.Id == payment.ExecutionId);
        (run.CostUsd, node.CostUsd).ShouldBe((0.010301m, 0.000200m));
        result.ShouldBe((VerifySettlement.Recorded, true));
        var id = (Guid)Attempts(node).ShouldHaveSingleItem()["id"]!;
        id.ShouldNotBe(payment.AttemptId);
        var rows = await PaymentsAsync(run.Id, ct);
        rows.Select(p => (p.CostUsd, p.ThroughUsd)).ShouldBe([(price, price), (price, 0.0004008m)]);
        rows.Select(p => p.RunOnly).ShouldBe([recoveryFirst, !recoveryFirst]);
        rows.Single(p => p.RunOnly).AttemptId.ShouldBe(payment.AttemptId);
        rows.Single(p => !p.RunOnly).AttemptId.ShouldBe(id);
        (await executor.RecoverPaymentAsync(payment, ct)).ShouldBe((VerifySettlement.AlreadyRecorded, true));
        (await PaymentsAsync(run.Id, ct)).ShouldBe(rows);
        (await ReadRecoveryRunAsync(run.Id, ct)).CostUsd.ShouldBe(0.010301m);
    }

    [Test]
    [Arguments(26443, true)]
    [Arguments(26444, false)]
    public async Task C2644_pg_adjustment_replay_is_atomic(int number, bool committed)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var fixture = await SeedRunningVerifyAsync(number, ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var (payment, _) = await RolledBackSelectionAsync(fixture, 0.0002m, scope.ServiceProvider, ct);
        using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture));
        bool? acquired = null;
        var fired = false;
        factory.VerifyCut.ArmAdjustment(payment.AttemptId, !committed, async token =>
        {
            using var probe = TestTiming.BeginPhase(TestPhaseKind.DbSnapshot, "wait");
            await using var other = factory.Services.CreateAsyncScope();
            var db = other.ServiceProvider.GetRequiredService<AppDbContext>();
            acquired = await CapacityLockProbe.TryNowaitAsync(db.Database.GetConnectionString()!, "ReviewRuns", payment.RunId, token);
        }, _ =>
        {
            fired = true;
            throw new InvalidOperationException(ReceiptCutMessage);
        });
        try
        {
            using var timing = TestTiming.BeginPhase(TestPhaseKind.OurCode, "run");
            (await executor.RecoverPaymentAsync(payment, ct)).Outcome.ShouldBe(VerifySettlement.Unresolved);
        }
        finally
        {
            factory.VerifyCut.Clear();
        }
        fired.ShouldBeTrue("the run-only payment reached the transaction cut");
        acquired.ShouldBe(false, "a competing FOR UPDATE NOWAIT must fail with 55P03 before the adjustment writes");
        var expected = new PaymentRow(payment.AttemptId, payment.RunId, payment.ExecutionId, payment.ClaimId, 0.0002m, 0.0002m, true);
        (await ReadRecoveryRunAsync(payment.RunId, ct)).CostUsd.ShouldBe(committed ? 0.0002m : 0m);
        (await PaymentsAsync(payment.RunId, ct)).ShouldBe(committed ? new[] { expected } : Array.Empty<PaymentRow>());

        var results = await Task.WhenAll(executor.RecoverPaymentAsync(payment, ct), executor.RecoverPaymentAsync(payment, ct));
        results.Count(r => r.Outcome == VerifySettlement.Recorded).ShouldBe(committed ? 0 : 1);
        results.Count(r => r.Outcome == VerifySettlement.AlreadyRecorded).ShouldBe(committed ? 2 : 1);
        (await ReadRecoveryRunAsync(payment.RunId, ct)).CostUsd.ShouldBe(0.0002m);
        (await PaymentsAsync(payment.RunId, ct)).ShouldHaveSingleItem().ShouldBe(expected);
    }

    [Test]
    public async Task C2644_pg_recovery_refuses_unproved_identity()
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var fixture = await SeedRunningVerifyAsync(26445, ct);
        var other = await SeedRunningVerifyAsync(26446, ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var (payment, _) = await RolledBackSelectionAsync(fixture, 0.0002m, scope.ServiceProvider, ct);
        using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture));
        async Task RefusedAsync(VerifyPayment invalid) =>
            (await executor.RecoverPaymentAsync(invalid, ct)).Outcome.ShouldBe(VerifySettlement.Unresolved);
        await RefusedAsync(payment with { AttemptId = Guid.Empty });
        await RefusedAsync(payment with { ClaimId = Guid.Empty });
        await RefusedAsync(payment with { ExecutionId = other.VerifyId });
        await RefusedAsync(payment with { CostUsd = 0m });
        (await PaymentsAsync(payment.RunId, ct)).ShouldBeEmpty();
        (await ReadRecoveryRunAsync(payment.RunId, ct)).CostUsd.ShouldBe(0m);
        (await executor.RecoverPaymentAsync(payment, ct)).ShouldBe((VerifySettlement.Recorded, true));
        await RefusedAsync(payment with { CostUsd = 0.0002001m });
        await RefusedAsync(payment with { ClaimId = Guid.NewGuid() });
        (await executor.RecoverPaymentAsync(payment, ct)).ShouldBe((VerifySettlement.AlreadyRecorded, true));
        (await PaymentsAsync(payment.RunId, ct)).ShouldHaveSingleItem().ShouldBe(
            new PaymentRow(payment.AttemptId, payment.RunId, payment.ExecutionId, payment.ClaimId, 0.0002m, 0.0002m, true));
        (await ReadRecoveryRunAsync(payment.RunId, ct)).CostUsd.ShouldBe(0.0002m);
    }

    [Test]
    public async Task C2644_pg_close_during_a_paid_call_books_only_that_call_and_stops_the_chain()
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var fixture = await SeedRunningVerifyAsync(26447, ct, verifyChain: TwoEntryVerifyChain, secondFinding: true);
        var id = fixture.Run.Id;
        var correlation = $"verify-{id:N}-1";
        const decimal price = 0.0042m;
        using var client = factory.CreateClient();
        using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture));
        ReviewRun? closed = null;
        factory.Completions.Prompted = async (request, options, token) =>
        {
            if (request.CorrelationId != correlation || options.ProviderId != VerifyPrimary)
                return null;
            // Close before returning the priced partial answer. C2 would normally reach the second provider.
            using var response = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "during Verify" }, token);
            response.EnsureSuccessStatusCode();
            closed = await ReadRecoveryRunAsync(id, token);
            return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.9, name => name.EndsWith("_c1", StringComparison.Ordinal), price);
        };
        try
        {
            (await executor.RunPendingAsync(ct)).ShouldBe(1);
        }
        finally
        {
            factory.Completions.Prompted = null;
        }

        var before = closed.ShouldNotBeNull();
        (before.Status, before.CostUsd).ShouldBe((ReviewRunStatus.Closed, 0m));
        var node = before.Nodes.Single(n => n.Id == fixture.VerifyId);
        node.Status.ShouldBe(ReviewNodeStatus.Skipped);
        var started = Attempts(node).ShouldHaveSingleItem();
        ((string?)started["provider"], (string?)started["state"]).ShouldBe((VerifyPrimary, "started"));
        var payment = new VerifyPayment((Guid)started["id"]!, id, node.Id, before.ExecutorClaimId!.Value, price, 0m);
        var stored = await ReadRecoveryRunAsync(id, ct);
        (stored.CostUsd, factory.Completions.Requests.Count(r => r.CorrelationId == correlation)).ShouldBe((price, 1));
        AssertOnlySpendChanged(before, stored);
        (await PaymentsAsync(id, ct)).ShouldHaveSingleItem().ShouldBe(
            new PaymentRow(payment.AttemptId, id, node.Id, payment.ClaimId, price, price, true));
        (await executor.RecoverPaymentAsync(payment, ct)).ShouldBe((VerifySettlement.AlreadyRecorded, false));
        (await ReadRecoveryRunAsync(id, ct)).CostUsd.ShouldBe(price);
    }

    [Test]
    public Task C2644_pg_uncertain_payment_cannot_fail_a_refreshed_iteration_before_its_claim() =>
        WithUnitsAsync(26448, async (fixture, ct) =>
        {
            using var client = factory.CreateClient();
            using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture));
            var id = fixture.Run.Id;
            var settings = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
            var enabled = settings.Enabled;
            ReviewRun? refreshed = null;
            try
            {
                // Only the explicit pass runs. Refresh wakes the hosted poller, which would replace the payer's claim.
                settings.Enabled = false;
                factory.VerifyCut.ArmSelection(fixture.VerifyId, rollBack: true, async token =>
                {
                    fixture.Pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
                    using var response = await client.PostAsync($"/api/review-runs/{id}/refresh", null, token);
                    response.EnsureSuccessStatusCode();
                    refreshed = await ReadRecoveryRunAsync(id, token);
                    throw new InvalidOperationException(ReceiptCutMessage);
                });
                (await executor.RunPendingAsync(ct)).ShouldBe(1);

                var payment = factory.VerifyCut.Selection.ShouldNotBeNull();
                var queued = refreshed.ShouldNotBeNull();
                (queued.Status, queued.CostUsd, queued.ExecutorClaimId!.Value).ShouldBe((ReviewRunStatus.Queued, 0m, payment.ClaimId));
                queued.Iterations.Single(i => i.Iteration == 2 && i.Trigger == "push").HeadSha.ShouldBe(FixedHeadSha);
                var payer = queued.Nodes.Single(n => n.Id == fixture.VerifyId);
                (payer.Iteration, payer.Status).ShouldBe((1, ReviewNodeStatus.Running));
                var stored = await ReadRecoveryRunAsync(id, ct);
                stored.CostUsd.ShouldBe(0.0002m);
                (await PaymentsAsync(id, ct)).ShouldHaveSingleItem().ShouldBe(
                    new PaymentRow(payment.AttemptId, id, payer.Id, payment.ClaimId, 0.0002m, 0.0002m, true));
                AssertOnlySpendChanged(queued, stored);
                factory.Decisions.Requests.ShouldHaveSingleItem();
                factory.Completions.Requests.ShouldNotContain(r => r.CorrelationId == $"verify-{id:N}-1");
            }
            finally
            {
                try
                {
                    // Leave no queued work for the next test in the shared host.
                    using var close = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "fixture complete" }, ct);
                    close.EnsureSuccessStatusCode();
                }
                finally
                {
                    settings.Enabled = enabled;
                }
            }
        });

    private static void AssertOnlySpendChanged(ReviewRun before, ReviewRun after)
    {
        after.Status.ShouldBe(before.Status);
        (after.Stage, after.WaitingOn, after.ExecutorClaimId, after.UpdatedAt, after.Round)
            .ShouldBe((before.Stage, before.WaitingOn, before.ExecutorClaimId, before.UpdatedAt, before.Round));
        after.Iterations.Select(i => (i.Id, i.Iteration, i.HeadSha)).ShouldBe(before.Iterations.Select(i => (i.Id, i.Iteration, i.HeadSha)), ignoreOrder: true);
        after.Nodes.Select(n => (n.Id, n.Status, n.CostUsd, n.Summary, n.CompletedAt, n.OutputJson))
            .ShouldBe(before.Nodes.Select(n => (n.Id, n.Status, n.CostUsd, n.Summary, n.CompletedAt, n.OutputJson)), ignoreOrder: true);
    }

    // B-2: identical exceptions on either side of the real commit. Read the outcome independently before the executor sees it.
    [Test]
    [Arguments(230910, false, false)]
    [Arguments(230911, false, true)]
    [Arguments(230912, true, true)]
    public Task C2309_V6c_pg_an_uncertain_units_commit_keeps_only_durable_spend(int number, bool committed, bool fenced) =>
        WithUnitsAsync(number, async (fixture, ct) =>
        {
            var log = new RecordingExecutorLog();
            using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock,
                OnlyFixtureRun(fixture), (ILogger<ReviewWorkflowExecutor>)log);
            ReviewRun? beforeRecovery = null;
            if (!fenced)
            {
                // An uncertain payment must stop even a normally optional node.
                factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value.OnFailure["verify"] = "continue";
                factory.Decisions.BeforeDecision = _ => factory.ReviewerCut.Arm(fixture.VerifyId);
            }
            else
                factory.VerifyCut.ArmSelection(fixture.VerifyId, !committed, async token =>
                {
                    beforeRecovery = await ReadRecoveryRunAsync(fixture.Run.Id, token);
                    await AddLateSpendAsync(fixture.Run.Id, token);
                    throw new InvalidOperationException(ReceiptCutMessage);
                });

            (await executor.RunPendingAsync(ct)).ShouldBe(1);
            var run = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
            var verify = run.Nodes.Single(n => n.Id == fixture.VerifyId);
            verify.Summary.ShouldNotBeNull().ShouldContain(ReceiptCutMessage);
            (run.Status, verify.Status).ShouldBe((ReviewRunStatus.Failed, ReviewNodeStatus.Failed));
            factory.Decisions.Requests.ShouldHaveSingleItem().Questions.Count.ShouldBe(2);
            if (fenced)
            {
                var prior = beforeRecovery.ShouldNotBeNull();
                var node = prior.Nodes.Single(n => n.Id == fixture.VerifyId);
                prior.CostUsd.ShouldBe(committed ? 0.0002m : 0m);
                if (committed)
                    ((decimal)Attempts(node).ShouldHaveSingleItem()["costUsd"]!).ShouldBe(0.0002m);
                else
                    node.OutputJson.ShouldBeNull();
            }
            else
                factory.ReviewerCut.Fired.ShouldBe(1);
            factory.Completions.Requests.ShouldNotContain(r => r.CorrelationId == $"verify-{run.Id:N}-1");
            (run.CostUsd, verify.CostUsd).ShouldBe((fenced ? 0.0101m : 0.0002m, committed ? 0.0002m : 0m));
            var row = (await PaymentsAsync(run.Id, ct)).ShouldHaveSingleItem();
            row.AttemptId.ShouldNotBe(Guid.Empty);
            if (fenced)
                row.AttemptId.ShouldBe(factory.VerifyCut.Selection.ShouldNotBeNull().AttemptId);
            log.Entries.ShouldContain(e => e.Level == LogLevel.Error && e.Message.Contains(row.AttemptId.ToString()));
            (row.ExecutionId, row.ClaimId, row.CostUsd, row.ThroughUsd, row.RunOnly)
                .ShouldBe((fixture.VerifyId, run.ExecutorClaimId!.Value, 0.0002m, 0.0002m, !committed));
        });

    // B-2a/b: let the successor replace the ledger with its final output before the first executor learns of the failure.
    [Test]
    [Arguments(230913, true, false)]
    [Arguments(230914, false, true)]
    [Arguments(230915, false, false)]
    [Arguments(26440, true, true)]
    public Task C2309_V6d_pg_an_uncertain_payment_never_charges_the_successor(int number, bool committed, bool cancel) =>
        WithUnitsAsync(number, async (fixture, ct) =>
        {
            var decisions = factory.Decisions.CaptureCurrentFlow();
            using var firstToken = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var log = new RecordingExecutorLog();
            using var first = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock,
                OnlyFixtureRun(fixture), (ILogger<ReviewWorkflowExecutor>)log);
            using var second = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture));
            ReviewRun? before = null;
            ReviewRun? parked = null;
            PaymentRow[]? initialRows = null;
            PaymentRow[]? parkedRows = null;
            var secondPass = 0;
            factory.VerifyCut.ArmSelection(fixture.VerifyId, !committed, async token =>
            {
                before = await ReadRecoveryRunAsync(fixture.Run.Id, token);
                initialRows = await PaymentsAsync(fixture.Run.Id, token);
                fixture.Clock.Advance(fixture.Lease + TimeSpan.FromSeconds(1));
                secondPass = await second.RunPendingAsync(ct);
                parked = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
                parkedRows = await PaymentsAsync(fixture.Run.Id, ct);
                if (cancel)
                {
                    firstToken.Cancel();
                    firstToken.Token.ThrowIfCancellationRequested();
                }
                throw new InvalidOperationException(ReceiptCutMessage);
            });

            if (cancel)
                await Should.ThrowAsync<OperationCanceledException>(() => first.RunPendingAsync(firstToken.Token));
            else
                (await first.RunPendingAsync(firstToken.Token)).ShouldBe(1);

            var original = before.ShouldNotBeNull();
            var payment = factory.VerifyCut.Selection.ShouldNotBeNull();
            payment.AttemptId.ShouldNotBe(Guid.Empty);
            payment.ClaimId.ShouldNotBe(Guid.Empty);
            (payment.RunId, payment.ExecutionId, payment.ClaimId, payment.CostUsd, payment.PriorUsd)
                .ShouldBe((fixture.Run.Id, fixture.VerifyId, original.ExecutorClaimId!.Value, 0.0002m, 0m));
            var node = original.Nodes.Single(n => n.Id == fixture.VerifyId);
            original.CostUsd.ShouldBe(committed ? 0.0002m : 0m);
            if (committed)
            {
                var attempt = Attempts(node).ShouldHaveSingleItem();
                ((Guid)attempt["id"]!, (string?)attempt["state"], (decimal?)attempt["costUsd"])
                    .ShouldBe((payment.AttemptId, "finished", 0.0002m));
            }
            else
                node.OutputJson.ShouldBeNull();

            secondPass.ShouldBe(1);
            var successor = parked.ShouldNotBeNull();
            successor.ExecutorClaimId!.Value.ShouldNotBe(Guid.Empty);
            successor.ExecutorClaimId.ShouldNotBe(original.ExecutorClaimId);
            successor.Status.ShouldBe(ReviewRunStatus.AwaitingFixes);
            var completed = AssertCommittedVerify(successor, fixture);
            JsonNode.Parse(completed.OutputJson!)!.AsObject().ContainsKey(ReviewVerifyLedger.Key).ShouldBeFalse();
            decisions.Select(r => r.Questions.Count).ShouldBe([2, 2]);
            const decimal incurred = 2 * 0.0002m + 0.001m;
            var durable = committed ? incurred : incurred - 0.0002m;
            (successor.CostUsd, completed.CostUsd).ShouldBe((durable, durable));

            async Task<PaymentRow[]> AssertSettledAsync()
            {
                var stored = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
                var verify = AssertCommittedVerify(stored, fixture);
                (stored.CostUsd, verify.CostUsd).ShouldBe((incurred, durable));
                (stored.Status, stored.Stage, stored.WaitingOn, stored.ExecutorClaimId, stored.UpdatedAt)
                    .ShouldBe((successor.Status, successor.Stage, successor.WaitingOn, successor.ExecutorClaimId, successor.UpdatedAt));
                (verify.Summary, verify.CompletedAt, verify.OutputJson).ShouldBe((completed.Summary, completed.CompletedAt, completed.OutputJson));
                decisions.Select(r => r.Questions.Count).ShouldBe([2, 2]);
                return await PaymentsAsync(fixture.Run.Id, ct);
            }

            var receipts = await AssertSettledAsync();
            var payer = new PaymentRow(payment.AttemptId, original.Id, fixture.VerifyId, payment.ClaimId,
                0.0002m, committed ? 0.0002m : incurred, !committed);
            receipts.Where(p => p.AttemptId == payment.AttemptId).ShouldHaveSingleItem().ShouldBe(payer);
            initialRows.ShouldNotBeNull().ShouldBe(committed ? new[] { payer } : Array.Empty<PaymentRow>());
            parkedRows.ShouldNotBeNull().ShouldBe(receipts.Where(p => !p.RunOnly).ToArray());
            receipts.Select(p => p.AttemptId).Distinct().Count().ShouldBe(3);
            receipts.ShouldAllBe(p => p.AttemptId != Guid.Empty && p.ExecutionId == fixture.VerifyId);
            var others = receipts.Where(p => p.AttemptId != payment.AttemptId).ToArray();
            others.ShouldAllBe(p => !p.RunOnly && p.ClaimId == successor.ExecutorClaimId);
            others.Select(p => (p.CostUsd, p.ThroughUsd)).ShouldBe([(0.0002m, durable - 0.001m), (0.001m, durable)]);
            log.Entries.ShouldContain(e => e.Level == LogLevel.Error && e.Message.Contains(fixture.Run.Id.ToString())
                && e.Message.Contains(payment.AttemptId.ToString()) && e.Message.Contains("uncertain")
                && e.Message.Contains(committed ? "AlreadyRecorded" : "Recorded"));
            for (var i = 0; i < 2; i++)
            {
                (await first.RecoverPaymentAsync(payment, ct)).ShouldBe((VerifySettlement.AlreadyRecorded, true));
                (await AssertSettledAsync()).ShouldBe(receipts);
            }
        });

    [Test]
    public Task C2309_V6e_pg_an_uninterrupted_units_walk_books_each_charge_once() =>
        WithUnitsAsync(230916, async (fixture, ct) =>
        {
            using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture));
            (await executor.RunPendingAsync(ct)).ShouldBe(1);
            var run = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
            var verify = AssertCommittedVerify(run, fixture);
            factory.Decisions.Requests.ShouldHaveSingleItem().Questions.Count.ShouldBe(2);
            (run.CostUsd, verify.CostUsd).ShouldBe((0.0012m, 0.0012m));
        });

    private async Task WithUnitsAsync(int number, Func<VerifyRecoveryFixture, CancellationToken, Task> check)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var fixture = await SeedRunningVerifyAsync(number, ct);
        var selection = factory.Services.GetRequiredService<IOptions<ReviewContextSelectionSettings>>().Value;
        var original = selection.Verify;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value.OnFailure;
        var previous = policy.GetValueOrDefault("verify");
        var capabilities = factory.Host.Capabilities;
        var path = (HeadSha, "src/Lease.cs");
        var tests = (HeadSha, "tests/LeaseTests.cs");
        var oldSource = factory.Host.FileContents.GetValueOrDefault(path);
        var oldTests = factory.Host.FileContents.GetValueOrDefault(tests);
        try
        {
            policy["verify"] = "stop";
            selection.Verify = new()
            {
                Mode = ReviewVerifyContextMode.Units,
                Scorers = [new() { Kind = ReviewContextScorerKind.DecisionModel, Chain = "decisions-default" }],
            };
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[path] = new string('\n', 54) + "enum Lease { Open }";
            factory.Host.FileContents[tests] = "enum LeaseTest { Closed }";
            factory.Decisions.Yes("unit_0", 1).Yes("unit_1", 1);
            await check(fixture, ct);
        }
        finally
        {
            factory.VerifyCut.Clear();
            factory.ReviewerCut.Clear();
            factory.Decisions.BeforeDecision = null;
            factory.Host.Capabilities = capabilities;
            selection.Verify = original;
            if (previous is null) policy.Remove("verify");
            else policy["verify"] = previous;
            if (oldSource is null) factory.Host.FileContents.TryRemove(path, out _);
            else factory.Host.FileContents[path] = oldSource;
            if (oldTests is null) factory.Host.FileContents.TryRemove(tests, out _);
            else factory.Host.FileContents[tests] = oldTests;
        }
    }

    /// <summary>
    /// V-3 (D-5, D-6, D-7): primary answers C1 only ($0.0042); the first executor is held in secondary's call for C2. While it is
    /// held the ledger is committed (primary finished and booked, secondary started). The clock passes the lease and a second
    /// executor takes over: it asks only secondary, for C2 only ($0.0017), records the first's secondary call as interrupted, and
    /// books each charge once.
    /// </summary>
    [Test]
    public async Task C2309_V1_pg_a_paid_partial_answer_survives_a_takeover_and_is_never_asked_again()
    {
        // Every assertion is made before the first executor is released; it is then cancelled, so V-3 holds without group A.
        await using var world = await TakeoverWorldAsync(23093);
    }

    /// <summary>
    /// V-11 (D-4, group A landed): the V-3 recipe, then the first executor's held secondary call answers after the second executor
    /// parked the run ($0.0099). Its save is refused by the claim fence, so the node keeps the second executor's result, but the
    /// paid charge is added to the run total and a warning names the run and the late attempt.
    /// </summary>
    [Test]
    public async Task C2309_V3_pg_a_fenced_late_attempt_still_adds_its_charge_to_the_run_total()
    {
        await using var world = await TakeoverWorldAsync(23094);
        world.Gate.TrySetResult();
        (await world.First!.WaitAsync(world.Ct)).ShouldBe(1, "the stale executor's pass ends normally");

        var run = await ReadRecoveryRunAsync(world.Fixture.Run.Id, world.Ct);
        var verify = run.Nodes.Single(n => n.Id == world.Fixture.VerifyId);
        verify.CostUsd.ShouldBe(0.0059m, "the node row stays the second executor's");
        verify.OutputJson.ShouldBe(world.ParkedVerifyOutput);
        run.CostUsd.ShouldBe(0.0158m, "the late paid attempt is added to the run total (0.0042 + 0.0017 + 0.0099)");
        world.FirstLog.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains(world.Fixture.Run.Id.ToString())
            && e.Message.Contains(world.LateAttemptId), "a warning names the run and the late attempt");
        world.FirstLog.Entries.Where(e => e.Level >= LogLevel.Error).ShouldBeEmpty();
        var late = (await PaymentsAsync(run.Id, world.Ct)).Where(p => p.RunOnly).ShouldHaveSingleItem();
        (late.AttemptId, late.ExecutionId, late.CostUsd, late.ThroughUsd)
            .ShouldBe((Guid.Parse(world.LateAttemptId), verify.Id, 0.0099m, 0.0158m));
        late.ClaimId.ShouldBe(world.FirstClaim);
    }

    /// <summary>
    /// V-11b: the stale answer is paid while the new owner is still waiting on secondary. Its next save must keep both charges.
    /// </summary>
    [Test]
    public async Task C2309_V11b_pg_the_new_owner_keeps_fenced_spend_when_it_books_its_own_answer()
    {
        await using var world = await TakeoverWorldAsync(23095, lateBeforePark: true);
    }

    /// <summary>V-3/V-11/V-11b share the takeover. Only V-11b releases the first executor before the second parks.</summary>
    private async Task<TakeoverWorld> TakeoverWorldAsync(int number, bool lateBeforePark = false)
    {
        var deadline = new CancellationTokenSource(StepTimeout * 2);
        var ct = deadline.Token;
        var firstToken = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fixture = await SeedRunningVerifyAsync(number, ct, verifyChain: TwoEntryVerifyChain, secondFinding: true);
        var correlation = $"verify-{fixture.Run.Id:N}-1";
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = 0;
        var secondary = 0;
        factory.Completions.Prompted = async (request, options, token) =>
        {
            if (request.CorrelationId != correlation)
                return null;
            if (options.ProviderId == VerifyPrimary)
            {
                Interlocked.Increment(ref primary);
                return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.9, name => name.EndsWith("_c1", StringComparison.Ordinal), 0.0042m);
            }

            if (options.ProviderId != VerifySecondary)
                return null;
            if (Interlocked.Increment(ref secondary) == 1)
            {
                held.TrySetResult();
                await gate.Task.WaitAsync(token);
                return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.9, costUsd: 0.0099m);
            }

            if (lateBeforePark)
            {
                secondHeld.TrySetResult();
                await secondGate.Task.WaitAsync(token);
            }
            return ScriptedCompletions.VerifyAnswer(request, options, _ => 0.9, costUsd: 0.0017m);
        };
        var firstLog = new RecordingExecutorLog();
        var first = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture),
            (ILogger<ReviewWorkflowExecutor>)firstLog);
        var second = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(factory.Services, fixture.Clock, OnlyFixtureRun(fixture));
        var world = new TakeoverWorld(fixture, gate, firstLog, ct, async pass =>
        {
            firstToken.Cancel();
            if (pass is not null)
                await Task.WhenAny(pass);
            factory.Completions.Prompted = null;
            first.Dispose();
            second.Dispose();
            firstToken.Dispose();
            deadline.Dispose();
        });
        try
        {
            world.First = first.RunPendingAsync(firstToken.Token);
            await held.Task.WaitAsync(ct);

            // Busy read: the first executor is held in secondary's call. Primary's paid answer is already committed and booked, and
            // the run keeps the step's own state (R-2): Running, waiting on the bot.
            var busy = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
            busy.Status.ShouldBe(ReviewRunStatus.Running);
            busy.WaitingOn.ShouldBe(ReviewWaitingOn.Bot);
            var busyVerify = busy.Nodes.Single(n => n.Id == fixture.VerifyId);
            busyVerify.Status.ShouldBe(ReviewNodeStatus.Running);
            var attempts = Attempts(busyVerify);
            attempts.Select(a => ((string?)a["provider"], (string?)a["state"])).ShouldBe(
                [(VerifyPrimary, "finished"), (VerifySecondary, "started")], "each attempt is saved before the chain moves past it");
            ((string?)attempts[0]["calls"]![0]!["outcome"]).ShouldBe("ok");
            ((decimal?)attempts[0]["costUsd"]).ShouldBe(0.0042m);
            busyVerify.CostUsd.ShouldBe(0.0042m, "primary's charge is booked in its own save");
            busy.CostUsd.ShouldBe(0.0042m);
            world.LateAttemptId = ((string?)attempts[1]["id"]).ShouldNotBeNull();
            world.FirstClaim = busy.ExecutorClaimId!.Value;

            fixture.Clock.Advance(fixture.Lease + TimeSpan.FromSeconds(1));
            var secondPass = second.RunPendingAsync(ct);
            try
            {
                if (lateBeforePark)
                {
                    await secondHeld.Task.WaitAsync(ct);
                    gate.TrySetResult();
                    (await world.First.WaitAsync(ct)).ShouldBe(1);
                    var charged = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
                    charged.Status.ShouldBe(ReviewRunStatus.Running);
                    charged.CostUsd.ShouldBe(0.0141m, "the stale answer was added before the new owner booked its own answer");
                }
            }
            finally
            {
                secondGate.TrySetResult();
                (await secondPass).ShouldBe(1);
            }

            var run = await ReadRecoveryRunAsync(fixture.Run.Id, ct);
            run.Status.ShouldBe(ReviewRunStatus.AwaitingFixes);
            (Volatile.Read(ref primary), Volatile.Read(ref secondary)).ShouldBe((1, 2), "primary answered once and is never asked again");
            var verify = run.Nodes.Single(n => n.Id == fixture.VerifyId);
            verify.Status.ShouldBe(ReviewNodeStatus.Succeeded, verify.Summary);
            var (calls, _) = NodeDecisionFields.ReadCalls(verify);
            calls.Select(c => (c.Provider, c.Outcome, c.CostUsd)).ShouldBe(
                [(VerifyPrimary, "ok", 0.0042m), (VerifySecondary, "Interrupted", 0m), (VerifySecondary, "ok", 0.0017m)]);
            calls[1].Reason.ShouldBe("interrupted before its answer was recorded; the provider may have charged it");
            verify.CostSource.ShouldBe("unpriced", "the interrupted call's cost is unknown, not zero");
            ReviewWalk.Output<VerifyOutput>(verify).ShouldNotBeNull().Kept.ShouldBe(["C1", "C2"]);
            verify.CostUsd.ShouldBe(0.0059m);
            run.CostUsd.ShouldBe(lateBeforePark ? 0.0158m : 0.0059m, "each charge including any fenced spend is booked once");
            verify.Summary.ShouldNotBeNull().ShouldContain("1 attempts interrupted, cost unknown");
            world.ParkedVerifyOutput = verify.OutputJson;
            return world;
        }
        catch
        {
            await world.DisposeAsync();
            throw;
        }
    }

    private static List<JsonNode> Attempts(ReviewNodeExecution execution)
    {
        var root = JsonNode.Parse(execution.OutputJson.ShouldNotBeNull("the verify ledger is saved"))!.AsObject();
        return root["verifyAttempts"].ShouldNotBeNull("the verify ledger is saved").AsArray().Select(a => a!).ToList();
    }

    private sealed class TakeoverWorld(VerifyRecoveryFixture fixture, TaskCompletionSource gate, RecordingExecutorLog firstLog,
        CancellationToken ct, Func<Task<int>?, Task> dispose) : IAsyncDisposable
    {
        public VerifyRecoveryFixture Fixture { get; } = fixture;
        public TaskCompletionSource Gate { get; } = gate;
        public RecordingExecutorLog FirstLog { get; } = firstLog;
        public CancellationToken Ct { get; } = ct;
        public Task<int>? First { get; set; }
        public string LateAttemptId { get; set; } = "";
        public Guid FirstClaim { get; set; }
        public string? ParkedVerifyOutput { get; set; }

        /// <summary>Cancels the first executor (its held call ends with it) and waits for its pass before disposing both.</summary>
        public async ValueTask DisposeAsync() => await dispose(First);
    }
}
