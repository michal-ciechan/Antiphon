using System.Net;
using System.Text.Json;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

[Category("Integration")]
[ClassDataSource<SpaFallbackTests.Factory>(Shared = SharedType.PerClass)]
public sealed class SpaFallbackTests(SpaFallbackTests.Factory factory)
{
    private const string IndexHtml = "<!doctype html><title>SPA fallback test</title>";
    private const string Asset = "console.log('static asset');";

    [Test]
    [Arguments("GET", "/api/no-such-route")]
    [Arguments("GET", "/api/review-evals/no-such-list")]
    [Arguments("GET", "/api/cards/not-a-route-xyz/unknown-segment")]
    [Arguments("POST", "/api/does-not-exist")]
    [Arguments("DELETE", "/api/does-not-exist")]
    [Arguments("GET", "/api")]
    [Arguments("GET", "/API/does-not-exist")]
    [Arguments("GET", "/api/does-not-exist.json")]
    [Arguments("GET", "/hubs/no-such-hub")]
    [Arguments("POST", "/hubs/no-such-hub/negotiate")]
    [Arguments("GET", "/metrics/no-such-metric")]
    [Arguments("GET", "/health/no-such-check")]
    public async Task Missing_server_routes_return_route_not_found_problem_details(
        string method, string path, CancellationToken cancellationToken)
    {
        // GitHub #180: a JSON 404 naming the method and path, with the agent pointer, never index.html with 200.
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await factory.Client.SendAsync(request, cancellationToken);

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, text);
        (response.Headers.CacheControl?.NoStore == true).ShouldBeTrue();
        (response.Content.Headers.ContentType?.MediaType).ShouldBe("application/problem+json");
        text.ShouldNotContain("<title>");
        using var body = JsonDocument.Parse(text);
        body.RootElement.GetProperty("status").GetInt32().ShouldBe(404);
        body.RootElement.GetProperty("title").GetString().ShouldBe("Not Found");
        body.RootElement.GetProperty("code").GetString().ShouldBe("route_not_found");
        body.RootElement.GetProperty("detail").GetString()!.ShouldStartWith($"No API route {method} {path}.");
        body.RootElement.GetProperty("detail").GetString()!.ShouldContain("GET /api/byoa");
        body.RootElement.GetProperty("agentGuide").GetString().ShouldBe("/api/byoa");
        body.RootElement.GetProperty("traceId").GetString().ShouldNotBeNullOrEmpty();
    }

    [Test]
    [Arguments("/")]
    [Arguments("/review/runs")]
    [Arguments("/reviews/evals")]
    [Arguments("/byoa/reviews")]
    [Arguments("/byoa/keys")]
    [Arguments("/apiary")]
    [Arguments("/hubsy")]
    [Arguments("/healthy")]
    public async Task Client_routes_serve_index(string path, CancellationToken cancellationToken)
    {
        using var response = await factory.Client.GetAsync(path, cancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (response.Headers.CacheControl?.NoStore == true).ShouldBeFalse();
        (response.Content.Headers.ContentType?.MediaType).ShouldBe("text/html");
        (await response.Content.ReadAsStringAsync(cancellationToken)).ShouldBe(IndexHtml);
    }

    [Test]
    public async Task Static_asset_is_served(CancellationToken cancellationToken)
    {
        var client = factory.Client;
        using var response = await client.GetAsync("/test-asset.js", cancellationToken);
        using var missing = await client.GetAsync("/missing-asset.js", cancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (response.Headers.CacheControl?.NoStore == true).ShouldBeFalse();
        (await response.Content.ReadAsStringAsync(cancellationToken)).ShouldBe(Asset);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (missing.Headers.CacheControl?.NoStore == true).ShouldBeFalse();
    }

    [Test]
    public async Task Mapped_endpoints_keep_their_responses(CancellationToken cancellationToken)
    {
        var client = factory.Client;
        using var health = await client.GetAsync("/health", cancellationToken);
        using var version = await client.GetAsync("/api/version", cancellationToken);
        using var wrongMethod = await client.PostAsync("/api/version", content: null, cancellationToken);
        using var invalidCard = await client.GetAsync("/api/cards/not-a-route-xyz", cancellationToken);
        using var guide = await client.GetAsync("/byoa/reviews.md", cancellationToken);
        using var negotiate = await client.PostAsync("/hubs/antiphon/negotiate?negotiateVersion=1", content: null, cancellationToken);
        using var metrics = await client.GetAsync("/metrics", cancellationToken);

        // GitHub #203: a Prometheus scrape, not a route_not_found on every scrape.
        metrics.StatusCode.ShouldBe(HttpStatusCode.OK, await metrics.Content.ReadAsStringAsync(cancellationToken));
        (metrics.Content.Headers.ContentType?.MediaType).ShouldBe("text/plain");
        health.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await health.Content.ReadAsStringAsync(cancellationToken)).ShouldBe("Healthy");
        version.StatusCode.ShouldBe(HttpStatusCode.OK);
        (version.Content.Headers.ContentType?.MediaType).ShouldBe("application/json");
        wrongMethod.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        invalidCard.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (invalidCard.Content.Headers.ContentType?.MediaType).ShouldBe("application/problem+json");
        // The BYOA guide stays a server route under the client's /byoa pages, and SignalR still negotiates.
        guide.StatusCode.ShouldBe(HttpStatusCode.OK);
        (guide.Content.Headers.ContentType?.MediaType).ShouldBe("text/markdown");
        negotiate.StatusCode.ShouldBe(HttpStatusCode.OK, await negotiate.Content.ReadAsStringAsync(cancellationToken));
        using var negotiated = JsonDocument.Parse(await negotiate.Content.ReadAsStringAsync(cancellationToken));
        negotiated.RootElement.TryGetProperty("connectionToken", out _).ShouldBeTrue();
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        private readonly Lazy<HttpClient> _client;

        public Factory() => _client = new Lazy<HttpClient>(CreateClient);

        public HttpClient Client => _client.Value;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            var webRoot = Path.Combine(Path.GetDirectoryName(OperatorTokenPath)!, "wwwroot");
            Directory.CreateDirectory(webRoot);
            File.WriteAllText(Path.Combine(webRoot, "index.html"), IndexHtml);
            File.WriteAllText(Path.Combine(webRoot, "test-asset.js"), Asset);
            builder.UseWebRoot(webRoot);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ChannelBridge:Enabled"] = "false" }));
        }

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            var messaging = new FakeAntiphonMessagingClient();
            services.RemoveAll<IAntiphonMessagingProducer>();
            services.RemoveAll<IAntiphonMessagingConsumer>();
            services.AddSingleton<IAntiphonMessagingProducer>(messaging);
            services.AddSingleton<IAntiphonMessagingConsumer>(messaging);
        }
    }
}
