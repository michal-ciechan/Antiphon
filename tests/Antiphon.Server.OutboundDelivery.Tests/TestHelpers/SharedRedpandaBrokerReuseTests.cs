using Shouldly;
using Testcontainers.Redpanda;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// A failed reuse probe must not dispose a broker another caller still holds.
/// </summary>
[Category("Unit")]
public sealed class SharedRedpandaBrokerReuseTests
{
    [Test]
    public async Task Failed_reuse_probe_keeps_a_broker_another_caller_holds()
    {
        var starts = 0;
        var disposed = new List<RedpandaContainer>();
        var broker = new SharedRedpandaBroker(
            () =>
            {
                starts++;
                return Task.FromResult(new RedpandaBuilder(SharedRedpandaBroker.Image).Build());
            },
            "reuse-probe",
            _ => Task.FromResult(false),
            (container, _) =>
            {
                disposed.Add(container);
                return Task.CompletedTask;
            });

        var first = await broker.GetAsync();
        var held = first.Container;
        var pending = broker.GetAsync();
        SharedRedpandaBroker.SharedBrokerLease? second = null;
        var firstReleased = false;
        try
        {
            var completed = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromMilliseconds(500)));
            if (pending.IsCompleted)
                second = await pending;
            disposed.ShouldBeEmpty();
            ReferenceEquals(completed, pending).ShouldBeFalse();
            starts.ShouldBe(1);

            await first.DisposeAsync();
            firstReleased = true;
            second = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            disposed.ShouldHaveSingleItem().ShouldBeSameAs(held);
            starts.ShouldBe(2);
            second.Container.ShouldNotBeSameAs(held);
        }
        finally
        {
            if (!firstReleased)
                await first.DisposeAsync();
            if (second is not null)
                await second.DisposeAsync();
        }
    }

    // The caller's lease ends while teardown is still using the broker. A failed probe must not replace
    // it until that teardown finishes, including when the teardown is canceled and then fails.
    [Test]
    public async Task Failed_reuse_probe_keeps_the_broker_until_teardown_finishes()
    {
        var starts = 0;
        var disposed = new List<RedpandaContainer>();
        var broker = new SharedRedpandaBroker(
            () =>
            {
                starts++;
                return Task.FromResult(new RedpandaBuilder(SharedRedpandaBroker.Image).Build());
            },
            "reuse-probe",
            _ => Task.FromResult(false),
            (container, _) =>
            {
                disposed.Add(container);
                return Task.CompletedTask;
            });

        var caller = await broker.GetAsync();
        var held = caller.Container;
        var stillUsing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var teardown = await broker.RetainForTeardownAsync(held, async ct =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                stillUsing.TrySetResult();
                await releaseBody.Task;
                throw new InvalidOperationException("teardown failed");
            }
        }, cancel.Token);

        Task<SharedRedpandaBroker.SharedBrokerLease>? pending = null;
        var callerReleased = false;
        try
        {
            await caller.DisposeAsync();
            callerReleased = true;
            pending = broker.GetAsync();
            var completed = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(2)));
            ReferenceEquals(completed, pending).ShouldBeFalse();
            disposed.ShouldBeEmpty();
            starts.ShouldBe(1);

            cancel.Cancel();
            await stillUsing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            pending.IsCompleted.ShouldBeFalse();
            disposed.ShouldBeEmpty();

            releaseBody.TrySetResult();
            var failed = await Should.ThrowAsync<InvalidOperationException>(() => teardown);
            failed.Message.ShouldBe("teardown failed");
            var replacement = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            disposed.ShouldHaveSingleItem().ShouldBeSameAs(held);
            starts.ShouldBe(2);
            replacement.Container.ShouldNotBeSameAs(held);
            await replacement.DisposeAsync();
            pending = null;
        }
        finally
        {
            releaseBody.TrySetResult();
            cancel.Cancel();
            if (!callerReleased)
                await caller.DisposeAsync();
            try
            {
                await teardown;
            }
            catch (InvalidOperationException)
            {
            }
            if (pending is not null)
            {
                var lease = await pending.WaitAsync(TimeSpan.FromSeconds(10));
                await lease.DisposeAsync();
            }
        }
    }

    // A world that brought its own broker must not claim the shared one. Its teardown can still be running
    // when the shared broker's last caller leaves, and a failed probe may replace the shared broker then.
    [Test]
    public async Task Failed_reuse_probe_replaces_a_broker_a_foreign_teardown_does_not_hold()
    {
        var starts = 0;
        var disposed = new List<RedpandaContainer>();
        var broker = new SharedRedpandaBroker(
            () =>
            {
                starts++;
                return Task.FromResult(new RedpandaBuilder(SharedRedpandaBroker.Image).Build());
            },
            "reuse-probe",
            _ => Task.FromResult(false),
            (container, _) =>
            {
                disposed.Add(container);
                return Task.CompletedTask;
            });

        var caller = await broker.GetAsync();
        var held = caller.Container;
        var foreign = new RedpandaBuilder(SharedRedpandaBroker.Image).Build();
        var releaseBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var teardown = await broker.RetainForTeardownWhenHeldAsync(foreign, _ => releaseBody.Task, CancellationToken.None);
        SharedRedpandaBroker.SharedBrokerLease? replacement = null;
        var callerReleased = false;
        try
        {
            await caller.DisposeAsync();
            callerReleased = true;
            replacement = await broker.GetAsync().WaitAsync(TimeSpan.FromSeconds(10));
            disposed.ShouldHaveSingleItem().ShouldBeSameAs(held);
            starts.ShouldBe(2);
            replacement.Container.ShouldNotBeSameAs(held);
            teardown.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            releaseBody.TrySetResult();
            await teardown;
            if (!callerReleased)
                await caller.DisposeAsync();
            if (replacement is not null)
                await replacement.DisposeAsync();
        }
    }
}
