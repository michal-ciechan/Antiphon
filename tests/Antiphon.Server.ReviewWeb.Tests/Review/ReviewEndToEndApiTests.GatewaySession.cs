using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #223: <c>GET /api/review-auth/status</c> reports the resolved <c>Byoa:Gateway:Mode</c>.
    /// An explicit <c>header-identity</c> wins; <c>auto</c> is header-identity only when this request carries the viewer header.
    /// </summary>
    [Test]
    public async Task Review_auth_status_names_the_gateway_mode()
    {
        var gateway = factory.Services.GetRequiredService<IOptions<ByoaSettings>>().Value.Gateway;
        var previous = gateway.Mode;
        try
        {
            gateway.Mode = "header-identity";
            using var named = factory.CreateClient();
            var explicitMode = await named.GetFromJsonAsync<JsonElement>("/api/review-auth/status");
            explicitMode.GetProperty("mode").GetString().ShouldBe("None");
            explicitMode.GetProperty("gatewayMode").GetString().ShouldBe("header-identity");

            gateway.Mode = "auto";
            using var detected = factory.CreateClient();
            detected.DefaultRequestHeaders.Add(ReviewViewer.HeaderName, "ada");
            var withHeader = await detected.GetFromJsonAsync<JsonElement>("/api/review-auth/status");
            withHeader.GetProperty("gatewayMode").GetString().ShouldBe("header-identity");

            using var plain = factory.CreateClient();
            var without = await plain.GetFromJsonAsync<JsonElement>("/api/review-auth/status");
            without.GetProperty("gatewayMode").GetString().ShouldBe("direct");
        }
        finally
        {
            gateway.Mode = previous;
        }
    }
}
