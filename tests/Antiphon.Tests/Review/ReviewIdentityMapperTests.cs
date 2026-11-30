using System.Net;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #97: identity to code-host login, override, then resolver, then rule, then unchanged; cached.</summary>
[Category("Unit")]
public class ReviewIdentityMapperTests
{
    private sealed class Monitor(ReviewSettings value) : IOptionsMonitor<ReviewSettings>
    {
        public ReviewSettings CurrentValue => value;
        public ReviewSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ReviewSettings, string?> listener) => null;
    }

    private sealed class Resolver(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Calls { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri!.Query + " " + request.Headers.Authorization);
            return answer(request);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }

    private static ReviewSettings Settings(Action<ReviewIdentitySettings> configure)
    {
        var settings = new ReviewSettings();
        configure(settings.Identity);
        return settings;
    }

    [Test]
    public void An_override_wins_then_the_resolver_then_the_rule_then_the_identity()
    {
        var resolver = new Resolver(r => r.RequestUri!.Query.Contains("identity=jo.bloggs")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"login":"jbloggs-acme"}""") }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var settings = Settings(i =>
        {
            i.Overrides["first.last"] = new(StringComparer.OrdinalIgnoreCase) { ["github"] = "flast-gh" };
            i.ResolverUrl = "https://directory.example/logins";
            i.ResolverToken = "t0k";
            i.Rule = new ReviewIdentityRule { Lowercase = true, Replace = { ["."] = "-" } };
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, resolver);

        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-gh", "override"));
        mapper.Map("jo.bloggs").ShouldBe(new ReviewMappedLogin("jbloggs-acme", "resolver"));
        mapper.Map("Ann.Lee").ShouldBe(new ReviewMappedLogin("ann-lee", "rule"), "the resolver's 404 falls through to the rule");
        resolver.Calls.ShouldContain("?identity=jo.bloggs&host=github Bearer t0k");
        resolver.Calls.ShouldNotContain(c => c.Contains("first.last"), "an override needs no resolver call");

        new ReviewIdentityMapper(new Monitor(new ReviewSettings()), NullLogger<ReviewIdentityMapper>.Instance)
            .Map("first.last").ShouldBe(new ReviewMappedLogin("first.last", "identity"));
    }

    [Test]
    public void A_resolver_failure_falls_through_and_answers_are_cached_for_the_ttl()
    {
        var calls = 0;
        var resolver = new Resolver(_ =>
        {
            calls++;
            throw new HttpRequestException("connection refused");
        });
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var settings = Settings(i =>
        {
            i.ResolverUrl = "https://directory.example/logins";
            i.CacheMinutes = 10;
            i.Rule = new ReviewIdentityRule { Pattern = @"\.", Replacement = "", Suffix = "-acme" };
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, resolver, clock);

        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("firstlast-acme", "rule"));
        mapper.Map("first.last");
        calls.ShouldBe(1, "cached");
        clock.Advance(TimeSpan.FromMinutes(11));
        mapper.Map("first.last");
        calls.ShouldBe(2, "the cache expired");
    }

    [Test]
    public void The_viewer_carries_the_mapped_login_its_identity_and_its_source()
    {
        var settings = Settings(i => i.Rule = new ReviewIdentityRule { Replace = { ["."] = "-" } });
        settings.AllowViewerHeader = true;
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance);

        var viewer = ReviewViewer.Resolve(settings, "first.last", "fallback", mapper: mapper);

        viewer.Login.ShouldBe("first-last");
        viewer.Identity.ShouldBe("first.last");
        viewer.LoginSource.ShouldBe("rule");
        var dto = viewer.ToDto();
        (dto.Login, dto.Identity, dto.LoginSource).ShouldBe(("first-last", "first.last", "rule"));
    }
}
