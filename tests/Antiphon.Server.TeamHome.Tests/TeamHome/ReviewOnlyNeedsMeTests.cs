using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #252: on a review-only host (<c>ReviewOnly:Enabled</c>, no session runner) the Needs me reads a browser tab polls, and
/// Attention, never list the runner's sessions. The runner client of such a host goes to a placeholder address, so each list
/// retried for about 8 s and logged five warnings per request. The host here boots the real composition in review-only mode
/// over the factory's recording runner client. Not in parallel: both tests count the runner's list calls on the shared host.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ClassDataSource<ReviewOnlyNeedsMeTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewOnlyNeedsMeTests(ReviewOnlyNeedsMeTests.Factory factory)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    [Test]
    public async Task Needs_me_on_a_review_only_host_answers_from_review_data_and_never_lists_runner_sessions()
    {
        factory.Services.GetRequiredService<ServerHostMode>().ReviewOnly.ShouldBeTrue("ReviewOnly:Enabled reached the composition");
        using var admin = As(null);
        using var erin = As("th252.erin");
        var before = factory.SessionRunner.ListCalls;

        var count = (await admin.GetFromJsonAsync<NeedsMeCountDto>("/api/needs-me/count", Json))!;
        var page = (await admin.GetFromJsonAsync<NeedsMeDto>("/api/needs-me?lens=everyone", Json))!;
        page.IsOperator.ShouldBeTrue();
        page.Fleet.ShouldNotBeNull().ShouldBeEmpty();
        (await erin.GetAsync("/api/needs-me/count")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await erin.GetAsync("/api/needs-me?lens=team")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var attention = (await admin.GetFromJsonAsync<AttentionDto>("/api/attention", Json))!;
        attention.RunnerConsulted.ShouldBeFalse("a review-only host has no session runner to ask");

        factory.SessionRunner.ListCalls.ShouldBe(before, "no Needs me or Attention read lists the runner's sessions on a review-only host");
    }

    [Test]
    public async Task The_same_attention_read_on_a_full_host_uses_the_observation_without_listing()
    {
        using var scope = factory.Services.CreateScope();
        var reads = 0;
        var runner = new Application.AttentionServiceFixture.FakeRunnerClient
        {
            OnObserved = () => reads++,
            Listed = () => throw new InvalidOperationException("Attention must never list sessions"),
        };
        foreach (var mode in new[] { new ServerHostMode(true), ServerHostMode.Full })
        {
            var service = ActivatorUtilities.CreateInstance<AttentionService>(scope.ServiceProvider, mode, runner);
            var feed = await service.GetAsync(default, includeProgressProbe: false);
            feed.RunnerConsulted.ShouldBe(!mode.ReviewOnly);
            reads.ShouldBe(mode.ReviewOnly ? 0 : 1);
        }
    }

    private HttpClient As(string? login)
    {
        var client = factory.CreateClient();
        if (login is not null)
            client.DefaultRequestHeaders.Add("X-Review-Viewer", login);
        return client;
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting(ReviewOnlyComposition.ReviewOnlyKey, "true");
        }

        protected override void ApplyTestOverrides(IServiceCollection services) =>
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = null;
            });
    }
}
