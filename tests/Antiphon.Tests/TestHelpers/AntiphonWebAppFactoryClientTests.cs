using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

[Category("Integration")]
public sealed class AntiphonWebAppFactoryClientTests
{
    /// <summary>WebApplicationFactory keeps its clients in a plain list. Tests that share a host create them in
    /// parallel, and a lost entry shows only when the host is disposed.</summary>
    [Test]
    public async Task Clients_created_in_parallel_leave_a_host_that_can_be_disposed()
    {
        await using var factory = new SingleHostFactory();
        // The first test can be seeding via Services while another opens a client on the same cold factory.
        Parallel.Invoke(
            () => _ = factory.Services,
            () => _ = factory.Server,
            () => factory.CreateClient().Dispose());
        Parallel.For(0, 20_000, _ => factory.CreateClient());
        await Should.NotThrowAsync(async () => await factory.DisposeAsync());
    }

    private sealed class SingleHostFactory : AntiphonWebAppFactory
    {
        private int _starts;

        protected override IHost CreateHost(IHostBuilder builder)
        {
            // Fail before starting a second host that would outlive the factory's database.
            Interlocked.Increment(ref _starts).ShouldBe(1);
            return base.CreateHost(builder);
        }
    }
}
