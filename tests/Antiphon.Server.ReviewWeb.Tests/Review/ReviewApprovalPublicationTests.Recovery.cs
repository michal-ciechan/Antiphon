using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Review;

public sealed partial class ReviewApprovalPublicationTests
{
    private DateTime Now => Clock.GetUtcNow().UtcDateTime;

    private async Task<ReviewApprovalIntent> StageAsync(Seed seed, CodeHostStatusState state, string description, CancellationToken ct)
    {
        await using var scope = Scope();
        var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var transaction = await work.BeginAsync(ct);
        await scope.ServiceProvider.GetRequiredService<IReviewServiceStore>().LockRunWriteAsync(seed.Id, ct);
        var run = await scope.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>().TrackedWalkRunAsync(seed.Id, ct);
        var intent = Publisher(scope).Stage(run, run.Iterations.Max(i => i.Iteration), seed.Head, state, description).ShouldNotBeNull();
        await work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return intent;
    }

    private async Task<ReviewApprovalDelivery> SendAsync(ReviewApprovalIntent row, CancellationToken ct)
    {
        await using var scope = Scope();
        return await Publisher(scope).DriveAsync(row, ct);
    }

    private async Task SelectionAsync(CancellationToken ct)
    {
        var first = await SeedAsync(ct);
        var other = await SeedAsync(ct, sha: first.Head);
        var one = await StageAsync(first, CodeHostStatusState.Success, "old", ct);
        var two = await StageAsync(other, CodeHostStatusState.Pending, "winner", ct);
        var distinct = await SeedAsync(ct);
        var three = await StageAsync(distinct, CodeHostStatusState.Pending, "same prefix", ct);
        await using var scope = Scope();
        var store = Publisher(scope).Store;
        var rows = await store.DueAsync(Now, 100, ct);
        rows.Where(i => i.Sha == first.Head).Select(i => i.Sequence).ShouldBe(new[] { two.Sequence }, "key-set");
        rows.Count(i => i.Sha == first.Head || i.Sha == distinct.Head).ShouldBe(2, "key-set");
        (await SendAsync(three, ct)).ShouldBe(ReviewApprovalDelivery.Published);
        foreach (var delivery in new[] { ReviewApprovalDelivery.PendingPublish, ReviewApprovalDelivery.Published, ReviewApprovalDelivery.Superseded })
        {
            var due = delivery == ReviewApprovalDelivery.PendingPublish ? Now.AddMinutes(1) : (DateTime?)null;
            await Db(scope).ReviewApprovalIntents.Where(i => i.Sequence == two.Sequence).ExecuteUpdateAsync(
                set => set.SetProperty(i => i.NextAttemptAt, due).SetProperty(i => i.Delivery, delivery), ct);
            (await store.DueAsync(Now, 100, ct)).Any(i => i.Sha == first.Head).ShouldBeFalse("no-fallback");
            (await SendAsync(one, ct)).ShouldBe(ReviewApprovalDelivery.Superseded, "no-fallback");
            factory.Applied.Count(x => x.Sha == first.Head).ShouldBe(0, "no-fallback");
        }

        // A replacement run takes over exactly the same target, even after the old decision was published.
        await ServiceAsync(service => service.CloseAsync(distinct.Id, null, ct));
        var replacement = await SeedAsync(ct, replacing: distinct);
        var replaced = await CutRoundAsync(replacement, ct, "replacement");
        (await SendAsync(three, ct)).ShouldBe(ReviewApprovalDelivery.Superseded, "no-fallback");
        replacement.Current().ShouldBe(replacement.Withdrawal);
        (await HistoryAsync(replacement, ct)).Single().Sequence.ShouldBe(replaced.Sequence);

        var isolated = new List<(Seed Peer, CodeHostRepositoryIdentity Identity, long Sequence)>();
        foreach (var identity in new[] { Identity, Identity with { Id = 2295 }, Identity with { Issuer = new Uri("https://other.test/") } })
        {
            var peer = await SeedAsync(ct, sha: first.Head, repository: identity);
            isolated.Add((peer, identity, (await StageAsync(peer, CodeHostStatusState.Pending, "independent", ct)).Sequence));
        }
        (await store.DueAsync(Now, 100, ct)).Where(i => i.Sha == first.Head).Select(i => i.Sequence)
            .ShouldBe(isolated.Select(i => i.Sequence), "key-set");
        await Publisher(scope).RecoverAsync(ct);
        var applied = factory.Applied.Where(a => a.Sha == first.Head).ToLookup(a => a.Target.Repository);
        foreach (var (peer, identity, _) in isolated)
        {
            var target = new CodeHostTarget("github", ReviewHost.GitHub, Repo, peer.Number, Repository: identity);
            var expected = new CodeHostCommitStatus(Context, CodeHostStatusState.Pending, "independent", peer.Link);
            var write = applied[identity].ShouldHaveSingleItem("recipient");
            (write.Target, write.Status).ShouldBe((target, expected), "recipient");
            (await Host.CurrentStatusAsync(target, peer.Head, Context, ct)).ShouldBe(expected, "recipient");
        }

        var alias = await SeedAsync(ct);
        var pending = await CutRoundAsync(alias, ct, "binding");
        var settings = factory.Services.GetRequiredService<IOptions<ReviewCodeHostSettings>>().Value;
        var row = new ReviewCodeHostRepo { Repo = Repo, Host = "alias" };
        settings.Hosts["alias"] = settings.Hosts["github"];
        settings.Repos.Insert(0, row);
        try
        {
            await SendAsync(pending, ct);
            factory.Applied.Count(x => x.Sha == alias.Head).ShouldBe(0, "changed-host");
        }
        finally { settings.Repos.Remove(row); settings.Hosts.Remove("alias"); }
        await RecoverAsync(ct);
        alias.Current().ShouldBe(alias.Withdrawal);
    }

