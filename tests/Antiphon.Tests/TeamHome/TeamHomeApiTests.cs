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
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #235 through the real composition: a proxy-named person acts as themselves on card routes (owner fields record
/// them, a Users row exists), Needs me lists their NeedsDecision card with a working decide action and hides it from
/// others, the Fleet group is for operators only, and a team override needs an operator and reaches the viewer's teams.
/// One factory and one database clone for the class; each test uses its own logins. Not in parallel: the sign-in test
/// turns GitHub sign-in on for the class's host while it runs.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ClassDataSource<TeamHomeApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class TeamHomeApiTests(TeamHomeApiTests.Factory factory)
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
    public async Task A_proxy_named_person_owns_the_card_they_create_and_the_owner_is_editable()
    {
        var board = await SeedBoardAsync("th235 owner board");
        using var alice = As("th235.alice");

        var me = await alice.GetFromJsonAsync<MeDto>("/api/me", Json);
        (me!.Login, me.IsBootstrapAdmin, me.IsOperator).ShouldBe(("th235.alice", false, false));

        using var create = await alice.PostAsJsonAsync($"/api/boards/{board.Id}/cards", new CreateCardRequest(null, "Owned card"), Json);
        create.StatusCode.ShouldBe(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        var card = (await create.Content.ReadFromJsonAsync<CardDto>(Json))!;
        (card.OwnerLogin, card.CreatedByLogin).ShouldBe(("th235.alice", "th235.alice"));

        using var reassign = await alice.PutAsJsonAsync($"/api/cards/{card.Id}/owner", new SetCardOwnerRequest("@th235.bob"), Json);
        reassign.StatusCode.ShouldBe(HttpStatusCode.OK, await reassign.Content.ReadAsStringAsync());
        var moved = (await reassign.Content.ReadFromJsonAsync<CardDto>(Json))!;
        (moved.OwnerLogin, moved.CreatedByLogin).ShouldBe(("th235.bob", "th235.alice"));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var person = await db.Users.AsNoTracking().SingleAsync(u => u.UserName == "th235.alice");
        person.Id.ShouldBe(PersonDirectory.IdFor("th235.alice"));
        person.IdentitySource.ShouldBe("proxy header");

        // With no header the request is the seeded admin (bootstrap/break-glass), an operator.
        using var anonymous = As(null);
        var admin = await anonymous.GetFromJsonAsync<MeDto>("/api/me", Json);
        (admin!.Login, admin.IsBootstrapAdmin, admin.IsOperator).ShouldBe(("admin", true, true));
    }

    [Test]
    public async Task Needs_me_lists_my_needs_decision_card_and_decide_sends_it_back()
    {
        var board = await SeedBoardAsync("th235 decide board");
        using var carol = As("th235.carol");
        using var dave = As("th235.dave");
        using var create = await carol.PostAsJsonAsync($"/api/boards/{board.Id}/cards", new CreateCardRequest(null, "Pick a queue"), Json);
        var card = (await create.Content.ReadFromJsonAsync<CardDto>(Json))!;
        var needsDecision = board.Columns.Single(c => c.CardStatus == CardStatus.NeedsDecision);
        using var move = await carol.PatchAsJsonAsync($"/api/cards/{card.Id}",
            new MoveCardRequest(needsDecision.Id, card.ConcurrencyToken, "Kafka or Postgres for the outbox?"), Json);
        move.StatusCode.ShouldBe(HttpStatusCode.OK, await move.Content.ReadAsStringAsync());

        var mine = await carol.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json);
        var item = mine!.Items.Single(i => i.Id == $"card:{card.Id:D}");
        (item.Kind, item.Audience, item.Owner, item.PrimaryAction.Kind).ShouldBe((NeedsMeKind.Decision, "me", "th235.carol", "decide-card"));
        mine.Fleet.ShouldBeNull();
        (await carol.GetFromJsonAsync<NeedsMeCountDto>("/api/needs-me/count", Json))!.Ids.ShouldContain(item.Id);

        // Someone else (not an operator) does not see carol's decision in their Me lens, but does under Everyone.
        (await dave.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!.Items.ShouldNotContain(i => i.Id == item.Id);
        var everyone = await dave.GetFromJsonAsync<NeedsMeDto>("/api/needs-me?lens=everyone", Json);
        everyone!.Items.Single(i => i.Id == item.Id).Audience.ShouldBe("everyone");

        using var decided = await carol.PostAsJsonAsync(item.PrimaryAction.Url, new DecideCardRequest("Postgres outbox, Kafka later"), Json);
        decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
        var back = (await decided.Content.ReadFromJsonAsync<CardDto>(Json))!;
        back.BoardColumnId.ShouldBe(card.BoardColumnId);
        (await carol.GetFromJsonAsync<NeedsMeCountDto>("/api/needs-me/count", Json))!.Ids.ShouldNotContain(item.Id);

        using var scope = factory.Services.CreateScope();
        var reason = await scope.ServiceProvider.GetRequiredService<AppDbContext>().CardRevisions.AsNoTracking()
            .Where(r => r.CardId == card.Id && r.Kind == CardRevisionKind.Move).OrderByDescending(r => r.CreatedAt).Select(r => r.Reason)
            .FirstAsync();
        reason.ShouldBe("Decided by th235.carol: Postgres outbox, Kafka later");
    }

    [Test]
    public async Task The_fleet_group_is_for_operators_and_an_operator_can_make_one()
    {
        using var admin = As(null);
        using var erin = As("th235.erin");
        (await admin.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!.Fleet.ShouldNotBeNull();
        (await erin.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!.Fleet.ShouldBeNull();

        using var refused = await erin.PutAsJsonAsync("/api/people/th235.erin/operator", new SetOperatorRequest(true), Json);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var granted = await admin.PutAsJsonAsync("/api/people/th235.erin/operator", new SetOperatorRequest(true), Json);
        granted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await granted.Content.ReadAsStringAsync());

        var now = await erin.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json);
        (now!.IsOperator, now.Fleet is not null).ShouldBe((true, true));
    }

    [Test]
    public async Task A_team_override_needs_an_operator_and_reaches_the_viewers_teams()
    {
        using var admin = As(null);
        using var frank = As("th235.frank");
        using var refused = await frank.PutAsJsonAsync("/api/teams/th235-core/members/th235.frank",
            new TeamOverrideRequest(TeamMembership.OverrideInclude, null), Json);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using var included = await admin.PutAsJsonAsync("/api/teams/th235-core/members/th235.frank",
            new TeamOverrideRequest(TeamMembership.OverrideInclude, "new joiner"), Json);
        included.StatusCode.ShouldBe(HttpStatusCode.OK, await included.Content.ReadAsStringAsync());
        (await included.Content.ReadFromJsonAsync<TeamMemberDto>(Json))!.Effective.ShouldBeTrue();

        var me = await frank.GetFromJsonAsync<MeDto>("/api/me", Json);
        me!.Teams.ShouldContain("th235-core");
        var teams = await admin.GetFromJsonAsync<TeamsDto>("/api/teams", Json);
        teams!.Teams.Single(t => t.Key == "th235-core").Members.Single().OverrideReason.ShouldBe("new joiner");

        using var cleared = await admin.PutAsJsonAsync("/api/teams/th235-core/members/th235.frank", new TeamOverrideRequest(null, null), Json);
        cleared.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await frank.GetFromJsonAsync<MeDto>("/api/me", Json))!.Teams.ShouldNotContain("th235-core");
    }

    [Test]
    public async Task A_github_sign_in_acts_as_the_person_and_a_repository_scoped_one_gets_only_its_review_gates()
    {
        var board = await SeedBoardAsync("th235 sign-in board");
        using var scope = factory.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var monitored = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<ReviewSettings>>().CurrentValue;
        var (previous, previousMonitored) = (settings.Auth.Mode, monitored.Auth.Mode);
        try
        {
            settings.Auth.Mode = monitored.Auth.Mode = ReviewAuthModes.GitHub;

            // An instance-wide sign-in (allow-listed, or repo checks off) reaches the fleet API as the person.
            using var hana = SignedIn(scope, settings, "th235.hana", repository: null);
            (await hana.GetFromJsonAsync<MeDto>("/api/me", Json))!.Login.ShouldBe("th235.hana");
            using var create = await hana.PostAsJsonAsync($"/api/boards/{board.Id}/cards", new CreateCardRequest(null, "Signed-in card"), Json);
            create.StatusCode.ShouldBe(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
            var card = (await create.Content.ReadFromJsonAsync<CardDto>(Json))!;
            (card.OwnerLogin, card.CreatedByLogin).ShouldBe(("th235.hana", "th235.hana"));
            var needsDecision = board.Columns.Single(c => c.CardStatus == CardStatus.NeedsDecision);
            using var move = await hana.PatchAsJsonAsync($"/api/cards/{card.Id}",
                new MoveCardRequest(needsDecision.Id, card.ConcurrencyToken, "Which region first?"), Json);
            move.StatusCode.ShouldBe(HttpStatusCode.OK, await move.Content.ReadAsStringAsync());
            (await hana.GetFromJsonAsync<NeedsMeDto>("/api/needs-me", Json))!.Items.ShouldContain(i => i.Id == $"card:{card.Id:D}");
            var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking()
                .SingleAsync(u => u.UserName == "th235.hana");
            row.IdentitySource.ShouldBe("code-host sign-in");

            // A repository-scoped sign-in reaches its own Needs me (review gates only), never fleet data.
            using var ivan = SignedIn(scope, settings, "th235.ivan", repository: "lumen/payments-api");
            (await ivan.GetFromJsonAsync<MeDto>("/api/me", Json))!.Login.ShouldBe("th235.ivan");
            var narrow = (await ivan.GetFromJsonAsync<NeedsMeDto>("/api/needs-me?lens=everyone", Json))!;
            narrow.Fleet.ShouldBeNull();
            narrow.Items.ShouldAllBe(i => i.Source == "ReviewGate");
            (await ivan.GetAsync("/api/needs-me/count")).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await ivan.GetAsync($"/api/cards?boardId={board.Id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await ivan.PostAsJsonAsync($"/api/needs-me/cards/{card.Id}/decide", new DecideCardRequest("EU"), Json))
                .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            settings.Auth.Mode = previous;
            monitored.Auth.Mode = previousMonitored;
        }
    }

    /// <summary>A client with a GitHub sign-in cookie: instance-wide when <paramref name="repository"/> is null.</summary>
    private HttpClient SignedIn(IServiceScope scope, ReviewSettings settings, string login, string? repository)
    {
        var cookie = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(ReviewViewer.AuthScheme);
        List<Claim> claims = [new(ClaimTypes.Name, login), new(ReviewViewer.IssuerClaim, settings.Auth.Issuer().AbsoluteUri)];
        claims.Add(repository is null ? new Claim(ReviewViewer.AllReposClaim, "true") : new Claim(ReviewViewer.RepoClaim, repository));
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, ReviewViewer.AuthScheme)), ReviewViewer.AuthScheme);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{cookie.Cookie.Name}={cookie.TicketDataFormat.Protect(ticket)}");
        return client;
    }

    private async Task<BoardDetailDto> SeedBoardAsync(string name)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"th235 {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            LocalRepositoryPath = Path.Combine(Path.GetTempPath(), $"antiphon-th235-{Guid.NewGuid():N}"),
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return await scope.ServiceProvider.GetRequiredService<BoardService>().CreateAsync(new CreateBoardRequest(project.Id, name), default);
    }

    [Test]
    public async Task GH289_a_person_edits_their_profile_an_operator_edits_a_bot_and_a_sign_in_keeps_the_chosen_name()
    {
        using var admin = As(null);
        using var gina = As("th289.gina-lee");
        using var hal = As("th289.hal");
        (await gina.GetFromJsonAsync<MeDto>("/api/me", Json)).ShouldNotBeNull();
        (await hal.GetFromJsonAsync<MeDto>("/api/me", Json)).ShouldNotBeNull();

        // Seen once, the profile shows initials of the login and nothing chosen; the person may edit it.
        var seen = await gina.GetFromJsonAsync<PersonProfileDto>("/api/people/th289.gina-lee", Json);
        (seen!.Known, seen.ShortAlias, seen.ChosenAlias, seen.AvatarIcon, seen.CanEdit, seen.Email).ShouldBe((true, "TGL", (string?)null, (string?)null, true, (string?)null));
        seen.Identities.Select(i => $"{i.Kind}:{i.Handle}").ShouldContain("code-host:@th289.gina-lee");
        (await hal.GetFromJsonAsync<PersonProfileDto>("/api/people/th289.gina-lee", Json))!.CanEdit.ShouldBeFalse();

        using var saved = await gina.PutAsJsonAsync("/api/people/th289.gina-lee/profile", new PersonProfileUpdate(" Gina Lee ", "GL", "Cat"), Json);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var mine = await saved.Content.ReadFromJsonAsync<PersonProfileDto>(Json);
        (mine!.DisplayName, mine.ShortAlias, mine.ChosenAlias, mine.AvatarIcon).ShouldBe(("Gina Lee", "GL", "GL", "cat"));
        var listed = (await admin.GetFromJsonAsync<List<PersonDto>>("/api/people", Json))!.Single(p => p.Login == "th289.gina-lee");
        (listed.DisplayName, listed.ShortAlias, listed.AvatarIcon).ShouldBe(("Gina Lee", "GL", "cat"));

        // A sign-in that reports another name keeps the chosen one.
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ITeamHomeStore>();
            (await store.EnsureUserAsync(new PersonSeen(Guid.NewGuid(), "th289.gina-lee", "G. Lee (GitHub)", "github", DateTime.UtcNow), CancellationToken.None))
                .DisplayName.ShouldBe("Gina Lee");
        }

        // Someone else may not edit it; a bad alias or icon is refused.
        using var foreign = await hal.PutAsJsonAsync("/api/people/th289.gina-lee/profile", new PersonProfileUpdate("Hacked", null, null), Json);
        foreign.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var longAlias = await hal.PutAsJsonAsync("/api/people/th289.hal/profile", new PersonProfileUpdate(null, "HALX", null), Json);
        longAlias.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        using var spaced = await hal.PutAsJsonAsync("/api/people/th289.hal/profile", new PersonProfileUpdate(null, "H L", null), Json);
        spaced.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        using var unknownIcon = await hal.PutAsJsonAsync("/api/people/th289.hal/profile", new PersonProfileUpdate(null, null, "unicorn-rainbow"), Json);
        unknownIcon.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        // An operator sets a service account's alias and icon, even before the bot was ever seen.
        using var bot = await admin.PutAsJsonAsync("/api/people/th289-reviewer%5Bbot%5D/profile", new PersonProfileUpdate("Review Bot", "RB", "robot"), Json);
        bot.StatusCode.ShouldBe(HttpStatusCode.OK, await bot.Content.ReadAsStringAsync());
        var botProfile = await hal.GetFromJsonAsync<PersonProfileDto>("/api/people/th289-reviewer%5Bbot%5D", Json);
        (botProfile!.Known, botProfile.DisplayName, botProfile.ShortAlias, botProfile.AvatarIcon, botProfile.CanEdit).ShouldBe((true, "Review Bot", "RB", "robot", false));

        // Clearing the choices goes back to initials, and the next sign-in fills the name again.
        using var cleared = await gina.PutAsJsonAsync("/api/people/th289.gina-lee/profile", new PersonProfileUpdate(null, "", null), Json);
        var back = await cleared.Content.ReadFromJsonAsync<PersonProfileDto>(Json);
        (back!.DisplayName, back.ShortAlias, back.ChosenAlias, back.AvatarIcon).ShouldBe(((string?)null, "TGL", (string?)null, (string?)null));
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ITeamHomeStore>();
            (await store.EnsureUserAsync(new PersonSeen(Guid.NewGuid(), "th289.gina-lee", "G. Lee (GitHub)", "github", DateTime.UtcNow), CancellationToken.None))
                .DisplayName.ShouldBe("G. Lee (GitHub)");
        }

        // A login seen only in review data still has a profile (initials, nothing stored).
        var stranger = await hal.GetFromJsonAsync<PersonProfileDto>("/api/people/th289.never-seen", Json);
        (stranger!.Known, stranger.ShortAlias, stranger.Reviewing.Count, stranger.PrsWaiting.Count).ShouldBe((false, "TNS", 0, 0));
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
