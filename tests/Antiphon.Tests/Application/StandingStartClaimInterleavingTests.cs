using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel("RemoteControlRecovery")]
public sealed class StandingStartClaimInterleavingTests
{
    private const string ArmCommand = "/remote-control";
    private const string Prompt = "Recover the queued input.\nKeep this complete second line.";
    private const string Enter = "\r";
    private const string BracketedPrompt = "\u001b[200~" + Prompt + "\u001b[201~";

    [Before(Class)]
    public static Task WarmSharedStoreAsync() => TestDbFixture.Lifecycle.EnsureReadyAsync();

    [Test]
    [Arguments("V-03")]
    [Timeout(30_000)]
    public async Task Exercises_interleavings(string scenario, CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync(isolated: true);
        switch (scenario)
        {
            case "V-03":
                await PostEnterResultLostAsync(h, ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    private static async Task PostEnterResultLostAsync(RemoteControlRecoveryHarness h, CancellationToken ct)
    {
        var armId = (await h.ReserveAsync(QueuedMessageOrigin.System, ct)).ShouldNotBeNull();
        var promptId = await EnqueuePromptAsync(h, ct);

        await h.ArmProbeAfterWriteAsync();
        h.Recovery.BeforePersist = point => Task.FromResult(point == "arm-result");
        try
        {
            await h.ExecuteAsync(armId, ct);
        }
        finally
        {
            h.Recovery.BeforePersist = null;
            h.Probe.OnProbe = null;
        }

        var interrupted = await ReadRowAsync(h, armId, ct);
        AssertSubmitting(interrupted);
        h.Adapter.Inputs.ShouldBe([ArmCommand, Enter]);
        h.Adapter.SubmittedBodies.ShouldBe([ArmCommand]);
        h.Adapter.ComposerText.ShouldBeEmpty();
        (await ReadRowAsync(h, promptId, ct)).Status.ShouldBe(QueuedMessageStatus.Pending);

        await h.Queue.FlushSessionAsync(h.SessionId, ct);

        h.Adapter.Inputs.Count(input => input == ArmCommand).ShouldBe(1,
            "V-03: the flushed arm already wrote Enter before result persistence was lost");
        AssertUnconfirmed(await ReadRowAsync(h, armId, ct), interrupted);
        await AssertOrdinaryReceiptAsync(h, promptId, [ArmCommand, Enter], ct);
        (await h.ReserveAsync(QueuedMessageOrigin.Supervision, ct)).ShouldBeNull(
            "same-generation health recovery must not reserve a new ID for an uncertain arm");
    }

    private static async Task<Guid> EnqueuePromptAsync(RemoteControlRecoveryHarness h, CancellationToken ct)
    {
        h.Adapter.OnSubmitted = async submitted =>
        {
            // The arm is a local TUI command. Only an actual ordinary Enter creates a UserPrompt.
            if (submitted != ArmCommand)
                await h.Inner.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, submitted, timestamp: h.Inner.Now);
        };
        Guid? id = null;
        await h.Queue.EnqueueAsync(h.SessionId, Prompt, MessageSendMode.WhenIdle, ct,
            deliverIfIdle: false, onCreated: created => id = created);
        return id.ShouldNotBeNull();
    }

    private static async Task AssertOrdinaryReceiptAsync(RemoteControlRecoveryHarness h, Guid promptId,
        string[] priorWrites, CancellationToken ct)
    {
        h.Adapter.Inputs.ShouldBe([.. priorWrites, BracketedPrompt, Enter]);
        var row = await ReadRowAsync(h, promptId, ct);
        row.Body.ShouldBe(Prompt);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryAttempts.ShouldBe(1);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        await using var db = h.CreateDb();
        var receipt = (await db.TranscriptEntries.AsNoTracking()
            .Where(entry => entry.AgentSessionId == h.SessionId && entry.Kind == TranscriptKinds.UserPrompt)
            .ToListAsync(ct)).ShouldHaveSingleItem();
        receipt.Text.ShouldBe(Prompt);
        receipt.Sequence.ShouldBeGreaterThan(row.LastDeliveryBaselineSequence ?? 0);
        row.LastDeliveryGeneration.ShouldBe(h.Generation);
    }

    private static void AssertSubmitting(SessionQueuedMessage row)
    {
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.MaintenanceResult.ShouldBe(RemoteControlArmResult.SubmissionStarted);
        row.MaintenanceSlotActive.ShouldBeTrue();
        row.SubmissionStartedAt.ShouldNotBeNull();
    }

    private static void AssertUnconfirmed(SessionQueuedMessage row, SessionQueuedMessage interrupted)
    {
        row.MaintenanceResult.ShouldBe(RemoteControlArmResult.ArmUnconfirmed);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.MaintenanceSlotActive.ShouldBeFalse();
        row.SubmissionStartedAt.ShouldBe(interrupted.SubmissionStartedAt);
        row.MaintenanceAcceptedStartedAt.ShouldBe(interrupted.MaintenanceAcceptedStartedAt);
        row.DeliveryAttempts.ShouldBe(0);
    }

    private static async Task<SessionQueuedMessage> ReadRowAsync(RemoteControlRecoveryHarness h, Guid id,
        CancellationToken ct)
    {
        await using var db = h.CreateDb();
        return await db.SessionQueuedMessages.AsNoTracking()
            .SingleAsync(row => row.AgentSessionId == h.SessionId && row.Id == id, ct);
    }
}
