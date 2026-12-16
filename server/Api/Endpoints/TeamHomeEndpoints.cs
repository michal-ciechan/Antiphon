using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Notifications;
using Antiphon.Server.Infrastructure.Orchestration;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #235: the team home's API (docs/features/017-team-home/design.md): who I am, what needs me (with the decide action
/// for a NeedsDecision card), teams synced from GitHub with manual overrides, people and their operator flag, and Web Push
/// subscriptions. Changing teams or operators needs an operator.
/// </summary>
public static class TeamHomeEndpoints
{
    public static void MapTeamHomeEndpoints(this WebApplication app)
    {
        // A repository-scoped sign-in (repo grants, not instance-wide) reaches only review routes. The personal routes
        // below are admitted for it too: they return the person's own data, and Needs me keeps such a viewer to its
        // repository-filtered review gates (NeedsMeService). Everything else here is fleet data and stays instance-wide.
        app.MapGet("/api/me", (ICurrentUser user, ReviewViewer viewer) =>
            Results.Ok(new MeDto(user.UserName, viewer.DisplayName, user.IsOperator, viewer.Teams,
                user.UserId == PersonDirectory.AdminId))).WithTags("Team home").WithMetadata(new RepositoryReviewEndpoint());

        var needs = app.MapGroup("/api/needs-me").WithTags("Team home");
        needs.MapGet("/", async (string? lens, HttpContext http, NeedsMeService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.GetAsync(lens, ct));
        }).WithMetadata(new RepositoryReviewEndpoint());
        needs.MapGet("/count", async (HttpContext http, NeedsMeService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.CountAsync(ct));
        }).WithMetadata(new RepositoryReviewEndpoint());
        needs.MapPost("/cards/{id:guid}/decide", async (Guid id, DecideCardRequest request, NeedsMeService service, CancellationToken ct) =>
            Results.Ok(await service.DecideCardAsync(id, request, ct)));

        var teams = app.MapGroup("/api/teams").WithTags("Team home");
        teams.MapGet("/", async (ITeamHomeStore store, TeamSyncHostedService sync, CancellationToken ct) =>
        {
            var all = await store.ListTeamsAsync(ct);
            var memberships = await store.ListMembershipsAsync(null, null, ct);
            var byTeam = memberships.ToLookup(m => m.TeamKey, StringComparer.OrdinalIgnoreCase);
            var status = sync.Status;
            return Results.Ok(new TeamsDto(
                all.Select(t => new TeamDto(t.Key, t.Name, t.Organization, t.ParentKey, t.Source, t.Active, t.SyncedAt,
                    byTeam[t.Key].Select(m => new TeamMemberDto(m.Login, m.Role, m.Synced, m.Override, m.OverrideBy, m.OverrideReason,
                        m.IsEffective)).ToList())).ToList(),
                status.Organization, status.LastSyncAt, status.LastError, status.NextSyncAt));
        });
        teams.MapPost("/sync", async (ICurrentUser user, TeamSyncHostedService sync, CancellationToken ct) =>
        {
            RequireOperator(user);
            var result = await sync.SyncOnceAsync(ct)
                ?? throw new ValidationException("TeamHome:TeamSync:Organization", "No GitHub organisation is configured for team sync.");
            return Results.Ok(result);
        });
        teams.MapPut("/{key}/members/{login}", async (string key, string login, TeamOverrideRequest request, ICurrentUser user,
            ITeamHomeStore store, PersonDirectory directory, AvatarAssigner assigner, TimeProvider time, CancellationToken ct) =>
        {
            RequireOperator(user);
            var value = request.Override?.Trim();
            if (value is not (null or "" or TeamMembership.OverrideInclude or TeamMembership.OverrideExclude))
                throw new ValidationException(nameof(request.Override), "Override is Include, Exclude or null.");
            var row = await store.SetOverrideAsync(key, login, string.IsNullOrEmpty(value) ? null : value, user.UserName,
                request.Reason?.Trim(), time.GetUtcNow().UtcDateTime, ct);
            // GitHub #290: a new member with a teammate's random icon gets another.
            await assigner.SpreadTeamsAsync(ct);
            directory.Invalidate();
            return Results.Ok(new TeamMemberDto(row.Login, row.Role, row.Synced, row.Override, row.OverrideBy, row.OverrideReason,
                row.IsEffective));
        });

        var people = app.MapGroup("/api/people").WithTags("Team home");
        people.MapGet("/", async (ITeamHomeStore store, PersonDirectory directory, IOptions<PeopleAvatarSettings> avatars, CancellationToken ct) =>
            Results.Ok((await store.ListUsersAsync(ct)).Select(u => new PersonDto(u.UserName, u.DisplayName,
                u.IsOperator || directory.IsConfiguredOperator(u.UserName), u.IdentitySource, u.LastSeenAt,
                u.ShortAlias ?? PersonAvatars.DefaultAlias(u.DisplayName, u.UserName), u.AvatarIcon,
                PersonProfileService.AvatarOf(u, u.UserName, avatars.Value.ServiceAccountIcon)))
                .ToList()));
        // GitHub #289: a person's profile (the avatar's hover card and /people/{login}), and its edit by the person or an operator.
        people.MapGet("/{login}", async (string login, PersonProfileService profiles, CancellationToken ct) =>
            Results.Ok(await profiles.GetAsync(login, ct)));
        people.MapPut("/{login}/profile", async (string login, PersonProfileUpdate update, PersonProfileService profiles, CancellationToken ct) =>
            Results.Ok(await profiles.SaveAsync(login, update, ct)));
        // GitHub #290: an uploaded picture (a square PNG the page cropped): the person or an operator; it may wait for an operator.
        people.MapPut("/{login}/avatar", async (string login, HttpRequest request, PersonProfileService profiles,
            IOptions<PeopleAvatarSettings> settings, CancellationToken ct) =>
        {
            var max = settings.Value.MaxUploadBytes;
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while (buffer.Length <= max && (read = await request.Body.ReadAsync(chunk, ct)) > 0)
                buffer.Write(chunk, 0, read);
            return Results.Ok(await profiles.UploadAsync(login, request.ContentType, buffer.ToArray(), ct));
        });
        people.MapGet("/{login}/avatar", async (string login, bool? pending, string? v, HttpContext http, PersonProfileService profiles,
            CancellationToken ct) =>
        {
            if (await profiles.PictureAsync(login, pending == true, ct) is not { } picture)
                return Results.NotFound();
            // The URL carries the picture's hash, so a matching request may be cached for good; others revalidate.
            http.Response.Headers.CacheControl = v is not null && picture.Sha.StartsWith(v, StringComparison.Ordinal) && pending != true
                ? "private, max-age=31536000, immutable"
                : "private, no-cache";
            http.Response.Headers.ETag = $"\"{picture.Sha}\"";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(picture.Content, "image/png");
        });
        people.MapPost("/{login}/avatar/approve", async (string login, PersonProfileService profiles, CancellationToken ct) =>
            Results.Ok(await profiles.ReviewUploadAsync(login, approve: true, ct)));
        people.MapPost("/{login}/avatar/reject", async (string login, PersonProfileService profiles, CancellationToken ct) =>
            Results.Ok(await profiles.ReviewUploadAsync(login, approve: false, ct)));
        people.MapPost("/{login}/avatar/reset", async (string login, PersonProfileService profiles, CancellationToken ct) =>
            Results.Ok(await profiles.ResetAvatarAsync(login, ct)));

        // GitHub #290: the avatar icon set and settings, the uploads waiting for approval, and reserved icons (operators).
        var avatars = app.MapGroup("/api/avatars").WithTags("Team home");
        avatars.MapGet("/", async (PersonProfileService profiles, CancellationToken ct) => Results.Ok(await profiles.ConfigAsync(ct)));
        avatars.MapGet("/uploads", async (string? status, PersonProfileService profiles, CancellationToken ct) =>
            Results.Ok(await profiles.UploadsAsync(status, ct)));
        avatars.MapPut("/icons/{key}/reservation", async (string key, AvatarReservationRequest request, PersonProfileService profiles,
            CancellationToken ct) => Results.Ok(await profiles.ReserveAsync(key, request.Note, ct)));
        avatars.MapDelete("/icons/{key}/reservation", async (string key, PersonProfileService profiles, CancellationToken ct) =>
        {
            await profiles.UnreserveAsync(key, ct);
            return Results.NoContent();
        });
        people.MapPut("/{login}/operator", async (string login, SetOperatorRequest request, ICurrentUser user, ITeamHomeStore store,
            PersonDirectory directory, CancellationToken ct) =>
        {
            RequireOperator(user);
            if (!await store.SetOperatorAsync(login, request.IsOperator, ct))
                throw new NotFoundException("Person", login);
            directory.Invalidate();
            return Results.NoContent();
        });

        var push = app.MapGroup("/api/push").WithTags("Team home").WithMetadata(new RepositoryReviewEndpoint());
        push.MapGet("/config", (IOptions<Antiphon.Server.Application.Settings.TeamHomeSettings> settings, WebPushKeys keys) =>
            Results.Ok(settings.Value.Push.Enabled ? new PushConfigDto(true, keys.PublicKey) : new PushConfigDto(false, null)));
        push.MapPost("/subscriptions", async (PushSubscribeRequest request, HttpContext http, ReviewViewer viewer, ITeamHomeStore store,
            TimeProvider time, CancellationToken ct) =>
        {
            if (!Uri.TryCreate(request.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps
                || request.Endpoint.Length > 2000)
                throw new ValidationException(nameof(request.Endpoint), "A push endpoint is an https URL of at most 2000 characters.");
            if (string.IsNullOrWhiteSpace(request.P256dh) || string.IsNullOrWhiteSpace(request.Auth))
                throw new ValidationException(nameof(request.P256dh), "A push subscription needs its p256dh and auth keys.");
            var agent = http.Request.Headers.UserAgent.ToString();
            await store.UpsertPushSubscriptionAsync(new PushSubscription
            {
                Id = Guid.NewGuid(), Login = viewer.Login, Endpoint = request.Endpoint, P256dh = request.P256dh, Auth = request.Auth,
                UserAgent = agent.Length > 500 ? agent[..500] : agent, CreatedAt = time.GetUtcNow().UtcDateTime,
            }, ct);
            return Results.NoContent();
        });
        push.MapPost("/subscriptions/remove", async (PushUnsubscribeRequest request, ReviewViewer viewer, ITeamHomeStore store,
            CancellationToken ct) =>
        {
            await store.RemovePushSubscriptionAsync(request.Endpoint, viewer.Login, ct);
            return Results.NoContent();
        });
    }

    private static void RequireOperator(ICurrentUser user)
    {
        if (!user.IsOperator)
            throw new ForbiddenException("Only an operator can change teams or operators.");
    }
}
