using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2488. Every guarded Claude write reads a runner snapshot first. When that read fails
/// (a limiter refusal, a timeout, a slow runner) the observation is null. A null observation is
/// not a dialog: delivery must defer and retry, never record ModalBlocked, never describe the
/// failure as "delivered" and never kill an always-on session. A real dialog seen at write time
/// is still ModalBlocked, and still no kill (<see cref="DeliveryVerdict.ModalBlocked"/>).
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class DialogSnapshotReadFailureDeliveryTests
{
    private const string Modal = "Which option?\n❯ 1. First\n2. Second\nEnter to select · Esc to cancel";

    [Test]
    [Timeout(180_000)]
    public async Task C2488_Failed_read_at_the_delivery_precheck_defers_and_redelivers_without_a_kill(CancellationToken ct)
    {
        await using var h = await HarnessAsync();
        const string body = "precheck read failure body";
        var faults = 0;
        var armed = true;
        h.Adapter.DialogReadFault = () =>
        {
            // The pre-check read: the flush gate already passed, so the row is stamped Sent, and no
            // byte has been written yet.
            if (!armed || h.Adapter.ConditionalInputs.Count != 0 || !InWithholdRead() || !RowIsSent(h))
                return null;
            faults++;
            return new HttpRequestException("The read attempt limit was reached");
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, ct);

        faults.ShouldBeGreaterThan(0, "the pre-check read must have failed");
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        await AssertNoKillAsync(h);
        var row = await RowAsync(h, ct);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(0, "a failed read is refunded, not charged");
        row.DeliveryVerdict.ShouldBeNull();

        armed = false;
        await h.Queue.OnTurnEndAsync(h.SessionId, ct);

        h.Adapter.SubmittedBodies.ShouldBe([body], "the deferred row is retried and delivered once");
        await AssertNoKillAsync(h);
    }

    [Test]
    [Timeout(180_000)]
    public async Task C2488_Failed_read_before_the_body_write_defers_without_a_kill(CancellationToken ct)
    {
        await using var h = await HarnessAsync();
        const string body = "body write read failure body";
        var faults = 0;
        var armed = true;
        h.Adapter.DialogReadFault = () =>
        {
            // The guarded body write's own read, after the pre-check read succeeded.
            if (!armed || h.Adapter.ConditionalInputs.Count != 0 || !InGuardedWriteRead())
                return null;
            faults++;
            return new TimeoutException("runner snapshot read timed out");
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, ct);

        faults.ShouldBe(1, "exactly the body write's guard read failed");
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        await AssertNoKillAsync(h);
        var row = await RowAsync(h, ct);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(0, "no body byte left: the attempt is refunded");
        row.DeliveryVerdict.ShouldBeNull();

        armed = false;
        await h.Queue.OnTurnEndAsync(h.SessionId, ct);

        h.Adapter.SubmittedBodies.ShouldBe([body]);
        await AssertNoKillAsync(h);
    }

    [Test]
    [Timeout(180_000)]
    public async Task C2488_Failed_read_before_the_first_enter_keeps_custody_without_a_kill(CancellationToken ct)
    {
        await using var h = await HarnessAsync();
        const string body = "enter read failure body";
        var faults = 0;
        h.Adapter.DialogReadFault = () =>
        {
            // Every read after the body was written, starting with the first Enter's guard read.
            if (h.Adapter.ConditionalInputs.Count == 0)
                return null;
            faults++;
            return new HttpRequestException("The read attempt limit was reached");
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, ct);

        faults.ShouldBeGreaterThan(0);
        h.Adapter.ConditionalInputs.ShouldBe([body], "the body was typed once and the Enter never went out");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        await AssertNoKillAsync(h);
        var row = await RowAsync(h, ct);
        row.Status.ShouldBe(QueuedMessageStatus.Sent, "the typed body keeps custody for Enter-only recovery");
        row.DeliveryVerdict.ShouldBeNull();
        row.DeliveryAttempts.ShouldBe(1);
        row.LastDeliveryStartedAt.ShouldNotBeNull();
    }

    [Test]
    [Timeout(180_000)]
    public async Task C2488_Dialog_seen_at_write_time_is_withheld_and_never_kills(CancellationToken ct)
    {
        await using var h = await HarnessAsync();
        const string body = "dialog at write time body";
        var shown = false;
        h.Adapter.DialogReadFault = () =>
        {
            // A real dialog appears between the pre-check and the guarded body write.
            if (!shown && h.Adapter.ConditionalInputs.Count == 0 && InGuardedWriteRead())
            {
                shown = true;
                h.Adapter.RenderedScreenOverride = Modal;
            }
            return null;
        };

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, ct);

        shown.ShouldBeTrue();
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        await AssertNoKillAsync(h, verificationIncidentAllowed: true);
    }

    private static async Task<BridgeQueueHarness> HarnessAsync()
    {
        var h = await BridgeQueueHarness.CreateAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = true,
            ClockSpeed = 5,
            ClaudeDialogObservation = true,
        });
        // A bound, idle transcript: the session is observable and past its first turn, so a
        // delivery failure would take the always-on kill path.
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }

    // The fault hook runs synchronously inside the read, so the frame that issued it is on the stack.
    private static bool InWithholdRead() =>
        Environment.StackTrace.Contains("ReadDialogWithholdAsync", StringComparison.Ordinal);

    private static bool InGuardedWriteRead()
    {
        var stack = Environment.StackTrace;
        return stack.Contains("AgentSessionRuntime", StringComparison.Ordinal)
            && stack.Contains("SendInputAsync", StringComparison.Ordinal)
            && !stack.Contains("ReadDialogWithholdAsync", StringComparison.Ordinal);
    }

    private static bool RowIsSent(BridgeQueueHarness h)
    {
        using var db = h.CreateObserverContext();
        return db.SessionQueuedMessages.AsNoTracking()
            .Any(m => m.AgentSessionId == h.SessionId && m.Status == QueuedMessageStatus.Sent);
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h, CancellationToken ct)
    {
        await using var db = h.CreateObserverContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId, ct);
    }

    private static async Task AssertNoKillAsync(BridgeQueueHarness h, bool verificationIncidentAllowed = false)
    {
        h.Adapter.Killed.ShouldBeFalse("a failed snapshot read or a withheld write is no evidence of a wedged terminal");
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        await using var db = h.CreateObserverContext();
        var incidents = await db.AgentIncidents.AsNoTracking()
            .Where(i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed)
            .Select(i => i.Message)
            .ToListAsync();
        foreach (var message in incidents)
        {
            message.ShouldNotContain("Restarting the session");
            message.ShouldNotContain("verified: delivered", Case.Sensitive, "a withheld write never reads as delivered");
        }
        if (!verificationIncidentAllowed)
            incidents.ShouldBeEmpty();
    }
}
