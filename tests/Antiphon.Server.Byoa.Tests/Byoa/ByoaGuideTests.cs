using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Byoa;

/// <summary>
/// GitHub #113: the BYOA guides. They are served as Markdown at <c>/byoa/{area}.md</c> and <c>/api/byoa/guides/{area}</c>
/// with <c>{{BASE_URL}}</c> filled and no key in them; every route a guide names is a registered route, and every scope a
/// guide declares is a real scope, so the guides cannot drift from the API.
/// </summary>
[NotInParallel]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
[Category("Integration")]
public sealed class ByoaGuideTests(AntiphonWebAppFactory factory)
{
    private static readonly Regex RouteMention = new(
        @"\b(GET|POST|PUT|PATCH|DELETE)\s+(?:\{\{BASE_URL\}\})?(/api/[^\s`?,|)]+)", RegexOptions.CultureInvariant);

    private static readonly Regex Parameter = new(@"\{[^}]*\}", RegexOptions.CultureInvariant);

    [Test]
    [Arguments("reviews")]
    [Arguments("cards-and-agents")]
    [Arguments("experiments")]
    [Arguments("schedules")]
    [Arguments("index")]
    public async Task Each_guide_is_served_as_markdown_with_the_base_url_filled_and_no_key(string area)
    {
        using var client = factory.CreateClient();
        var response = await client.GetAsync($"/byoa/{area}.md");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/markdown");
        var text = await response.Content.ReadAsStringAsync();
        text.ShouldNotContain("{{BASE_URL}}");
        text.ShouldContain(ByoaAuth.HeaderName);
        text.ShouldContain(ByoaKeyFormat.EnvironmentVariable);
        text.ShouldContain("Do not approve");
        Regex.IsMatch(text, "byoa_[A-Za-z0-9_-]{43}").ShouldBeFalse();

        var api = await client.GetAsync($"/api/byoa/guides/{area}?baseUrl=https://antiphon.example");
        api.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await api.Content.ReadAsStringAsync()).ShouldContain("https://antiphon.example/");
    }

    [Test]
    public async Task An_unknown_guide_is_404_and_the_index_lists_every_area()
    {
        using var client = factory.CreateClient();
        (await client.GetAsync("/byoa/secrets.md")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var index = await (await client.GetAsync("/api/byoa")).Content.ReadFromJsonAsync<JsonElement>();
        index.GetProperty("keyHeader").GetString().ShouldBe(ByoaAuth.HeaderName);
        var areas = index.GetProperty("guides").EnumerateArray().Select(g => g.GetProperty("area").GetString()!).ToList();
        areas.ShouldBe(ByoaGuides.All.Select(g => g.Area).ToList());
        index.GetProperty("guides").EnumerateArray()
            .ShouldAllBe(g => g.GetProperty("markdownUrl").GetString()!.EndsWith(".md"));
    }

    [Test]
    public void Every_route_a_guide_names_is_registered_and_every_declared_scope_is_real()
    {
        var registered = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? []).Select(m => $"{m} {Shape(e.RoutePattern)}"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missing = new List<string>();
        foreach (var guide in ByoaGuides.All)
        {
            guide.Scopes.ShouldAllBe(s => ByoaScopes.IsKnown(s), guide.Area);
            var text = guide.Body + "\n" + ByoaGuides.Common;
            foreach (Match match in RouteMention.Matches(text))
            {
                var route = $"{match.Groups[1].Value} {Normalize(match.Groups[2].Value)}";
                if (!registered.Contains(route))
                    missing.Add($"{guide.Area}: {route}");
            }
        }

        missing.ShouldBeEmpty();
    }

    [Test]
    public void Every_route_the_scope_table_names_is_registered()
    {
        var registered = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(e => Shape(e.RoutePattern))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A wildcard row needs some registered route under its prefix; an exact row needs that route.
        var stale = ByoaRouteScopes.Rules
            .Where(r => !r.Denied && r.Pattern.StartsWith("/api/", StringComparison.Ordinal))
            .Where(r => r.Pattern.EndsWith("/**", StringComparison.Ordinal)
                ? !registered.Any(p => p.StartsWith(Normalize(r.Pattern[..^3]), StringComparison.OrdinalIgnoreCase))
                : !registered.Contains(Normalize(r.Pattern)))
            .Select(r => $"{r.Method} {r.Pattern}")
            .ToList();
        stale.ShouldBeEmpty();
    }

    private static string Normalize(string path) => Parameter.Replace(path.TrimEnd('/'), "{}");

    private static string Shape(RoutePattern pattern) =>
        "/" + string.Join("/", pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart => "{}",
            _ => string.Empty,
        }))));
}
