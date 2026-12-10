using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

/// <summary>
/// CARD-2188 point 5. A trusted-proxy header stamps the mapped login on
/// <see cref="ICurrentUser.UserName"/> and leaves <see cref="CurrentUserMiddleware.DefaultAdminId"/>.
/// The header grants no rights.
/// </summary>
[Category("Unit")]
public sealed class TrustedProxyCurrentUserTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Test]
    public async Task Header_rule_stamps_mapped_login_and_keeps_admin_id()
    {
        var settings = new ReviewSettings { AllowViewerHeader = true };
        settings.Identity.Rule = new ReviewIdentityRule { Replace = { ["."] = "-" } };
        await using var host = await StampHost.StartAsync(settings);

        var who = await host.GetAsync((ReviewViewer.HeaderName, "first.last"));

        who.UserName.ShouldBe("first-last");
        who.UserId.ShouldBe(CurrentUserMiddleware.DefaultAdminId);
    }

    [Test]
    public async Task Header_override_stamps_mapped_login_and_keeps_admin_id()
    {
        var settings = new ReviewSettings { AllowViewerHeader = true };
        settings.Identity.Overrides["first.last"] = new Dictionary<string, string> { ["github"] = "flast" };
        await using var host = await StampHost.StartAsync(settings);

        var who = await host.GetAsync((ReviewViewer.HeaderName, "first.last"));

        who.UserName.ShouldBe("flast");
        who.UserId.ShouldBe(CurrentUserMiddleware.DefaultAdminId);
    }

    [Test]
    public async Task Custom_viewer_header_name_stamps_mapped_login()
    {
        var settings = new ReviewSettings { AllowViewerHeader = true, ViewerHeaderName = "X-Proxy-User" };
        settings.Identity.Rule = new ReviewIdentityRule { Replace = { ["."] = "-" } };
        await using var host = await StampHost.StartAsync(settings);

        var who = await host.GetAsync(
            ("X-Proxy-User", "first.last"),
            (ReviewViewer.HeaderName, "someone.else"));

        who.UserName.ShouldBe("first-last");
    }

    [Test]
    public async Task Mapped_login_at_the_abandon_limit_is_stamped()
    {
        var settings = new ReviewSettings { AllowViewerHeader = true };
        await using var host = await StampHost.StartAsync(settings);

        var who = await host.GetAsync((ReviewViewer.HeaderName, new string('a', 183)));

        who.UserName.ShouldBe(new string('a', 183));
        who.UserId.ShouldBe(CurrentUserMiddleware.DefaultAdminId);
    }

    [Test]
    public async Task Header_disabled_keeps_seeded_admin()
    {
        var settings = new ReviewSettings { AllowViewerHeader = false };
        settings.Identity.Rule = new ReviewIdentityRule { Replace = { ["."] = "-" } };
        await using var host = await StampHost.StartAsync(settings);

        var who = await host.GetAsync((ReviewViewer.HeaderName, "first.last"));

        who.UserName.ShouldBe("admin");
        who.UserId.ShouldBe(CurrentUserMiddleware.DefaultAdminId);
    }

    [Test]
    public async Task GitHub_mode_keeps_seeded_admin()
    {
        var settings = new ReviewSettings { AllowViewerHeader = true };
        settings.Auth.Mode = ReviewAuthModes.GitHub;
        settings.Identity.Rule = new ReviewIdentityRule { Suffix = "-mapped" };
        await using var host = await StampHost.StartAsync(settings);

        var who = await host.GetAsync((ReviewViewer.HeaderName, "first.last"));

        who.UserName.ShouldBe("admin");
    }

    [Test]
    public async Task Missing_header_and_default_viewer_keep_seeded_admin()
    {
        var settings = new ReviewSettings { AllowViewerHeader = true, DefaultViewerLogin = "ops" };
        await using var host = await StampHost.StartAsync(settings);

        (await host.GetAsync()).UserName.ShouldBe("admin");
        (await host.GetAsync((ReviewViewer.HeaderName, "   "))).UserName.ShouldBe("admin");
        (await host.GetAsync()).UserName.ShouldBe("admin");
    }

    [Test]
    public async Task Mapped_login_past_the_abandon_limit_keeps_seeded_admin()
    {
        var settings = new ReviewSettings { AllowViewerHeader = true };
        await using var host = await StampHost.StartAsync(settings);

        var who = await host.GetAsync((ReviewViewer.HeaderName, new string('a', 184)));

        who.UserName.ShouldBe("admin");
    }

    private sealed class SettingsMonitor(ReviewSettings value) : IOptionsMonitor<ReviewSettings>
    {
        public ReviewSettings CurrentValue => value;
        public ReviewSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ReviewSettings, string?> listener) => null;
    }

    private sealed record Who(Guid UserId, string UserName);

    private sealed class StampHost(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public static async Task<StampHost> StartAsync(ReviewSettings settings)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            var monitor = new SettingsMonitor(settings);
            builder.Services.AddSingleton<IOptions<ReviewSettings>>(Options.Create(settings));
            builder.Services.AddSingleton<IOptionsMonitor<ReviewSettings>>(monitor);
            builder.Services.AddSingleton(new ReviewIdentityMapper(monitor, NullLogger<ReviewIdentityMapper>.Instance));
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddScoped<ICurrentUser>(sp =>
                sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Items["CurrentUser"] as ICurrentUser
                ?? throw new InvalidOperationException(
                    "ICurrentUser not available. Ensure CurrentUserMiddleware is registered in the pipeline."));
            var app = builder.Build();
            app.UseMiddleware<CurrentUserMiddleware>();
            app.MapGet("/who", (ICurrentUser who) => new Who(who.UserId, who.UserName));
            await app.StartAsync();
            return new StampHost(app, app.GetTestClient());
        }

        public async Task<Who> GetAsync(params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/who");
            foreach (var (name, value) in headers)
                request.Headers.TryAddWithoutValidation(name, value);
            using var response = await client.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            var who = await response.Content.ReadFromJsonAsync<Who>(Json);
            who.ShouldNotBeNull();
            return who;
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
