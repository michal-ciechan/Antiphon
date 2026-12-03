namespace Antiphon.Tests.TestHelpers;

[Category("Unit")]
public sealed class QueueTestClockGuardTests
{
    [Test]
    [Timeout(10_000)]
    public async Task Queue_clock_rejects_frozen_clock_before_attachment()
    {
        BridgeQueueHarness? harness = null;
        InvalidOperationException? error = null;
        try
        {
            harness = await BridgeQueueHarness.CreateAsync(AttachmentOptions with
            {
                TimeProvider = new FrozenClock()
            });
        }
        catch (InvalidOperationException exception)
        {
            error = exception;
        }
        finally
        {
            if (harness is not null)
                await BridgeQueueHarness.TempRootCleanup.FinishAsync(
                    harness.TempRoot, preserveDatabase: false, () => harness.DisposeAsync().AsTask());
        }

        await Assert.That(error?.Message ?? "BridgeQueueHarness accepted the frozen clock.")
            .Contains("BridgeQueueHarness cannot use FrozenClock");
    }

    private static BridgeQueueHarness.HarnessOptions AttachmentOptions => new()
    {
        AttachSessionId = Guid.NewGuid(),
        AttachAgentId = Guid.NewGuid(),
        ConnectionString = "Host=127.0.0.1;Port=1;Database=unused",
        PreserveDatabaseOnDispose = true,
        ClaudeDialogObservation = false,
        StartRuntimeActions = false
    };

    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}
