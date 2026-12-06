using System.Net;
using System.Text.Json;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Hosting;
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
    [Arguments("GET", "/api/does-not-exist")]
    [Arguments("GET", "/api/cards/not-a-route-xyz")]
    [Arguments("POST", "/api/does-not-exist")]
    [Arguments("GET", "/api")]
    [Arguments("GET", "/API/does-not-exist")]
    [Arguments("GET", "/api/does-not-exist.json")]
    public async Task Missing_api_requests_return_problem_details(
        string method, string path, CancellationToken cancellationToken)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await client.SendAsync(request, cancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        body.RootElement.GetProperty("status").GetInt32().ShouldBe(404);
        body.RootElement.GetProperty("title").GetString().ShouldBe("Not Found");
        body.RootElement.GetProperty("code").GetString().ShouldBe("not_found");
    }

    [Test]
    [Arguments("/")]
    [Arguments("/review/runs")]
    [Arguments("/apiary")]
    public async Task Client_routes_serve_index(string path, CancellationToken cancellationToken)
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(path, cancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("text/html");
        (await response.Content.ReadAsStringAsync(cancellationToken)).ShouldBe(IndexHtml);
    }

    [Test]
    public async Task Static_asset_is_served(CancellationToken cancellationToken)
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/test-asset.js", cancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(cancellationToken)).ShouldBe(Asset);
    }

    [Test]
    public async Task Mapped_endpoints_keep_their_responses(CancellationToken cancellationToken)
    {
        using var client = factory.CreateClient();
        using var health = await client.GetAsync("/health", cancellationToken);
        using var version = await client.GetAsync("/api/version", cancellationToken);
        using var wrongMethod = await client.PostAsync("/api/version", content: null, cancellationToken);

        health.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await health.Content.ReadAsStringAsync(cancellationToken)).ShouldBe("Healthy");
        version.StatusCode.ShouldBe(HttpStatusCode.OK);
        version.Content.Headers.ContentType?.MediaType.ShouldBe("application/json");
        wrongMethod.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            var webRoot = Path.Combine(Path.GetDirectoryName(OperatorTokenPath)!, "wwwroot");
            Directory.CreateDirectory(webRoot);
            File.WriteAllText(Path.Combine(webRoot, "index.html"), IndexHtml);
            File.WriteAllText(Path.Combine(webRoot, "test-asset.js"), Asset);
            builder.UseWebRoot(webRoot);
        }
    }
}
