using System.Net;
using System.Text.Json;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #83 (CARD-2197): <c>GET /api/diagnostics/db-rate</c> says whether rates are available and why not. The
/// host's own sampler is removed so only the test sets the window's state.
/// </summary>
[NotInParallel]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerTestSession)]
[Category("Integration")]
public class DbRateEndpointTests(AntiphonWebAppFactory factory)
{
    [Test]
    public async Task Db_rate_reports_available_and_the_unavailable_reason()
    {
        await using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            foreach (var sampler in services.Where(d => d.ImplementationType == typeof(DbRateSampler)).ToList())
                services.Remove(sampler);
        }));
        using var client = host.CreateClient();
        var window = host.Services.GetRequiredService<DbRateWindow>();

        window.SetUnavailable(DbRateWindow.GapExtension);
        var off = await ReadAsync(client);
        off.GetProperty("available").GetBoolean().ShouldBeFalse();
        off.GetProperty("unavailableReason").GetString().ShouldBe("extension-missing");

        window.SetUnavailable(null);
        var on = await ReadAsync(client);
        on.GetProperty("available").GetBoolean().ShouldBeTrue();
        on.GetProperty("unavailableReason").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/diagnostics/db-rate?minutes=5");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }
}
