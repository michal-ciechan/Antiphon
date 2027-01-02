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
}
