using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2188 S3: generic OIDC sign-in (<c>Review:Auth:Mode</c> Oidc) against the real host and Postgres. The identity
/// provider is the only fake (<see cref="OidcTestProvider"/>, behind the real <see cref="OidcSignInClient"/> and its JWT
/// validation), plus the resolver the login route asks. The real attempt protector, consumed-attempt store, cookie
/// handler, gate and viewer run unchanged.
/// </summary>
[Category("Integration")]
[NotInParallel("ReviewEndToEnd")]
[ClassDataSource<ReviewOidcSignInApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewOidcSignInApiTests(ReviewOidcSignInApiTests.Factory factory)
{
    private const string SessionCookie = "antiphon.review.session";
    private const string StateCookie = ReviewAuthEndpoints.OidcStateCookieName;
    private const string Secret = "test-client-secret";

    [Before(Test)]
    public Task ResetAsync() => factory.ResetAsync();

    [Test]
    public async Task Oidc_round_trip_signs_in_the_bound_login()
    {
        using var browser = NewBrowser();

        var login = await browser.SendAsync(HttpMethod.Get, "/api/review-auth/login?returnUrl=%2Freview");

        login.StatusCode.ShouldBe(HttpStatusCode.Redirect, await login.Content.ReadAsStringAsync());
        var authorize = login.Headers.Location.ShouldNotBeNull();
        authorize.AbsoluteUri.ShouldStartWith(OidcTestProvider.Issuer + "/authorize?");
        var stateCookie = SetCookie(login, StateCookie).ShouldNotBeNull().ToLowerInvariant();
        stateCookie.ShouldContain("httponly");
        stateCookie.ShouldContain("samesite=lax");
        stateCookie.ShouldContain("path=/api/review-auth");

        var callback = await browser.SendAsync(HttpMethod.Get, CallbackPath(authorize, factory.Provider.Issue(authorize, "sub-octo")));

        callback.StatusCode.ShouldBe(HttpStatusCode.Redirect, await callback.Content.ReadAsStringAsync());
        callback.Headers.Location!.OriginalString.ShouldBe("/review");
        SetCookie(callback, SessionCookie).ShouldNotBeNull();
        var me = await browser.GetJsonAsync("/api/review-me");
        me.GetProperty("login").GetString().ShouldBe("octocat");
        me.GetProperty("loginSource").GetString().ShouldBe(ReviewViewer.OidcSignInSource);
        var status = await browser.GetJsonAsync("/api/review-auth/status");
        status.GetProperty("mode").GetString().ShouldBe(ReviewAuthModes.Oidc);
        status.GetProperty("signedIn").GetBoolean().ShouldBeTrue();
        status.GetProperty("login").GetString().ShouldBe("octocat");
        status.GetProperty("gatewayMode").GetString().ShouldBe("sign-in");
        factory.Provider.TokenPosts.ShouldBe(1);
        // The OIDC secret, not the GitHub one, went to the provider's token endpoint.
        factory.Provider.Requests.Last(r => r.Uri.AbsolutePath == "/token").Form.ShouldNotBeNull().ShouldContain("client_secret=" + Secret);
    }

    [Test]
    public async Task Unsigned_api_and_hub_requests_get_sign_in_required()
    {
        using var browser = NewBrowser();

        var me = await browser.SendAsync(HttpMethod.Get, "/api/review-me");
        me.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().ShouldBe("sign_in_required");
        var hub = await browser.SendAsync(HttpMethod.Post, "/hubs/antiphon/negotiate?negotiateVersion=1");
        hub.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await hub.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().ShouldBe("sign_in_required");
        (await browser.SendAsync(HttpMethod.Get, "/api/version")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var status = await browser.SendAsync(HttpMethod.Get, "/api/review-auth/status");
        status.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await status.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("mode").GetString().ShouldBe(ReviewAuthModes.Oidc);
        body.GetProperty("signedIn").GetBoolean().ShouldBeFalse();
        body.GetProperty("login").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Test]
    public async Task Viewer_header_does_not_authenticate_in_oidc_mode()
    {
        using var anonymous = NewBrowser();
        var unsigned = await anonymous.SendAsync(HttpMethod.Get, "/api/review-me", headers: new() { [ReviewViewer.HeaderName] = "boss" });
        unsigned.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var browser = NewBrowser();
        await SignInAsync(browser, "sub-octo");
        var me = await browser.SendAsync(HttpMethod.Get, "/api/review-me", headers: new() { [ReviewViewer.HeaderName] = "boss" });
        me.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("login").GetString().ShouldBe("octocat");
    }

    [Test]
    public async Task Replayed_callback_is_refused_without_a_second_exchange()
    {
        using var browser = NewBrowser();
        var before = ConsumedLines();
        var (authorize, state) = await StartAsync(browser);
        var path = CallbackPath(authorize, factory.Provider.Issue(authorize, "sub-octo"));

        var first = await browser.SendRawAsync(path, $"{StateCookie}={state}");
        first.StatusCode.ShouldBe(HttpStatusCode.Redirect, await first.Content.ReadAsStringAsync());
        SetCookie(first, SessionCookie).ShouldNotBeNull();

        var replay = await browser.SendRawAsync(path, $"{StateCookie}={state}");

        replay.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await replay.Content.ReadAsStringAsync()).ShouldContain("Sign-in expired");
        SetCookie(replay, SessionCookie).ShouldBeNull();
        factory.Provider.TokenPosts.ShouldBe(1);
        var lines = ConsumedLines();
        (lines.Length - before.Length).ShouldBe(1);
        var rawState = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString();
        File.ReadAllText(ConsumedFile).ShouldNotContain(rawState);
    }

    [Test]
    public async Task Racing_callbacks_issue_one_session()
    {
        using var browser = NewBrowser();
        var (authorize, state) = await StartAsync(browser);
        var path = CallbackPath(authorize, factory.Provider.Issue(authorize, "sub-octo"));

        var answers = await Task.WhenAll(
            browser.SendRawAsync(path, $"{StateCookie}={state}"),
            browser.SendRawAsync(path, $"{StateCookie}={state}"));

        answers.Count(a => a.StatusCode == HttpStatusCode.Redirect && SetCookie(a, SessionCookie) is not null).ShouldBe(1);
        answers.Count(a => a.StatusCode == HttpStatusCode.BadRequest).ShouldBe(1);
        factory.Provider.TokenPosts.ShouldBe(1);
    }

    [Test]
    public async Task Tampered_or_github_purpose_state_is_refused_before_exchange()
    {
        using var browser = NewBrowser();
        var before = ConsumedLines();
        var (authorize, state) = await StartAsync(browser);
        var path = CallbackPath(authorize, factory.Provider.Issue(authorize, "sub-octo"));
        var tampered = state[..^2] + (state[^2] == 'A' ? 'B' : 'A') + state[^1];

        var forged = await browser.SendRawAsync(path, $"{StateCookie}={tampered}");
        forged.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var rawState = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString();
        var gitHubPurpose = factory.Services.GetRequiredService<ReviewSignInProtection>().Provider
            .CreateProtector("Antiphon.Review.SignIn.State").ToTimeLimitedDataProtector()
            .Protect($"{rawState}\n/review", TimeSpan.FromMinutes(10));
        var foreign = await browser.SendRawAsync(path, $"{StateCookie}={gitHubPurpose}");
        foreign.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        factory.Provider.TokenPosts.ShouldBe(0);
        ConsumedLines().ShouldBe(before);
    }

    [Test]
    public async Task Unbound_subject_gets_no_access_page_and_no_session()
    {
        using var browser = NewBrowser();
        var before = ConsumedLines();
        var (authorize, _) = await StartAsync(browser);

        var callback = await browser.SendAsync(HttpMethod.Get,
            CallbackPath(authorize, factory.Provider.Issue(authorize, "sub-unknown", preferredUsername: "octocat")));

        callback.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await callback.Content.ReadAsStringAsync()).ShouldContain("No access");
        callback.Headers.CacheControl.ShouldNotBeNull().NoStore.ShouldBeTrue();
        SetCookie(callback, SessionCookie).ShouldBeNull();
        (ConsumedLines().Length - before.Length).ShouldBe(1);
    }

    [Test]
    public async Task Foreign_issuer_session_cookie_is_rejected()
    {
        var gitHub = ReviewSignInService.Principal(new GitHubSignInUser(42, "octocat", null, new Uri("https://api.github.com/")),
            new ReviewSignInDecision(true, true, []));
        (await MeWithTicketAsync(gitHub)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await MeWithTicketAsync(OidcPrincipal("https://other.example"))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var own = await MeWithTicketAsync(OidcPrincipal(OidcTestProvider.Issuer));
        own.StatusCode.ShouldBe(HttpStatusCode.OK, await own.Content.ReadAsStringAsync());
        (await own.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("login").GetString().ShouldBe("octocat");
    }

    [Test]
    public async Task Logout_clears_the_session_without_a_provider_redirect()
    {
        using var browser = NewBrowser();
        await SignInAsync(browser, "sub-octo");

        var logout = await browser.SendAsync(HttpMethod.Post, "/api/review-auth/logout");

        logout.StatusCode.ShouldBe(HttpStatusCode.OK);
        logout.Headers.Location.ShouldBeNull();
        var cleared = SetCookie(logout, SessionCookie).ShouldNotBeNull().ToLowerInvariant();
        cleared.ShouldContain("expires=thu, 01 jan 1970");
        (await logout.Content.ReadAsStringAsync()).ShouldContain("Your identity provider session is unchanged.");
        (await browser.SendAsync(HttpMethod.Get, "/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Second_sign_in_replaces_the_existing_session()
    {
        using var browser = NewBrowser();
        await SignInAsync(browser, "sub-octo");
        var first = browser.Cookies[SessionCookie];
        (await browser.GetJsonAsync("/api/review-me")).GetProperty("login").GetString().ShouldBe("octocat");

        await SignInAsync(browser, "sub-hubot");

        (await browser.GetJsonAsync("/api/review-me")).GetProperty("login").GetString().ShouldBe("hubot");
        browser.Cookies[SessionCookie].ShouldNotBe(first);
    }

    [Test]
    public async Task Provider_error_and_audience_failure_show_only_a_reason_code()
    {
        using var browser = NewBrowser();
        var (authorize, _) = await StartAsync(browser);
        var rawState = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString();

        var cancelled = await browser.SendAsync(HttpMethod.Get,
            $"/api/review-auth/callback?error={Uri.EscapeDataString("<b>x</b>sentinel-provider-text")}&state={Uri.EscapeDataString(rawState)}");

        cancelled.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var cancelledBody = await cancelled.Content.ReadAsStringAsync();
        cancelledBody.ShouldContain("cancelled");
        cancelledBody.ShouldNotContain("sentinel-provider-text");
        cancelledBody.ShouldNotContain("<b>");
        factory.Provider.TokenPosts.ShouldBe(0);

        var (second, _) = await StartAsync(browser);
        var audience = await browser.SendAsync(HttpMethod.Get, CallbackPath(second,
            factory.Provider.Issue(second, "sub-octo", edit: claims => claims["aud"] = "other-client")));

        audience.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        var audienceBody = await audience.Content.ReadAsStringAsync();
        audienceBody.ShouldContain("audience-mismatch");
        SetCookie(audience, SessionCookie).ShouldBeNull();
        var rawToken = factory.Provider.LastIdToken.ShouldNotBeNull();
        foreach (var body in new[] { cancelledBody, audienceBody })
        {
            body.ShouldNotContain(Secret);
            body.ShouldNotContain(OidcTestProvider.AccessToken);
            body.ShouldNotContain(rawToken);
        }
    }

    [Test]
    public async Task Byoa_key_from_another_sign_in_is_refused()
    {
        using var browser = NewBrowser();
        await SignInAsync(browser, "sub-octo");
        var created = await browser.SendAsync(HttpMethod.Post, "/api/byoa/keys",
            JsonContent.Create(new { name = "octo agent", scopes = new[] { "reviews.read" } }));
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var secret = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;

        var own = await MeWithKeyAsync(secret);
        own.StatusCode.ShouldBe(HttpStatusCode.OK, await own.Content.ReadAsStringAsync());
        (await own.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("loginSource").GetString().ShouldBe(ByoaAuth.LoginSource);

        foreach (var issuer in new[] { null, "https://api.github.com/" })
        {
            string seeded;
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var keys = scope.ServiceProvider.GetRequiredService<ByoaKeyService>();
                seeded = (await keys.CreateAsync(new ByoaKeyOwner("octocat", "octocat", null, issuer, null),
                    new CreateByoaKeyRequest("seeded " + (issuer ?? "none"), ["reviews.read"]), CancellationToken.None)).Secret;
            }
            var refused = await MeWithKeyAsync(seeded);
            refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, issuer ?? "null issuer");
            (await refused.Content.ReadAsStringAsync()).ShouldContain(ByoaKeyService.FailureIssuer);
        }
    }

    [Test]
    public async Task Oidc_viewer_cannot_save_a_login()
    {
        using var browser = NewBrowser();
        await SignInAsync(browser, "sub-octo");

        var identities = await browser.GetJsonAsync("/api/me/identities");
        identities.GetProperty("canEdit").GetBoolean().ShouldBeFalse();
        var put = await browser.SendAsync(HttpMethod.Put, "/api/me/identities", JsonContent.Create(new { login = "someone-else" }));

        put.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var me = await browser.GetJsonAsync("/api/review-me");
        me.GetProperty("login").GetString().ShouldBe("octocat");
        me.GetProperty("loginSource").GetString().ShouldBe(ReviewViewer.OidcSignInSource);
    }

    private string ConsumedFile => Path.Combine(factory.SignInKeys, "oidc-attempts", OidcConsumedAttemptStore.FileName);

    private string[] ConsumedLines() =>
        File.Exists(ConsumedFile) ? File.ReadAllLines(ConsumedFile).Where(l => l.Length > 0).ToArray() : [];

    private Browser NewBrowser() =>
        new(factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false }));

    /// <summary>Starts a sign-in; returns the provider's authorize location and the raw state cookie value.</summary>
    private static async Task<(Uri Authorize, string State)> StartAsync(Browser browser)
    {
        var login = await browser.SendAsync(HttpMethod.Get, "/api/review-auth/login?returnUrl=%2Freview");
        login.StatusCode.ShouldBe(HttpStatusCode.Redirect, await login.Content.ReadAsStringAsync());
        var authorize = login.Headers.Location.ShouldNotBeNull();
        authorize.AbsoluteUri.ShouldStartWith(OidcTestProvider.Issuer + "/authorize?");
        return (authorize, browser.Cookies[StateCookie]);
    }

    private async Task SignInAsync(Browser browser, string subject)
    {
        var (authorize, _) = await StartAsync(browser);
        var callback = await browser.SendAsync(HttpMethod.Get, CallbackPath(authorize, factory.Provider.Issue(authorize, subject)));
        callback.StatusCode.ShouldBe(HttpStatusCode.Redirect, await callback.Content.ReadAsStringAsync());
        browser.Cookies.ShouldContainKey(SessionCookie);
    }

    private static string CallbackPath(Uri authorize, string code) =>
        $"/api/review-auth/callback?code={Uri.EscapeDataString(code)}" +
        $"&state={Uri.EscapeDataString(QueryHelpers.ParseQuery(authorize.Query)["state"].ToString())}";

    private static string? SetCookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal))
            : null;

    private async Task<HttpResponseMessage> MeWithTicketAsync(ClaimsPrincipal principal)
    {
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(ReviewViewer.AuthScheme);
        var ticket = options.TicketDataFormat.Protect(new AuthenticationTicket(principal,
            new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) }, ReviewViewer.AuthScheme));
        using var browser = NewBrowser();
        return await browser.SendRawAsync("/api/review-me", $"{SessionCookie}={ticket}");
    }

    private async Task<HttpResponseMessage> MeWithKeyAsync(string key)
    {
        using var agent = NewBrowser();
        return await agent.SendAsync(HttpMethod.Get, "/api/review-me", headers: new() { [ByoaAuth.HeaderName] = key });
    }

    private static ClaimsPrincipal OidcPrincipal(string issuer) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "sub-octo"),
            new Claim(ClaimTypes.Name, "octocat"),
            new Claim(ReviewViewer.IssuerClaim, issuer),
            new Claim(ReviewViewer.AllReposClaim, "true"),
        ], ReviewViewer.AuthScheme, ClaimTypes.Name, ClaimTypes.Role));

    /// <summary>A small cookie jar over a non-redirecting client, so a test can also replay a cookie the server deleted.</summary>
    private sealed class Browser(HttpClient http) : IDisposable
    {
        public Dictionary<string, string> Cookies { get; } = new(StringComparer.Ordinal);

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null,
            Dictionary<string, string>? headers = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            if (Cookies.Count > 0)
                request.Headers.Add("Cookie", string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}")));
            if (headers is not null)
                foreach (var (name, value) in headers)
                    request.Headers.Add(name, value);
            var response = await http.SendAsync(request);
            Absorb(response);
            return response;
        }

        /// <summary>A GET with exactly this Cookie header; the jar is neither sent nor updated.</summary>
        public async Task<HttpResponseMessage> SendRawAsync(string path, string cookie)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Cookie", cookie);
            return await http.SendAsync(request);
        }

        public async Task<JsonElement> GetJsonAsync(string path)
        {
            var response = await SendAsync(HttpMethod.Get, path);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        private void Absorb(HttpResponseMessage response)
        {
            if (!response.Headers.TryGetValues("Set-Cookie", out var values))
                return;
            foreach (var header in values)
            {
                var pair = header.Split(';', 2)[0];
                var equals = pair.IndexOf('=');
                if (equals <= 0)
                    continue;
                var name = pair[..equals].Trim();
                var value = pair[(equals + 1)..].Trim();
                var expired = header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);
                if (value.Length == 0 || expired)
                    Cookies.Remove(name);
                else
                    Cookies[name] = value;
            }
        }

        public void Dispose() => http.Dispose();
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal OidcTestProvider Provider { get; } = new();
        public MockEventBus Events { get; } = new();

        /// <summary>Sign-in's own key ring; consumed attempts live under it in <c>oidc-attempts</c>.</summary>
        public string SignInKeys { get; } = Path.Combine(Path.GetTempPath(), "antiphon-oidc-signin-keys-" + Guid.NewGuid().ToString("N"));

        public override Task ResetAsync()
        {
            Provider.Reset();
            return base.ResetAsync();
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try
            {
                Directory.Delete(SignInKeys, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            var messaging = new FakeAntiphonMessagingClient();
            services.RemoveAll<IAntiphonMessagingProducer>();
            services.RemoveAll<IAntiphonMessagingConsumer>();
            services.AddSingleton<IAntiphonMessagingProducer>(messaging);
            services.AddSingleton<IAntiphonMessagingConsumer>(messaging);
            services.PostConfigure<ReviewTriggerSettings>(settings => settings.Kafka.Enabled = false);
            services.PostConfigure<ReviewKafkaEventSettings>(settings => settings.Enabled = false);
            services.RemoveAll<IEventBus>();
            services.AddSingleton<IEventBus>(Events);
            services.PostConfigure<ReviewExecutorSettings>(s => s.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(s => s.Enabled = false);
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.DemoSeedEnabled = false;
                s.AllowViewerHeader = true; // ignored while sign-in is on
                s.DefaultViewerLogin = "ops";
                s.PublicBaseUrl = null;
                s.Auth.Mode = ReviewAuthModes.Oidc;
                s.Auth.Authority = OidcTestProvider.Issuer;
                s.Auth.ClientId = OidcTestProvider.ClientId;
                s.Auth.ClientSecret = Secret;
                s.Auth.KeyRingPath = SignInKeys;
                s.Auth.AllowedLogins = ["octocat", "hubot"];
                s.Auth.OidcBindings =
                [
                    new OidcBinding { Issuer = OidcTestProvider.Issuer, Subject = "sub-octo", Login = "octocat" },
                    new OidcBinding { Issuer = OidcTestProvider.Issuer, Subject = "sub-hubot", Login = "hubot" },
                ];
            });
            // The provider is the only fake: the real client, JWT validation, protector and consumed-attempt store run.
            services.RemoveAll<IOidcSignIn>();
            services.AddSingleton<IOidcSignIn>(sp =>
            {
                var review = sp.GetRequiredService<IOptions<ReviewSettings>>().Value;
                return new OidcSignInClient(review.Auth, review.Auth.ClientSecret, review.PublicBaseUrl,
                    sp.GetRequiredService<ReviewIdentityMapper>(), TimeProvider.System, Provider.Handler);
            });
            services.RemoveAll<IOidcAddressResolver>();
            services.AddSingleton<IOidcAddressResolver>(new FixedResolver(IPAddress.Parse("203.0.113.10")));
        }
    }

    private sealed class FixedResolver(IPAddress answer) : IOidcAddressResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(new[] { answer });
    }
}