    private async Task OverlapAsync(CancellationToken ct)
    {
        var first = await SeedAsync(ct, ReviewRunStatus.Running);
        var old = await StageAsync(first, CodeHostStatusState.Success, "first", ct);
        var other = await SeedAsync(ct, sha: first.Head);
        var free = await SeedAsync(ct);
        factory.Cut.SenderBackends.Clear();
        await WhilePostingAsync(first, CodeHostStatusState.Success, () => SendAsync(old, ct), async () =>
        {
            var attempt = (await HistoryAsync(first, ct)).Single();
            attempt.Attempts.ShouldBe(1, "attempt");
            attempt.AttemptedAt.ShouldNotBeNull();
            var newer = await CutRoundAsync(other, ct, "newer");
            var available = await CutRoundAsync(free, ct, "free");
            var attempts = Host.StatusWriteAttempts;
            await using var second = Scope();
            await Publisher(second).RecoverAsync(ct);
            free.Current().ShouldBe(free.Withdrawal);
            Host.StatusWriteAttempts.ShouldBe(attempts + 1, "single-sender");
            var backends = factory.Cut.SenderBackends;
            backends.Count.ShouldBe(3);
            backends[0].ShouldNotBe(backends[1], "independent sender backends");
            Console.WriteLine($"C2294 sender PIDs {backends[0]} and {backends[1]}");
            (await HistoryAsync(other, ct)).Single().Sequence.ShouldBe(newer.Sequence);
            (await HistoryAsync(free, ct)).Single().Sequence.ShouldBe(available.Sequence);
            await ServiceAsync(service => service.CloseAsync(first.Id, null, ct));
            factory.Cut.ResultObserved = false;
            factory.Cut.AfterResult = async () =>
            {
                (await HistoryAsync(other, ct)).Single().Delivery.ShouldBe(ReviewApprovalDelivery.PendingPublish, "own-result");
            };
        }, ct);
        factory.Cut.ResultObserved.ShouldBeTrue("own-result");
        (await HistoryAsync(first, ct)).Single().Delivery.ShouldBe(ReviewApprovalDelivery.Superseded);
        factory.Applied.Where(a => a.Sha == first.Head).Select(a => a.Status.State)
            .ShouldBe(new[] { CodeHostStatusState.Success, CodeHostStatusState.Pending }, "single-sender");
        other.Current().ShouldBe(other.Withdrawal);
        var count = factory.Applied.Count;
        var reads = factory.Reads;
        await using var worker = Scope();
        await Publisher(worker).RecoverAsync(ct);
        factory.Applied.Count.ShouldBe(count);
        factory.Reads.ShouldBe(reads);
    }

