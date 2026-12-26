using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Antiphon.Tests.TestHelpers;

/// <summary>The web host of the card file tests, without the periodic card file publication.</summary>
public sealed class CardFileSyncEndpointWebAppFactory : AntiphonWebAppFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                // HTTP tests are the manual surface; do not let the 60 s tick race them.
                ["CardFileSync:IntervalSeconds"] = "0",
            }));
    }
}
