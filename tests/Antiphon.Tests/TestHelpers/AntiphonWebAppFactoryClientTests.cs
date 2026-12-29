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
        await using var factory = new AntiphonWebAppFactory();
        _ = factory.Services;
        Parallel.For(0, 20_000, _ => factory.CreateClient());
        await Should.NotThrowAsync(async () => await factory.DisposeAsync());
    }
}