    private async Task UncertaintyAsync(CancellationToken ct)
    {
        var audit = factory.Audit.Value;
        var interrupted = await SeedAsync(ct);
        var unsent = await CutRoundAsync(interrupted, ct, "attempt");
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            Host.BeforeStatus = (_, _, token) =>
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            };
            try { await Should.ThrowAsync<OperationCanceledException>(() => SendAsync(unsent, stop.Token)); }
            finally { Host.BeforeStatus = null; }
        }
        var sending = (await HistoryAsync(interrupted, ct)).Single();
        (sending.Attempts, sending.Outcome).ShouldBe((1, "sending"), "attempt");
        interrupted.Current()!.State.ShouldBe(CodeHostStatusState.Success);
        await RecoverAsync(ct);
        interrupted.Current().ShouldBe(interrupted.Withdrawal);
        var reads = factory.Reads;
        await RecoverAsync(ct);
        factory.Reads.ShouldBe(reads);
        interrupted.Pr.Statuses.Count.ShouldBe(2);

        var seed = await SeedAsync(ct);
        var target = new CodeHostTarget("github", ReviewHost.GitHub, Repo, seed.Number, Repository: Identity);
        var text = new string('x', 180);
        var decision = await StageAsync(seed, CodeHostStatusState.Success, text, ct);
        audit.Enabled = true;
        try
        {
            factory.Accepted = (_, _, _) => throw new CodeHostException(CodeHostFailureKind.Unavailable, "lost ack");
            try { await SendAsync(decision, ct); }
            finally { factory.Accepted = null; }
            var row = (await HistoryAsync(seed, ct)).Single();
            var expected = new CodeHostCommitStatus(Context, CodeHostStatusState.Success,
                ($"antiphon-write:{row.AuditKey!.Value:N} " + text)[..139] + "…", seed.Link);
            factory.Applied.Last().Status.ShouldBe(expected);
            await RecoverAsync(ct);
            factory.Applied.Count(a => a.Sha == seed.Head).ShouldBe(1, "lost-ack");
            (await HistoryAsync(seed, ct)).Single().Delivery.ShouldBe(ReviewApprovalDelivery.Published);

            foreach (var field in new[] { "state", "url", "description", "absent" })
            {
                var update = await StageAsync(seed, CodeHostStatusState.Success, text, ct);
                factory.Accepted = (_, _, _) => throw new CodeHostException(CodeHostFailureKind.Unavailable, "lost ack");
                try { await SendAsync(update, ct); }
                finally { factory.Accepted = null; }
                var applied = factory.Applied.Last().Status;
                var wrong = field switch
                {
                    "state" => applied with { State = CodeHostStatusState.Pending },
                    "url" => applied with { TargetUrl = "https://antiphon.test/other" },
                    "description" => applied with { Description = applied.Description[..90] + "y" + applied.Description[91..] },
                    _ => null,
                };
                var read = Host.ReadStatus;
                var before = factory.Applied.Count;
                Host.ReadStatus = (_, sha, _) => sha == seed.Head ? wrong : read!(target, sha, Context);
                try { await RecoverAsync(ct); }
                finally { Host.ReadStatus = read; }
                factory.Applied.Count.ShouldBe(before + 1, "current-value");
                var correction = factory.Applied.Last().Status;
                (correction.State, correction.TargetUrl, correction.Description[60..]).ShouldBe(
                    (CodeHostStatusState.Success, seed.Link, applied.Description[60..]), "current-value");
            }
            await using var scope = Scope();
            var records = await Db(scope).ReviewOutboxEvents.Where(e => e.PrNumber == seed.Number
                && e.Type == CodeHostWriteIntent.EventType).Select(e => e.Data).ToListAsync(ct);
            records.Count(r => r.Contains("status_set")).ShouldBe(9, "status-only");
            seed.Pr.Approvals.ShouldBeEmpty("status-only");
            seed.Pr.Reviews.ShouldBeEmpty("status-only");
            seed.Pr.ConversationReplies.ShouldBeEmpty("status-only");
            seed.Pr.Dismissals.ShouldBeEmpty("status-only");
        }
        finally { audit.Enabled = false; }

        var delayed = await SeedAsync(ct);
        var abandoned = await StageAsync(delayed, CodeHostStatusState.Success, "late approval", ct);
        CodeHostCommitStatus? late = null;
        Host.BeforeStatus = (_, payload, _) =>
        {
            late = payload;
            throw new CodeHostException(CodeHostFailureKind.Unavailable, "abandoned");
        };
        try { await SendAsync(abandoned, ct); }
        finally { Host.BeforeStatus = null; }
        await RoundAsync(delayed, ct);
        delayed.Current().ShouldBe(delayed.Withdrawal);
        var newer = await StageAsync(delayed, CodeHostStatusState.Pending, "new gate", ct);
        await SendAsync(newer, ct);
        await Host.SetCommitStatusAsync(target with { PrNumber = delayed.Number }, delayed.Head, late.ShouldNotBeNull(), ct);
        delayed.Current()!.State.ShouldBe(CodeHostStatusState.Success);
        await using (var restart = Scope())
            await Publisher(restart).RecoverAsync(ct);
        delayed.Current()!.State.ShouldBe(CodeHostStatusState.Success);
        await RecoverAsync(ct);
        delayed.Current().ShouldBe(delayed.Withdrawal with { Description = "new gate" }, "late-success");
        var appliedCount = delayed.Pr.Statuses.Count;
        await RecoverAsync(ct);
        delayed.Pr.Statuses.Count.ShouldBe(appliedCount);
    }

    private async Task RetriesAsync(CancellationToken ct)
    {
        var failed = await SeedAsync(ct);
        var pending = await CutRoundAsync(failed, ct, "retry");
        Host.BeforeStatus = (_, _, _) => throw new CodeHostException(CodeHostFailureKind.Unavailable, "offline");
        try
        {
            for (var n = 1; n <= 7; n++)
            {
                // Observe the committed retry before the drain can select the same row again on a zero delay.
                ReviewApprovalIntent? retry = null;
                factory.Cut.AfterResult = async () =>
                {
                    retry = (await HistoryAsync(failed, ct)).Single();
                    var scheduled = retry.NextAttemptAt - Now;
                    (scheduled > TimeSpan.Zero && scheduled <= TimeSpan.FromMinutes(15)).ShouldBeTrue("retry-delay");
                };
                try { await SendAsync(pending, ct); }
                finally { factory.Cut.AfterResult = null; }
                var row = retry.ShouldNotBeNull("retry-delay");
                row.Attempts.ShouldBe(n);
                row.Outcome.ShouldBe("Unavailable");
                var delay = row.NextAttemptAt!.Value - Now;
                Clock.Advance(delay - TimeSpan.FromMilliseconds(1));
                await SendAsync(pending, ct);
                (await HistoryAsync(failed, ct)).Single().Attempts.ShouldBe(n);
                Clock.Advance(TimeSpan.FromMilliseconds(1));
            }
        }
        finally { Host.BeforeStatus = null; }
        await SendAsync(pending, ct);
        failed.Current().ShouldBe(failed.Withdrawal);

        var batch = new List<Seed>();
        for (var i = 0; i < 3; i++)
        {
            var seed = await SeedAsync(ct);
            await CutRoundAsync(seed, ct, "batch");
            batch.Add(seed);
            Clock.Advance(TimeSpan.FromSeconds(1));
        }
        await using (var scope = Scope())
            await Publisher(scope).RecoverAsync(ct, limit: 2);
        factory.Applied.Where(x => batch.Any(b => b.Head == x.Sha)).Select(x => x.Sha)
            .ShouldBe(batch.Take(2).Select(i => i.Head), "batch");
        using var worker = new ReviewCodeHostWriteReconciler(Scopes, Options.Create(new ReviewKafkaEventSettings { Enabled = true }),
            Clock, NullLogger<ReviewCodeHostWriteReconciler>.Instance);
        factory.Cut.FailAudit = true;
        try { await worker.RunPassAsync(ct); }
        finally { factory.Cut.FailAudit = false; }
        factory.Cut.AuditFaults.ShouldBe(1);
        batch.Last().Current().ShouldBe(batch.Last().Withdrawal, "batch");

        // Reverse isolation: a failing approval listing cannot prevent an outstanding audit receipt.
        var pendingAudit = new CodeHostWriteIntent(Guid.NewGuid(), Guid.NewGuid(), "status_set", failed.Head,
            "github", ReviewHost.GitHub, Repo, failed.Number, Identity.Key, Context, "pending");
        await using var auditScope = Scope();
        await auditScope.ServiceProvider.GetRequiredService<IReviewOutboxDispatcher>().RecordHostIntentAsync(failed.Id, pendingAudit, ct);
        Clock.Advance(TimeSpan.FromMinutes(6));
        factory.Cut.FailRecovery = true;
        try { await worker.RunPassAsync(ct); }
        finally { factory.Cut.FailRecovery = false; }
        factory.Cut.RecoveryFaults.ShouldBe(1);
        (await Db(auditScope).ReviewOutboxEvents.AnyAsync(e => e.Id == pendingAudit.OutcomeId, ct)).ShouldBeTrue();
    }
}
