using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// CARD-2517 D-3: who reaches the GitHub #289 people routes (<c>GET /api/people/{login}</c>, <c>PUT /api/people/{login}/profile</c>)
/// through the real composition. With sign-in required an unauthenticated call gets 401 and a repository-scoped sign-in the masked
/// 404 (even for its own profile), while an instance-wide sign-in is the control; the route's login ignores case and a leading
/// <c>@</c>, case is no way round "the person or an operator", and an encoded path in the login reaches nobody. The edit rule itself
/// (the person, or an operator for anyone) is master's (GitHub #289) and unchanged. One factory and one database clone for the class;
/// each test uses its own logins. Not in parallel: two tests turn sign-in on for the class's host while they run.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ClassDataSource<PeopleProfileApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class PeopleProfileApiTests(PeopleProfileApiTests.Factory factory)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private HttpClient As(string? login)
    {
        var client = factory.CreateClient();
        if (login is not null)
            client.DefaultRequestHeaders.Add("X-Review-Viewer", login);
        return client;
    }

    [Test]
    public async Task C2517_with_sign_in_required_an_unauthenticated_read_or_edit_is_refused()
    {
        await SignInAsync("pp2517.gina", "Gina Code-Host");
        await WithSignInRequiredAsync(async _ =>
        {
            using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            using var read = await anonymous.GetAsync("/api/people/pp2517.gina");
            read.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, await read.Content.ReadAsStringAsync());
            (await read.Content.ReadAsStringAsync()).ShouldContain("sign_in_required");
            using var edit = await anonymous.PutAsJsonAsync("/api/people/pp2517.gina/profile", new PersonProfileUpdate("Not Gina", "NG", null), Json);
            edit.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, await edit.Content.ReadAsStringAsync());
            (await edit.Content.ReadAsStringAsync()).ShouldContain("sign_in_required");
        });
        var row = await StoredAsync("pp2517.gina");
        (row.DisplayName, row.ShortAlias, row.DisplayNameEdited).ShouldBe(("Gina Code-Host", (string?)null, false));
    }

    [Test]
    public async Task C2517_a_repository_scoped_sign_in_gets_a_masked_not_found_and_an_instance_wide_one_edits_its_own()
    {
        await SignInAsync("pp2517.hank", "Hank Code-Host");
        await SignInAsync("pp2517.ivy", "Ivy Code-Host");
        await WithSignInRequiredAsync(async settings =>
        {
            using var scoped = SignedIn(settings, "pp2517.ivy", repository: "lumen/payments-api");
            (await scoped.GetAsync("/api/people/pp2517.hank")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await scoped.GetAsync("/api/people/pp2517.ivy")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await scoped.PutAsJsonAsync("/api/people/pp2517.ivy/profile", new PersonProfileUpdate("Ivy Scoped", "IS", null), Json))
                .StatusCode.ShouldBe(HttpStatusCode.NotFound);

            // The control: the same cookie, instance-wide, reads and edits as the person.
            using var wide = SignedIn(settings, "pp2517.hank", repository: null);
            var own = (await wide.GetFromJsonAsync<PersonProfileDto>("/api/people/pp2517.hank", Json))!;
            (own.Login, own.Known, own.CanEdit).ShouldBe(("pp2517.hank", true, true));
            using var saved = await wide.PutAsJsonAsync("/api/people/pp2517.hank/profile", new PersonProfileUpdate("Hank Wide", "HW", null), Json);
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        });
        var ivy = await StoredAsync("pp2517.ivy");
        (ivy.DisplayName, ivy.ShortAlias, ivy.DisplayNameEdited).ShouldBe(("Ivy Code-Host", (string?)null, false));
        var hank = await StoredAsync("pp2517.hank");
        (hank.DisplayName, hank.ShortAlias).ShouldBe(("Hank Wide", "HW"));
    }

    [Test]
    public async Task C2517_the_route_login_ignores_case_and_a_leading_at_and_an_encoded_path_reaches_nobody()
    {
        using var jill = As("pp2517.jill");
        using var kai = As("pp2517.kai");
        using var admin = As(null);
        (await jill.GetFromJsonAsync<MeDto>("/api/me", Json))!.Login.ShouldBe("pp2517.jill");
        (await kai.GetFromJsonAsync<MeDto>("/api/me", Json))!.Login.ShouldBe("pp2517.kai");

        using var upper = await jill.PutAsJsonAsync("/api/people/PP2517.JILL/profile", new PersonProfileUpdate("Jill Upper", "JU", null), Json);
        upper.StatusCode.ShouldBe(HttpStatusCode.OK, await upper.Content.ReadAsStringAsync());
        (await upper.Content.ReadFromJsonAsync<PersonProfileDto>(Json))!.Login.ShouldBe("pp2517.jill");

        using var at = await jill.PutAsJsonAsync("/api/people/%40pp2517.jill/profile", new PersonProfileUpdate("Jill At", "JA", null), Json);
        at.StatusCode.ShouldBe(HttpStatusCode.OK, await at.Content.ReadAsStringAsync());
        var read = (await kai.GetFromJsonAsync<PersonProfileDto>("/api/people/%40PP2517.Jill", Json))!;
        (read.Login, read.Known, read.DisplayName, read.ShortAlias, read.CanEdit).ShouldBe(("pp2517.jill", true, "Jill At", "JA", false));

        // Case is no way round "the person or an operator": kai is neither for jill.
        (await kai.PutAsJsonAsync("/api/people/PP2517.JILL/profile", new PersonProfileUpdate("Not Jill", "NJ", null), Json))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // An operator may edit anyone (GitHub #289's rule), and a cased, @-prefixed route still edits the one stored person.
        using var byOperator = await admin.PutAsJsonAsync("/api/people/%40PP2517.KAI/profile", new PersonProfileUpdate("Kai Op", "KO", null), Json);
        byOperator.StatusCode.ShouldBe(HttpStatusCode.OK, await byOperator.Content.ReadAsStringAsync());
        (await byOperator.Content.ReadFromJsonAsync<PersonProfileDto>(Json))!.Login.ShouldBe("pp2517.kai");

        // An encoded path segment is part of the login, which nobody has: jill is neither read nor edited through it.
        foreach (var path in new[] { "..%2Fpp2517.jill", "pp2517.kai%2F..%2Fpp2517.jill", "%2E%2E%2Fpp2517.jill" })
        {
            using var traversalRead = await jill.GetAsync($"/api/people/{path}");
            traversalRead.StatusCode.ShouldBe(HttpStatusCode.OK, path);
            var stranger = (await traversalRead.Content.ReadFromJsonAsync<PersonProfileDto>(Json))!;
            (stranger.Known, stranger.DisplayName, stranger.CanEdit).ShouldBe((false, (string?)null, false), path);
            stranger.Login.ShouldNotBe("pp2517.jill", StringCompareShould.IgnoreCase, path);
            using var traversalEdit = await jill.PutAsJsonAsync($"/api/people/{path}/profile", new PersonProfileUpdate("Traversed", "TR", null), Json);
            traversalEdit.StatusCode.ShouldBe(HttpStatusCode.Forbidden, path);
        }

        var jillRow = await StoredAsync("pp2517.jill");
        (jillRow.UserName, jillRow.DisplayName, jillRow.ShortAlias).ShouldBe(("pp2517.jill", "Jill At", "JA"));
        var kaiRow = await StoredAsync("pp2517.kai");
        (kaiRow.UserName, kaiRow.DisplayName, kaiRow.ShortAlias).ShouldBe(("pp2517.kai", "Kai Op", "KO"));
    }

    /// <summary>Runs <paramref name="body"/> in GitHub sign-in mode (sign-in required), and restores the mode after.</summary>
    private async Task WithSignInRequiredAsync(Func<ReviewSettings, Task> body)
    {
        using var scope = factory.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var monitored = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<ReviewSettings>>().CurrentValue;
        var (previous, previousMonitored) = (settings.Auth.Mode, monitored.Auth.Mode);
        try
        {
            settings.Auth.Mode = monitored.Auth.Mode = ReviewAuthModes.GitHub;
            monitored.Auth.SignInRequired.ShouldBeTrue();
            await body(settings);
        }
        finally
        {
            settings.Auth.Mode = previous;
            monitored.Auth.Mode = previousMonitored;
        }
    }

    /// <summary>A client with a GitHub sign-in cookie: instance-wide when <paramref name="repository"/> is null.</summary>
    private HttpClient SignedIn(ReviewSettings settings, string login, string? repository)
    {
        var cookie = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(ReviewViewer.AuthScheme);
        List<Claim> claims = [new(ClaimTypes.Name, login), new(ReviewViewer.IssuerClaim, settings.Auth.Issuer().AbsoluteUri)];
        claims.Add(repository is null ? new Claim(ReviewViewer.AllReposClaim, "true") : new Claim(ReviewViewer.RepoClaim, repository));
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, ReviewViewer.AuthScheme)), ReviewViewer.AuthScheme);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{cookie.Cookie.Name}={cookie.TicketDataFormat.Protect(ticket)}");
        return client;
    }

    private async Task<User> StoredAsync(string login)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ITeamHomeStore>().FindUserAsync(login, default)
            ?? throw new InvalidOperationException($"{login} is not on record.");
    }

    /// <summary>A sign-in that carries the code host's display name, as <see cref="PersonDirectory"/> records one.</summary>
    private async Task SignInAsync(string login, string displayName)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ITeamHomeStore>().EnsureUserAsync(
            new PersonSeen(PersonDirectory.IdFor(login), login, displayName, "code-host sign-in", DateTime.UtcNow), default);
        scope.ServiceProvider.GetRequiredService<PersonDirectory>().Invalidate();
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = null;
            });
            // The sign-in cookie these tests mint is sealed with an in-memory key. A host with no key protection at rest (a Linux
            // runner without a certificate) disables key generation, so the real key ring cannot seal one; what is under test here
            // is the sign-in gate, not cookie cryptography.
            services.PostConfigure<CookieAuthenticationOptions>(ReviewViewer.AuthScheme, o =>
                o.TicketDataFormat = new TicketDataFormat(new EphemeralDataProtectionProvider().CreateProtector("CARD-2517 people tests")));
        }
    }
}
