using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2524: the reviewer slot queue of the one-shot transports. Live calls take a free slot before eval and other dry runs, eval
/// calls hold at most <c>Review:Evals:MaxParallel</c> slots inside the transport's limit, and a cancelled wait leaves the queue.
/// </summary>
[Category("Unit")]
public sealed class ReviewReviewerSlotsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Test]
    public async Task A_live_call_takes_a_freed_slot_before_eval_and_dry_run_calls_that_queued_earlier()
    {
        var slots = new ReviewReviewerSlots(total: 1, evalLimit: 1);
        var held = await slots.WaitAsync(ReviewReviewerSlotKind.Live, default);
        var eval = slots.WaitAsync(ReviewReviewerSlotKind.Eval, default);
        var dry = slots.WaitAsync(ReviewReviewerSlotKind.DryRun, default);
        var live = slots.WaitAsync(ReviewReviewerSlotKind.Live, default);
        (eval.IsCompleted, dry.IsCompleted, live.IsCompleted).ShouldBe((false, false, false));
        slots.Waiting.ShouldBe(3);

        held.Dispose();
        var liveLease = await live.WaitAsync(Wait);
        (eval.IsCompleted, dry.IsCompleted).ShouldBe((false, false), "the live call queued last and still went first");

        liveLease.Dispose();
        var evalLease = await eval.WaitAsync(Wait);
        dry.IsCompleted.ShouldBeFalse("eval and dry-run calls share one queue, oldest first");

        evalLease.Dispose();
        (await dry.WaitAsync(Wait)).Dispose();
        (slots.InUse, slots.EvalInUse, slots.Waiting).ShouldBe((0, 0, 0));
    }

    [Test]
    public async Task Eval_calls_hold_at_most_the_eval_limit_and_the_other_slots_stay_free_for_live_and_dry_run_calls()
    {
        var slots = new ReviewReviewerSlots(total: 2, evalLimit: 1);
        var first = await slots.WaitAsync(ReviewReviewerSlotKind.Eval, default).WaitAsync(Wait);
        var second = slots.WaitAsync(ReviewReviewerSlotKind.Eval, default);
        second.IsCompleted.ShouldBeFalse("one eval call already holds the eval limit");
        (slots.InUse, slots.EvalInUse).ShouldBe((1, 1));

        // The dry run queued behind the held-back eval call still takes the free slot.
        var dry = await slots.WaitAsync(ReviewReviewerSlotKind.DryRun, default).WaitAsync(Wait);
        dry.Dispose();
        second.IsCompleted.ShouldBeFalse("a freed slot is not an eval slot while the eval limit is held");

        var live = await slots.WaitAsync(ReviewReviewerSlotKind.Live, default).WaitAsync(Wait);
        (slots.InUse, slots.EvalInUse).ShouldBe((2, 1));

        first.Dispose();
        var secondLease = await second.WaitAsync(Wait);
        (slots.InUse, slots.EvalInUse).ShouldBe((2, 1));
        secondLease.Dispose();
        live.Dispose();
        (slots.InUse, slots.EvalInUse, slots.Waiting).ShouldBe((0, 0, 0));
    }

    [Test]
    public async Task A_cancelled_wait_leaves_the_queue_and_the_next_caller_gets_the_slot()
    {
        var slots = new ReviewReviewerSlots(total: 1, evalLimit: 1);
        var held = await slots.WaitAsync(ReviewReviewerSlotKind.Live, default);
        using var cancel = new CancellationTokenSource();
        var cancelled = slots.WaitAsync(ReviewReviewerSlotKind.Live, cancel.Token);
        var next = slots.WaitAsync(ReviewReviewerSlotKind.Eval, default);

        await cancel.CancelAsync();
        await Should.ThrowAsync<TaskCanceledException>(() => cancelled);
        slots.Waiting.ShouldBe(1);

        held.Dispose();
        var lease = await next.WaitAsync(Wait);
        lease.Dispose();
        lease.Dispose();
        (slots.InUse, slots.EvalInUse).ShouldBe((0, 0), "a lease disposed twice gives its slot back once");
    }

    [Test]
    public async Task The_eval_limit_is_at_least_one_and_at_most_the_transport_limit()
    {
        (new ReviewReviewerSlots(total: 2, evalLimit: 5).EvalLimit).ShouldBe(2);
        (new ReviewReviewerSlots(total: 2, evalLimit: 0).EvalLimit).ShouldBe(1);
        (new ReviewReviewerSlots(total: 0, evalLimit: 1).Total).ShouldBe(1);
        new ReviewEvalBudgetSettings().MaxParallel.ShouldBe(1);
        new ReviewEvalBudgetSettings { MaxParallel = 0 }.Problems().ShouldContain(p => p.Contains("Review:Evals:MaxParallel"));
        new ReviewEvalBudgetSettings { MaxParallel = 3 }.Problems().ShouldBeEmpty();
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_run_is_an_eval_call_by_its_eval_id_a_dry_run_call_by_its_dry_run_flag_and_live_otherwise()
    {
        ReviewReviewerSlotKinds.Of(new ReviewRun { DryRun = true, EvalId = "eval-1" }).ShouldBe(ReviewReviewerSlotKind.Eval);
        ReviewReviewerSlotKinds.Of(new ReviewRun { DryRun = true }).ShouldBe(ReviewReviewerSlotKind.DryRun);
        ReviewReviewerSlotKinds.Of(new ReviewRun()).ShouldBe(ReviewReviewerSlotKind.Live);
        new ReviewAgentRequest(Guid.Empty, 1, 1, "g", "", "", [], "r", null, "h", 1).SlotKind.ShouldBe(ReviewReviewerSlotKind.Live);
        await Task.CompletedTask;
    }
}
