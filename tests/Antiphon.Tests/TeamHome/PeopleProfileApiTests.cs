using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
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
        protected override void ApplyTestOverrides(IServiceCollection services) =>
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = null;
            });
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
