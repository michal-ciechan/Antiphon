using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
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

    // ---- CARD-2225 S2: the registered identity resolver on the trusted-proxy path ----

    private static ReviewSettings ExtensionSettings(Action<ReviewSettings>? configure = null)
    {
        var settings = new ReviewSettings { AllowViewerHeader = true };
        settings.Identity.ResolverExtension = "directory";
        settings.Identity.Rule = new ReviewIdentityRule { Replace = { ["."] = "-" } };
        configure?.Invoke(settings);
        return settings;
    }

    [Test]
    public async Task Admitted_header_reuses_one_mapping_for_the_request()
    {
        // V-5, R-14 (PC-28, PC-29): one lookup per request, shared by the audit actor and the scoped viewer, whatever a
        // second lookup would have answered; the audit summary is safe; the actor name bound still holds.
        var settings = ExtensionSettings(s => s.Identity.CacheMinutes = 0);
        var registry = new SequenceRegistry();
        var logger = new StructuredLogger();
        await using var host = await StampHost.StartAsync(settings, registry, logger);

        registry.Next = n => SequenceRegistry.Login($"flast-{n}");
        var first = await host.GetAsync((ReviewViewer.HeaderName, "first.last"));
        (first.UserName, first.ViewerLogin, first.ViewerIdentity, first.ViewerSource).ShouldBe(("flast-1", "flast-1", "first.last", "extension"));
        first.UserId.ShouldBe(CurrentUserMiddleware.DefaultAdminId);
        first.ViewerAllRepositories.ShouldBeTrue("the proxy header grants no repository scope change");
        registry.Calls.ShouldBe(1, "the viewer reuses the middleware's mapping");

        var second = await host.GetAsync((ReviewViewer.HeaderName, "first.last"));
        (second.UserName, second.ViewerLogin).ShouldBe(("flast-2", "flast-2"));
        registry.Calls.ShouldBe(2, "one lookup per request with no warm cache");

        // The actor name bound (183) holds for an extension answer; the viewer keeps its mapping.
        registry.Next = _ => SequenceRegistry.Login(new string('b', 184));
        var tooLong = await host.GetAsync((ReviewViewer.HeaderName, "long.name"));
        tooLong.UserName.ShouldBe(CurrentUserMiddleware.DefaultAdminUserName);
        tooLong.UserId.ShouldBe(CurrentUserMiddleware.DefaultAdminId);
        registry.Next = _ => SequenceRegistry.Login(new string('b', 183));
        (await host.GetAsync((ReviewViewer.HeaderName, "edge.name"))).UserName.ShouldBe(new string('b', 183));
        tooLong.ViewerLogin.ShouldBe(new string('b', 184));
        registry.Calls.ShouldBe(4);

        // A miss and a failure fall back consistently for both.
        registry.Next = _ => new ReviewExtensionResult("ok", JsonSerializer.SerializeToElement<object?>(null));
        var miss = await host.GetAsync((ReviewViewer.HeaderName, "jo.bloggs"));
        (miss.UserName, miss.ViewerLogin, miss.ViewerSource).ShouldBe(("jo-bloggs", "jo-bloggs", "rule"));
        registry.Next = _ => new ReviewExtensionResult("http-error");
        var failed = await host.GetAsync((ReviewViewer.HeaderName, "ann.lee"));
        (failed.UserName, failed.ViewerLogin, failed.ViewerSource).ShouldBe(("ann-lee", "ann-lee", "rule"));
        registry.Calls.ShouldBe(6);

        // The audit summary: name, hash, latency, status and cache; never the identity, the answer or the error text.
        var audits = logger.Entries.Where(entry => entry.State.ContainsKey("ArgumentsHash")).ToList();
        audits.Count.ShouldBe(6);
        audits.ShouldAllBe(entry => (string)entry.State["Extension"]! == "directory");
        audits.Select(entry => (string)entry.State["Status"]!).ShouldBe(["ok", "ok", "ok", "ok", "ok", "http-error"]);
        audits.ShouldAllBe(entry => ((string)entry.State["ArgumentsHash"]!).Length == 64);
        audits.ShouldAllBe(entry => entry.State.ContainsKey("LatencyMs") && entry.State.ContainsKey("CacheHit"));
        logger.Entries.ShouldAllBe(entry => !entry.Text.Contains("first.last") && !entry.Text.Contains("jo.bloggs")
            && !entry.Text.Contains("ann.lee") && !entry.Text.Contains("flast-1") && !entry.Text.Contains("HttpRequestException"));
    }

    [Test]
    public async Task Only_an_admitted_proxy_identity_uses_the_extension()
    {
        // R-15 (PC-27, PC-51): default and fallback names, GitHub sign-in, BYOA and system actors never start the extension;
        // a BYOA key wins the viewer over a separately admitted proxy header without a second lookup.
        var registry = new SequenceRegistry { Next = _ => SequenceRegistry.Login("from-extension") };
        var settings = ExtensionSettings(s => s.DefaultViewerLogin = "ops.lead");
        await using var host = await StampHost.StartAsync(settings, registry);

        var none = await host.GetAsync();
        (none.UserName, none.ViewerLogin, none.ViewerSource).ShouldBe(("admin", "ops-lead", "rule"),
            "the default viewer uses the existing resolution");
        var blank = await host.GetAsync((ReviewViewer.HeaderName, "   "));
        (blank.UserName, blank.ViewerLogin).ShouldBe(("admin", "ops-lead"));
        var system = await host.GetSystemAsync("review-poller");
        (system.Login, system.Source).ShouldBe(("review-poller", "system"));
        registry.Calls.ShouldBe(0, "no admitted proxy identity, no extension call");

        // BYOA plus an admitted header: the middleware's one lookup stamps the pre-auth actor, the key wins the viewer.
        var mixed = await host.GetAsync((ReviewViewer.HeaderName, "first.last"), (StampHost.PrincipalHeader, "byoa:bot-owner"));
        mixed.UserName.ShouldBe("from-extension");
        (mixed.ViewerLogin, mixed.ViewerSource, mixed.ViewerIdentity).ShouldBe(("bot-owner", ByoaAuth.LoginSource, "bot-owner.identity"));
        mixed.ViewerAllRepositories.ShouldBeFalse();
        mixed.ViewerRepositories.ShouldBe(["repo-byoa"]);
        registry.Calls.ShouldBe(1, "the BYOA viewer starts no second lookup");

        var disabled = ExtensionSettings(s => s.AllowViewerHeader = false);
        await using (var off = await StampHost.StartAsync(disabled, registry))
        {
            var who = await off.GetAsync((ReviewViewer.HeaderName, "first.last"));
            (who.UserName, who.ViewerLogin, who.ViewerSource).ShouldBe(("admin", "admin", "rule"));
        }

        var github = ExtensionSettings(s => s.Auth.Mode = ReviewAuthModes.GitHub);
        await using (var signIn = await StampHost.StartAsync(github, registry))
        {
            var who = await signIn.GetAsync((ReviewViewer.HeaderName, "first.last"), (StampHost.PrincipalHeader, "github:octo-cat"));
            (who.UserName, who.ViewerLogin, who.ViewerSource).ShouldBe(("admin", "octo-cat", "code-host sign-in"));
            who.ViewerRepositories.ShouldBe(["repo-signin"]);
        }

        registry.Calls.ShouldBe(1, "disabled headers and GitHub sign-in start no lookup");
    }

    /// <summary>A recording identity registry whose answers can differ on every call.</summary>
    private sealed class SequenceRegistry : IReviewExtensionRegistry
    {
        private int _calls;

        public Func<int, ReviewExtensionResult> Next { get; set; } = _ => new ReviewExtensionResult("not-enabled");

        public int Calls => Volatile.Read(ref _calls);

        public string? ResolveKind(string name) => "http";

        public Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("identity mapping must never use a repository invocation");

        public string? IdentityAuthority(string name) => name == "directory" ? "grant" : null;

        public Task<ReviewExtensionResult> InvokeIdentityAsync(string name, IReadOnlyDictionary<string, JsonElement> arguments,
            CancellationToken ct) => Task.FromResult(Next(Interlocked.Increment(ref _calls)));

        public static ReviewExtensionResult Login(string login) => new("ok", JsonSerializer.SerializeToElement(new { login }));
    }

    private sealed record LogEntry(string Text, IReadOnlyDictionary<string, object?> State);

    private sealed class StructuredLogger : ILogger<ReviewIdentityMapper>
    {
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_entries)
                    return _entries.ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state as IEnumerable<KeyValuePair<string, object?>> ?? [];
            lock (_entries)
                _entries.Add(new LogEntry(formatter(state, exception) + " " + exception,
                    values.ToDictionary(pair => pair.Key, pair => pair.Value)));
        }
    }

    private sealed class SettingsMonitor(ReviewSettings value) : IOptionsMonitor<ReviewSettings>
    {
        public ReviewSettings CurrentValue => value;
        public ReviewSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ReviewSettings, string?> listener) => null;
    }

    private sealed record Who(Guid UserId, string UserName, string ViewerLogin = "", string ViewerIdentity = "",
        string ViewerSource = "", bool ViewerAllRepositories = true, string[]? ViewerRepositories = null);

    private sealed record SystemWho(string Login, string Source);

    private sealed class StampHost(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        /// <summary>A test-only principal (<c>byoa:&lt;login&gt;</c> or <c>github:&lt;login&gt;</c>), standing in for authentication.</summary>
        public const string PrincipalHeader = "X-Test-Principal";

        public static async Task<StampHost> StartAsync(ReviewSettings settings, IReviewExtensionRegistry? registry = null,
            ILogger<ReviewIdentityMapper>? mapperLogger = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            var monitor = new SettingsMonitor(settings);
            builder.Services.AddSingleton<IOptions<ReviewSettings>>(Options.Create(settings));
            builder.Services.AddSingleton<IOptionsMonitor<ReviewSettings>>(monitor);
            builder.Services.AddSingleton(new ReviewIdentityMapper(monitor, mapperLogger ?? NullLogger<ReviewIdentityMapper>.Instance,
                extensions: registry));
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddScoped<ReviewSystemViewer>();
            // The production factory path (CARD-2225 S2 V-5).
            builder.Services.AddScoped(sp => AntiphonComposition.RequestViewer(sp));
            builder.Services.AddScoped<ICurrentUser>(sp =>
                sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Items["CurrentUser"] as ICurrentUser
                ?? throw new InvalidOperationException(
                    "ICurrentUser not available. Ensure CurrentUserMiddleware is registered in the pipeline."));
            var app = builder.Build();
            app.UseMiddleware<CurrentUserMiddleware>();
            // Authentication runs after CurrentUserMiddleware in Program.cs; this stands in for it.
            app.Use(async (context, next) =>
            {
                if (context.Request.Headers[PrincipalHeader].ToString() is { Length: > 0 } principal)
                {
                    var (kind, login) = (principal.Split(':')[0], principal.Split(':')[1]);
                    context.User = kind == "byoa"
                        ? new ClaimsPrincipal(new ClaimsIdentity(
                            [
                                new Claim(ClaimTypes.Name, login),
                                new Claim(ByoaAuth.IdentityClaim, login + ".identity"),
                                new Claim(ByoaAuth.KeyIdClaim, Guid.NewGuid().ToString()),
                                new Claim(ReviewViewer.RepoClaim, "repo-byoa"),
                            ], ByoaAuth.Scheme))
                        : new ClaimsPrincipal(new ClaimsIdentity(
                            [
                                new Claim(ClaimTypes.Name, login),
                                new Claim(ReviewViewer.RepoClaim, "repo-signin"),
                            ], ReviewViewer.AuthScheme));
                }
                await next(context);
            });
            app.MapGet("/who", (ICurrentUser who, ReviewViewer viewer) => new Who(who.UserId, who.UserName, viewer.Login,
                viewer.Identity, viewer.LoginSource, viewer.RepositoryKeys is null, viewer.RepositoryKeys?.Order(StringComparer.Ordinal).ToArray()));
            app.MapGet("/system", async (IServiceScopeFactory scopes, string actor) =>
            {
                await using var scope = ReviewSystemViewer.CreateScope(scopes, actor);
                var viewer = scope.ServiceProvider.GetRequiredService<ReviewViewer>();
                return new SystemWho(viewer.Login, viewer.LoginSource);
            });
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

        public async Task<SystemWho> GetSystemAsync(string actor)
        {
            using var response = await client.GetAsync($"/system?actor={Uri.EscapeDataString(actor)}");
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            var who = await response.Content.ReadFromJsonAsync<SystemWho>(Json);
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
