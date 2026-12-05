using System.Reflection;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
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
    [Arguments("V-01")]
    [Arguments("V-02")]
    [Arguments("V-03")]
    [Arguments("V-04")]
    [Arguments("V-05")]
    [Arguments("V-06")]
    [Timeout(30_000)]
    public async Task Exercises_interleavings(string scenario, CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync(isolated: true);
        switch (scenario)
        {
            case "V-01":
                await EndedGenerationAsync(h, ct);
                break;
            case "V-02":
                await LiveExecutorAsync(h, ct);
                break;
            case "V-03":
                await PostEnterResultLostAsync(h, ct);
                break;
            case "V-04":
                await InterruptedWithDraftAsync(h, ct);
                break;
            case "V-05":
                await LegacyCanceledSlotAsync(h, ct);
                break;
            case "V-06":
                await TerminalClassificationAsync(h, ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    private static async Task EndedGenerationAsync(RemoteControlRecoveryHarness h, CancellationToken ct)
    {
        var armId = (await h.ReserveAsync(QueuedMessageOrigin.System, ct)).ShouldNotBeNull();
        h.Recovery.HoldDuringIo = () => throw new OperationCanceledException("arm stopped after submission commit");
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(() => h.ExecuteAsync(armId, ct));
        }
        finally
        {
            h.Recovery.HoldDuringIo = null;
        }

        var interrupted = await ReadRowAsync(h, armId, ct);
        AssertSubmitting(interrupted);
        await h.ReplaceGenerationAsync();
        h.Runner.Bind(h.SessionId, h.Adapter, h.Generation);

        await h.Recovery.CloseGenerationEndedAsync(h.SessionId, interrupted.MaintenanceAcceptedStartedAt!.Value, ct);
        var replacement = await h.ReserveAsync(QueuedMessageOrigin.System, ct);

        AssertUnconfirmed(await ReadRowAsync(h, armId, ct), interrupted);
        replacement.ShouldNotBe(armId);
        (await ReadRowAsync(h, replacement.ShouldNotBeNull(), ct)).MaintenanceAcceptedStartedAt.ShouldBe(h.Generation);
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Runner.RawInputs.ShouldBeEmpty();
    }

    private static async Task LiveExecutorAsync(RemoteControlRecoveryHarness h, CancellationToken ct)
    {
        var armId = (await h.ReserveAsync(QueuedMessageOrigin.System, ct)).ShouldNotBeNull();
        var promptId = await EnqueuePromptAsync(h, ct);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Recovery.HoldDuringIo = async () =>
        {
            committed.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        await h.ArmProbeAfterWriteAsync();
        h.Recovery.BeforePersist = point =>
        {
            // Even if the bridge loses its armed state immediately after observation, this ID
            // has already used its single submission authority.
            if (point == "arm-result")
                h.Probe.OnProbe = null;
            return Task.FromResult(false);
        };
        var owner = h.ExecuteAsync(armId, ct);
        Task<RemoteControlArmResult>? contender = null;
        SessionQueuedMessage submitting;
        try
        {
            await committed.Task.WaitAsync(ct);
            submitting = await ReadRowAsync(h, armId, ct);
            AssertSubmitting(submitting);
            contender = h.ExecuteAsync(armId, ct);
            try
            {
                await h.Queue.FlushSessionAsync(h.SessionId, ct, lockWait: TimeSpan.Zero);
            }
            catch (SessionQueueBusyException)
            {
                // A contender behind the queue gate may explicitly defer.
            }
            AssertSubmitting(await ReadRowAsync(h, armId, ct));
            (await ReadRowAsync(h, promptId, ct)).Status.ShouldBe(QueuedMessageStatus.Pending);
            h.Adapter.Inputs.ShouldBeEmpty();
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(owner, contender ?? Task.FromResult(RemoteControlArmResult.Requested));
            h.Recovery.HoldDuringIo = null;
            h.Recovery.BeforePersist = null;
        }

        (await owner).ShouldBe(RemoteControlArmResult.ArmedObserved);
        h.Adapter.Inputs.ShouldBe([ArmCommand, Enter], "V-02: only the live submit winner owns body and Enter");
        var terminal = await ReadRowAsync(h, armId, ct);
        terminal.MaintenanceResult.ShouldBe(RemoteControlArmResult.ArmedObserved);
        terminal.SubmissionStartedAt.ShouldBe(submitting.SubmissionStartedAt);
        terminal.MaintenanceSlotActive.ShouldBeFalse();
        await h.Queue.FlushSessionAsync(h.SessionId, ct);
        await AssertOrdinaryReceiptAsync(h, promptId, [ArmCommand, Enter], ct);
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

    private static async Task InterruptedWithDraftAsync(RemoteControlRecoveryHarness h, CancellationToken ct)
    {
        var armId = (await h.ReserveAsync(QueuedMessageOrigin.System, ct)).ShouldNotBeNull();
        var promptId = await EnqueuePromptAsync(h, ct);
        h.Adapter.ConditionalInputWritten = request =>
        {
            if (request.Input == ArmCommand)
                throw new OperationCanceledException("arm stopped after the body reached the composer");
        };
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(() => h.ExecuteAsync(armId, ct));
        }
        finally
        {
            h.Adapter.ConditionalInputWritten = null;
        }
        var interrupted = await ReadRowAsync(h, armId, ct);
        AssertSubmitting(interrupted);
        h.Adapter.ComposerText.ShouldBe(ArmCommand);

        await h.MarkWorkingAsync();
        await h.Queue.FlushSessionAsync(h.SessionId, ct);
        await AssertHeldAsync("V-04: a working recipient must receive zero recovery writes");
        await h.MarkIdleAsync();

        await h.Queue.FlushSessionAsync(h.SessionId, ct);
        await AssertHeldAsync("V-04: an unsubmitted draft must receive neither a new body nor Enter");

        // Model the operator clearing the draft and a new frame. A frame without its generation
        // is still insufficient even though the same box is now visibly empty.
        h.Adapter.PrimeComposer(string.Empty);
        h.Adapter.SnapshotSequence++;
        h.Runner.OmitSnapshotGeneration = true;
        await h.Queue.FlushSessionAsync(h.SessionId, ct);
        await AssertHeldAsync("V-04: a frame without generation cannot release the interrupted arm");

        h.Runner.OmitSnapshotGeneration = false;
        await h.Queue.FlushSessionAsync(h.SessionId, ct);
        AssertUnconfirmed(await ReadRowAsync(h, armId, ct), interrupted);
        await AssertOrdinaryReceiptAsync(h, promptId, [ArmCommand], ct);

        async Task AssertHeldAsync(string reason)
        {
            h.Adapter.Inputs.ShouldBe([ArmCommand], reason);
            AssertSubmitting(await ReadRowAsync(h, armId, ct));
            var prompt = await ReadRowAsync(h, promptId, ct);
            prompt.Status.ShouldBe(QueuedMessageStatus.Pending);
            prompt.DeliveryAttempts.ShouldBe(0);
        }
    }

    private static async Task LegacyCanceledSlotAsync(RemoteControlRecoveryHarness h, CancellationToken ct)
    {
        var armId = (await h.ReserveAsync(QueuedMessageOrigin.Supervision, ct)).ShouldNotBeNull();
        var oldGeneration = h.Generation;
        await h.Queue.FlushSessionAsync(h.SessionId, ct);
        var canceled = await ReadRowAsync(h, armId, ct);
        canceled.Status.ShouldBe(QueuedMessageStatus.Canceled);
        canceled.CanceledAt.ShouldNotBeNull();
        canceled.SubmissionStartedAt.ShouldBeNull();

        // Recreate the persisted pre-fix shape after capturing the live cancellation result.
        await using var db = h.CreateDb();
        await db.SessionQueuedMessages.Where(row => row.Id == armId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.MaintenanceSlotActive, true), ct);
        await h.ReplaceGenerationAsync();
        h.Runner.Bind(h.SessionId, h.Adapter, h.Generation);

        var gate = h.Queue.GetLock(h.SessionId);
        await gate.WaitAsync(ct);
        Task<Guid?> boot;
        Task<Guid?> health;
        try
        {
            boot = h.ReserveAsync(QueuedMessageOrigin.System, ct);
            health = h.ReserveAsync(QueuedMessageOrigin.Supervision, ct);
        }
        finally
        {
            gate.Release();
        }
        var reservations = await Task.WhenAll(boot, health);
        var rows = await db.SessionQueuedMessages.AsNoTracking()
            .Where(row => row.AgentSessionId == h.SessionId).ToListAsync(ct);
        var old = rows.Single(row => row.Id == armId);
        var active = rows.Where(row => row.MaintenanceSlotActive).ShouldHaveSingleItem();
        active.Id.ShouldBe(old.Id == active.Id ? Guid.Empty : active.Id,
            "V-05: boot and health must receive a fresh reservation, even with a legacy active slot");
        reservations.ShouldBe([active.Id, active.Id]);
        active.MaintenanceAcceptedStartedAt.ShouldBe(h.Generation);
        active.MaintenanceResult.ShouldBe(RemoteControlArmResult.Requested);
        old.MaintenanceAcceptedStartedAt.ShouldBe(oldGeneration);
        old.Status.ShouldBe(QueuedMessageStatus.Canceled);
        old.MaintenanceSlotActive.ShouldBeFalse();
        canceled.MaintenanceSlotActive.ShouldBeFalse("V-05: boot cleanup cancels and releases in one transition");
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    private static async Task TerminalClassificationAsync(RemoteControlRecoveryHarness h, CancellationToken ct)
    {
        var armId = (await h.ReserveAsync(QueuedMessageOrigin.System, ct)).ShouldNotBeNull();
        h.Adapter.ConditionalOutcomeOverride = Antiphon.SessionRunner.Contracts.ConditionalInputOutcomes.Unknown;
        (await h.ExecuteAsync(armId, ct)).ShouldBe(RemoteControlArmResult.ArmUnconfirmed);
        h.Adapter.ConditionalOutcomeOverride = null;

        // A terminal maintenance receipt has no ordinary verdict. Give it the timing metadata
        // that would make an ordinary interrupted attempt eligible for the Sent recovery query.
        await using var db = h.CreateDb();
        await db.SessionQueuedMessages.Where(row => row.Id == armId).ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.LastDeliveryStartedAt, h.Inner.Now)
            .SetProperty(row => row.LastDeliveryGeneration, h.Generation), ct);
        var promptId = await EnqueuePromptAsync(h, ct);
        await h.Queue.FlushSessionAsync(h.SessionId, ct);

        var terminal = await ReadRowAsync(h, armId, ct);
        terminal.MaintenanceResult.ShouldBe(RemoteControlArmResult.ArmUnconfirmed);
        terminal.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.Delivered);
        var describe = typeof(SessionMessageQueueService).GetMethod("Describe", BindingFlags.NonPublic | BindingFlags.Static)!;
        var unknownVerdict = (DeliveryVerdict)int.MaxValue;
        var delivered = (string)describe.Invoke(null, [DeliveryVerdict.Delivered])!;
        var unknown = (string)describe.Invoke(null, [unknownVerdict])!;
        delivered.ShouldBe("delivered");
        unknown.ShouldNotBeNullOrWhiteSpace();
        unknown.ShouldNotContain("delivered", Case.Insensitive,
            "V-06: an unrecognized delivery verdict needs neutral wording");
        SessionMessageQueueService.CompletedDelivery(unknownVerdict).ShouldBeFalse();
        await AssertOrdinaryReceiptAsync(h, promptId, [], ct);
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
        var baseline = row.LastDeliveryBaselineSequence ?? 0;
        var receipt = (await db.TranscriptEntries.AsNoTracking()
            .Where(entry => entry.AgentSessionId == h.SessionId && entry.Kind == TranscriptKinds.UserPrompt
                && (entry.Sequence > baseline || entry.Text == Prompt))
            .ToListAsync(ct)).ShouldHaveSingleItem();
        receipt.Text.ShouldBe(Prompt);
        receipt.Sequence.ShouldBeGreaterThan(baseline);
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
