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
/// GitHub #289 (CARD-2517) through the real composition: a person's profile (<c>GET /api/people/{login}</c>) and the short alias
/// and display name editor (<c>PUT /api/people/{login}/profile</c>). A person edits their own; an operator edits a service
/// account's and nobody else's; the alias is 1-3 letters or digits; an edited display name survives the next sign-in; the people
/// list carries the alias and the service flag the avatar draws. One factory and one database clone for the class; each test
/// uses its own logins.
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
    public async Task A_person_sets_their_own_alias_and_display_name_and_the_list_carries_them()
    {
        using var alice = As("pp2517.alice");
        (await alice.GetFromJsonAsync<MeDto>("/api/me", Json))!.Login.ShouldBe("pp2517.alice");

        var before = await alice.GetFromJsonAsync<PersonProfileDto>("/api/people/pp2517.alice", Json);
        (before!.ShortAlias, before.CanEdit, before.IsService, before.Email).ShouldBe((null, true, false, null));

        using var saved = await alice.PutAsJsonAsync("/api/people/pp2517.alice/profile",
            new UpdatePersonProfileRequest("  Alice Liddell ", " al "), Json);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var profile = (await saved.Content.ReadFromJsonAsync<PersonProfileDto>(Json))!;
        (profile.DisplayName, profile.ShortAlias).ShouldBe(("Alice Liddell", "AL"));

        var listed = (await alice.GetFromJsonAsync<List<PersonDto>>("/api/people", Json))!.Single(p => p.Login == "pp2517.alice");
        (listed.DisplayName, listed.ShortAlias, listed.IsService).ShouldBe(("Alice Liddell", "AL", false));

        // Blank clears both: the avatar falls back to initials and the name to the code host's.
        using var cleared = await alice.PutAsJsonAsync("/api/people/pp2517.alice/profile", new UpdatePersonProfileRequest(" ", ""), Json);
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync());
        var after = (await cleared.Content.ReadFromJsonAsync<PersonProfileDto>(Json))!;
        (after.DisplayName, after.ShortAlias).ShouldBe((null, null));
    }

    [Test]
    public async Task An_edited_display_name_survives_the_next_sign_in_and_a_cleared_one_follows_the_code_host_again()
    {
        using var bob = As("pp2517.bob");
        (await bob.GetFromJsonAsync<MeDto>("/api/me", Json))!.Login.ShouldBe("pp2517.bob");
        using var saved = await bob.PutAsJsonAsync("/api/people/pp2517.bob/profile", new UpdatePersonProfileRequest("Bobby B", "BB"), Json);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        await SignInAsync("pp2517.bob", "Robert Code-Host");
        (await bob.GetFromJsonAsync<PersonProfileDto>("/api/people/pp2517.bob", Json))!.DisplayName.ShouldBe("Bobby B");

        using var cleared = await bob.PutAsJsonAsync("/api/people/pp2517.bob/profile", new UpdatePersonProfileRequest(null, "BB"), Json);
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync());
        await SignInAsync("pp2517.bob", "Robert Code-Host");
        var now = (await bob.GetFromJsonAsync<PersonProfileDto>("/api/people/pp2517.bob", Json))!;
        (now.DisplayName, now.ShortAlias).ShouldBe(("Robert Code-Host", "BB"));
    }

    [Test]
    [Arguments("ABCD", "at most 3")]
    [Arguments("A B", "letters and digits")]
    [Arguments("A-1", "letters and digits")]
    public async Task An_alias_that_is_too_long_or_not_alphanumeric_is_refused(string alias, string message)
    {
        using var carol = As("pp2517.carol");
        (await carol.GetFromJsonAsync<MeDto>("/api/me", Json))!.Login.ShouldBe("pp2517.carol");

        using var refused = await carol.PutAsJsonAsync("/api/people/pp2517.carol/profile", new UpdatePersonProfileRequest(null, alias), Json);
        refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await refused.Content.ReadAsStringAsync()).ShouldContain(message);
        (await carol.GetFromJsonAsync<PersonProfileDto>("/api/people/pp2517.carol", Json))!.ShortAlias.ShouldBeNull();
    }

    [Test]
    public async Task Only_the_person_or_an_operator_for_a_service_account_may_edit()
    {
        using var dave = As("pp2517.dave");
        using var erin = As("pp2517.erin");
        using var bot = As("svc-pp2517-reviewer");
        using var admin = As(null);
        foreach (var client in new[] { dave, erin, bot })
            (await client.GetAsync("/api/me")).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Someone else, not an operator: neither a person nor a service account.
        (await erin.PutAsJsonAsync("/api/people/pp2517.dave/profile", new UpdatePersonProfileRequest("Not Dave", "ND"), Json))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await erin.PutAsJsonAsync("/api/people/svc-pp2517-reviewer/profile", new UpdatePersonProfileRequest("Bot", "RB"), Json))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await erin.GetFromJsonAsync<PersonProfileDto>("/api/people/pp2517.dave", Json))!.CanEdit.ShouldBeFalse();

        // An operator (the bootstrap admin): a service account yes, a person no.
        (await admin.PutAsJsonAsync("/api/people/pp2517.dave/profile", new UpdatePersonProfileRequest("Not Dave", "ND"), Json))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var botEdit = await admin.PutAsJsonAsync("/api/people/svc-pp2517-reviewer/profile",
            new UpdatePersonProfileRequest("Review Bot", "rb"), Json);
        botEdit.StatusCode.ShouldBe(HttpStatusCode.OK, await botEdit.Content.ReadAsStringAsync());
        var botProfile = (await botEdit.Content.ReadFromJsonAsync<PersonProfileDto>(Json))!;
        (botProfile.DisplayName, botProfile.ShortAlias, botProfile.IsService, botProfile.CanEdit).ShouldBe(("Review Bot", "RB", true, true));
        (await admin.GetFromJsonAsync<PersonProfileDto>("/api/people/pp2517.dave", Json))!.CanEdit.ShouldBeFalse();

        var dv = (await dave.GetFromJsonAsync<PersonProfileDto>("/api/people/pp2517.dave", Json))!;
        (dv.DisplayName, dv.ShortAlias, dv.CanEdit).ShouldBe((null, null, true));
    }

    [Test]
    public async Task An_unknown_person_is_not_found()
    {
        using var frank = As("pp2517.frank");
        (await frank.GetAsync("/api/people/pp2517.nobody")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await frank.PutAsJsonAsync("/api/people/pp2517.nobody/profile", new UpdatePersonProfileRequest(null, "NB"), Json))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// Review 7e81278e D-3: with sign-in required, a call with no session is refused before the people routes run (401), for
    /// the read and for the edit, and the edit changes nothing.
    /// </summary>
    [Test]
    public async Task With_sign_in_required_an_unauthenticated_read_or_edit_is_refused()
    {
        await SignInAsync("pp2517.gina", "Gina Code-Host");
        await WithSignInRequiredAsync(async _ =>
        {
            using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            using var read = await anonymous.GetAsync("/api/people/pp2517.gina");
            read.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, await read.Content.ReadAsStringAsync());
            (await read.Content.ReadAsStringAsync()).ShouldContain("sign_in_required");
            using var edit = await anonymous.PutAsJsonAsync("/api/people/pp2517.gina/profile", new UpdatePersonProfileRequest("Not Gina", "NG"), Json);
            edit.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, await edit.Content.ReadAsStringAsync());
        });
        var row = await StoredAsync("pp2517.gina");
        (row.DisplayName, row.ShortAlias, row.DisplayNameEdited).ShouldBe(("Gina Code-Host", null, false));
    }

    /// <summary>
    /// Review 7e81278e D-3: a repository-scoped sign-in (a contributor to one repository) gets the masked 404 on both people
    /// routes, even for its own profile, while an instance-wide sign-in reads and edits as the person (the control that the
    /// cookie itself is good).
    /// </summary>
    [Test]
    public async Task A_repository_scoped_sign_in_gets_a_masked_not_found_and_an_instance_wide_one_edits_its_own()
    {
        await SignInAsync("pp2517.hank", "Hank Code-Host");
        await SignInAsync("pp2517.ivy", "Ivy Code-Host");
        await WithSignInRequiredAsync(async settings =>
        {
            using var scoped = SignedIn(settings, "pp2517.ivy", repository: "lumen/payments-api");
            (await scoped.GetAsync("/api/people/pp2517.hank")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await scoped.GetAsync("/api/people/pp2517.ivy")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await scoped.PutAsJsonAsync("/api/people/pp2517.ivy/profile", new UpdatePersonProfileRequest("Ivy Scoped", "IS"), Json))
                .StatusCode.ShouldBe(HttpStatusCode.NotFound);

            using var wide = SignedIn(settings, "pp2517.hank", repository: null);
            var own = (await wide.GetFromJsonAsync<PersonProfileDto>("/api/people/pp2517.hank", Json))!;
            (own.Login, own.CanEdit).ShouldBe(("pp2517.hank", true));
            using var saved = await wide.PutAsJsonAsync("/api/people/pp2517.hank/profile", new UpdatePersonProfileRequest("Hank Wide", "HW"), Json);
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        });
        var ivy = await StoredAsync("pp2517.ivy");
        (ivy.DisplayName, ivy.ShortAlias, ivy.DisplayNameEdited).ShouldBe(("Ivy Code-Host", null, false));
        var hank = await StoredAsync("pp2517.hank");
        (hank.DisplayName, hank.ShortAlias).ShouldBe(("Hank Wide", "HW"));
    }

    /// <summary>
    /// Review 7e81278e D-3: the route's login is matched without case and without a leading <c>@</c>, for the read and for the
    /// edit; case does not let someone else edit; an encoded path in the login (<c>..%2F</c>) neither reaches nor changes anyone.
    /// </summary>
    [Test]
    public async Task The_route_login_ignores_case_and_a_leading_at_and_an_encoded_path_reaches_nobody()
    {
        using var jill = As("pp2517.jill");
        using var kai = As("pp2517.kai");
        (await jill.GetFromJsonAsync<MeDto>("/api/me", Json))!.Login.ShouldBe("pp2517.jill");
        (await kai.GetFromJsonAsync<MeDto>("/api/me", Json))!.Login.ShouldBe("pp2517.kai");

        using var upper = await jill.PutAsJsonAsync("/api/people/PP2517.JILL/profile", new UpdatePersonProfileRequest("Jill Upper", "JU"), Json);
        upper.StatusCode.ShouldBe(HttpStatusCode.OK, await upper.Content.ReadAsStringAsync());
        (await upper.Content.ReadFromJsonAsync<PersonProfileDto>(Json))!.Login.ShouldBe("pp2517.jill");

        using var at = await jill.PutAsJsonAsync("/api/people/%40pp2517.jill/profile", new UpdatePersonProfileRequest("Jill At", "JA"), Json);
        at.StatusCode.ShouldBe(HttpStatusCode.OK, await at.Content.ReadAsStringAsync());
        var read = (await kai.GetFromJsonAsync<PersonProfileDto>("/api/people/%40PP2517.Jill", Json))!;
        (read.Login, read.DisplayName, read.ShortAlias, read.CanEdit).ShouldBe(("pp2517.jill", "Jill At", "JA", false));

        // Case is not a way round "only the person themselves".
        (await kai.PutAsJsonAsync("/api/people/PP2517.JILL/profile", new UpdatePersonProfileRequest("Not Jill", "NJ"), Json))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // An encoded path segment is part of the login, which nobody has: no one is read, edited or found.
        foreach (var path in new[] { "..%2Fpp2517.jill", "pp2517.kai%2F..%2Fpp2517.jill", "%2E%2E%2Fpp2517.jill" })
        {
            using var traversalRead = await jill.GetAsync($"/api/people/{path}");
            traversalRead.StatusCode.ShouldBe(HttpStatusCode.NotFound, path);
            using var traversalEdit = await jill.PutAsJsonAsync($"/api/people/{path}/profile", new UpdatePersonProfileRequest("Traversed", "TR"), Json);
            traversalEdit.StatusCode.ShouldBeOneOf([HttpStatusCode.Forbidden, HttpStatusCode.NotFound], path);
        }

        var jillRow = await StoredAsync("pp2517.jill");
        (jillRow.DisplayName, jillRow.ShortAlias).ShouldBe(("Jill At", "JA"));
        var kaiRow = await StoredAsync("pp2517.kai");
        (kaiRow.DisplayName, kaiRow.ShortAlias).ShouldNotBe(("Traversed", "TR"));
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

    private async Task<Antiphon.Server.Domain.Entities.User> StoredAsync(string login)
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

/// <summary>GitHub #289 (CARD-2517): the alias, display name, service-account and edit rules without a host.</summary>
[Category("Unit")]
public sealed class PersonProfilesTests
{
    [Test]
    [Arguments("mc", "MC")]
    [Arguments(" jpl ", "JPL")]
    [Arguments("R2", "R2")]
    [Arguments("", null)]
    [Arguments("   ", null)]
    [Arguments(null, null)]
    public async Task An_alias_is_trimmed_and_upper_cased_and_blank_clears_it(string? input, string? expected) =>
        await Assert.That(PersonProfiles.NormaliseAlias(input)).IsEqualTo(expected);

    [Test]
    [Arguments("ABCD")]
    [Arguments("A.B")]
    [Arguments("A B")]
    public async Task A_long_or_punctuated_alias_is_refused(string input) =>
        await Assert.That(() => PersonProfiles.NormaliseAlias(input)).Throws<Antiphon.Server.Application.Exceptions.ValidationException>();

    [Test]
    public async Task A_display_name_is_trimmed_bounded_and_free_of_control_characters()
    {
        await Assert.That(PersonProfiles.NormaliseDisplayName("  Ada Lovelace ")).IsEqualTo("Ada Lovelace");
        await Assert.That(PersonProfiles.NormaliseDisplayName(" ")).IsNull();
        await Assert.That(() => PersonProfiles.NormaliseDisplayName(new string('x', PersonProfiles.DisplayNameMaxLength + 1)))
            .Throws<Antiphon.Server.Application.Exceptions.ValidationException>();
        await Assert.That(() => PersonProfiles.NormaliseDisplayName("Ada\nLovelace"))
            .Throws<Antiphon.Server.Application.Exceptions.ValidationException>();
    }

    /// <summary>
    /// Review 7e81278e D-4: the service-account rule's cases live in one table the client's <c>isServiceLogin</c> test reads too
    /// (<c>client/src/shared/people/serviceLoginCases.json</c>), so the server and the client cannot drift apart.
    /// </summary>
    public static IEnumerable<Func<(string Login, bool Expected)>> ServiceLoginCases()
    {
        var path = Path.Combine(Antiphon.Tests.Infrastructure.DockerStackDocuments.RepoRoot, "client", "src", "shared", "people", "serviceLoginCases.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var row in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var login = row.GetProperty("login").GetString()!;
            var expected = row.GetProperty("service").GetBoolean();
            yield return () => (login, expected);
        }
    }

    [Test]
    [MethodDataSource(nameof(ServiceLoginCases))]
    public async Task Service_accounts_are_bots_svc_logins_delegates_and_the_release_train(string login, bool expected) =>
        await Assert.That(PersonProfiles.IsServiceAccount(login)).IsEqualTo(expected);

    [Test]
    public async Task A_person_edits_their_own_and_an_operator_only_a_service_accounts()
    {
        await Assert.That(PersonProfiles.CanEdit("Alice", false, "alice")).IsTrue();
        await Assert.That(PersonProfiles.CanEdit("bob", false, "alice")).IsFalse();
        await Assert.That(PersonProfiles.CanEdit("bob", false, "svc-bot")).IsFalse();
        await Assert.That(PersonProfiles.CanEdit("admin", true, "svc-bot")).IsTrue();
        await Assert.That(PersonProfiles.CanEdit("admin", true, "alice")).IsFalse();
    }
}
