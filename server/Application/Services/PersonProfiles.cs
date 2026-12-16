using System.Globalization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>GitHub #289: a person's identity on one system (the code host, a chat workspace).</summary>
public sealed record PersonIdentityDto(string Kind, string Provider, string Handle, string? Url);

/// <summary>GitHub #289: an open gate on a person's profile: one they review, or one on their pull request.</summary>
public sealed record PersonGateDto(Guid RunId, Guid GateId, ReviewGateKind Kind, string Repo, int? PrNumber, string Title, string? Url,
    string? AssigneeLogin, string? TeamKey, int AgeWorkingMinutes, int SlaWorkingMinutes, string SlaState);

/// <summary>
/// GitHub #289: a person's profile, for the avatar's hover card and <c>/people/{login}</c>. <c>Known</c> is false for a login seen only in
/// review data (no <c>Users</c> row yet); <c>Email</c> is null while it is the placeholder; <c>Reviewing</c> (gates assigned to the person)
/// and <c>PrsWaiting</c> (open gates on the person's PRs) list the open gates the viewer may see. GitHub #290: <c>Avatar</c> is what the
/// avatar shows; <c>PendingUploadUrl</c> is an upload waiting for an operator (the person and operators only).
/// </summary>
public sealed record PersonProfileDto(string Login, string? DisplayName, string ShortAlias, string? ChosenAlias, string? AvatarIcon, bool Known,
    bool IsOperator, string? Email, IReadOnlyList<string> Teams, string? IdentitySource, DateTime? LastSeenAt, string? TimeZone,
    IReadOnlyList<PersonIdentityDto> Identities, IReadOnlyList<PersonGateDto> Reviewing, IReadOnlyList<PersonGateDto> PrsWaiting, bool CanEdit,
    PersonAvatarDto? Avatar = null, string? PendingUploadUrl = null);

/// <summary>
/// GitHub #289: <c>PUT /api/people/{login}/profile</c>: each field replaces the stored one; null or blank clears it. GitHub #290:
/// <c>AvatarKind</c> is what the avatar shows: <c>icon</c> (<c>AvatarIcon</c>), <c>alias</c> or <c>upload</c> (the approved picture
/// stays); null means <c>icon</c> when an icon is given, else <c>alias</c>.
/// </summary>
public sealed record PersonProfileUpdate(string? DisplayName, string? ShortAlias, string? AvatarIcon, string? AvatarKind = null);

/// <summary>GitHub #290: an icon operators keep out of the random pick and the picker.</summary>
public sealed record AvatarReservationDto(string Key, string? Note, string ReservedBy, DateTime ReservedAt);

/// <summary>GitHub #290: <c>PUT /api/avatars/icons/{key}/reservation</c>.</summary>
public sealed record AvatarReservationRequest(string? Note);

/// <summary>GitHub #290: <c>GET /api/avatars</c>: the icon set, the reserved icons and the instance's avatar settings.</summary>
public sealed record AvatarConfigDto(string Style, bool UploadsNeedApproval, int MaxUploadBytes, int MaxUploadPixels, string ServiceAccountIcon,
    IReadOnlyList<AvatarIconDto> Icons, IReadOnlyList<AvatarReservationDto> Reserved);

/// <summary>GitHub #290: an uploaded picture in the operators' list.</summary>
public sealed record AvatarUploadDto(string Login, string Status, int Size, string UploadedBy, DateTime UploadedAt, string Url);

/// <summary>GitHub #289: the avatar's alias and icons, shared by the profile service and its tests (the client mirrors both).</summary>
public static partial class PersonAvatars
{
    public const int MaxAlias = 3;
    public const int MaxDisplayName = 100;

    /// <summary>
    /// A bot or service login (<c>*[bot]</c>, a <c>bot</c> word, a delegate, the release train), as the client's <c>isServiceLogin</c>:
    /// it gets <c>People:Avatars:ServiceAccountIcon</c> on first sight.
    /// </summary>
    public static bool IsServiceLogin(string login)
    {
        var l = login.ToLowerInvariant();
        return l.EndsWith("[bot]", StringComparison.Ordinal) || ServiceWord().IsMatch(l) || l.Contains("delegate", StringComparison.Ordinal)
            || l == "release-train";
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(^|[-_.])bot($|[-_.])")]
    private static partial System.Text.RegularExpressions.Regex ServiceWord();

    /// <summary>
    /// Initials of the display name or login, up to 3: the first letter of each word (split on spaces, dots, dashes and underscores; a
    /// trailing <c>[bot]</c> and a leading <c>@</c> dropped), or the first two letters of a single word. Upper case.
    /// </summary>
    public static string DefaultAlias(string? displayName, string login)
    {
        var name = string.IsNullOrWhiteSpace(displayName) ? login : displayName;
        name = name.Trim().TrimStart('@');
        if (name.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase))
            name = name[..^5];
        var words = name.Split([' ', '.', '-', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetterOrDigit).ToArray())).Where(w => w.Length > 0).ToList();
        var alias = words.Count switch
        {
            0 => "?",
            1 => words[0].Length > 1 ? words[0][..2] : words[0],
            _ => string.Concat(words.Take(MaxAlias).Select(w => w[0])),
        };
        return alias.ToUpperInvariant();
    }

    /// <summary>
    /// CARD-2517 D-4: a bot or service login: a GitHub app (<c>name[bot]</c>), a <c>bot</c> word (<c>ci-bot</c>, <c>my.bot</c>), an
    /// <c>svc-</c> account, one of Antiphon's delegates or the release train; case and surrounding spaces ignored. The client's
    /// <c>isServiceLogin</c> (avatars.ts: the robot avatar, and the GitHub #287 "a bot can't approve for a team" code-owner rule) is
    /// the same rule; both are tested against <c>client/src/shared/people/serviceLoginCases.json</c>.
    /// </summary>
    public static bool IsServiceAccount(string login)
    {
        var value = login.Trim();
        return value.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)
            || BotWord.IsMatch(value)
            || value.StartsWith("svc-", StringComparison.OrdinalIgnoreCase)
            || value.Contains("delegate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "release-train", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Regex BotWord = new("(^|[-_.])bot($|[-_.])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>An alias is 1 to 3 characters (as people see them: an emoji is one), without spaces.</summary>
    public static bool ValidAlias(string alias) =>
        new StringInfo(alias).LengthInTextElements is >= 1 and <= MaxAlias && !alias.Any(char.IsWhiteSpace);
}

/// <summary>
/// GitHub #290: gives people their avatar icon. On first sight (the first sign-in) a person gets the hash fallback they were already shown
/// when no teammate has it, else a random icon no teammate (people in the same teams) has, never a reserved one, while any is left; a
/// service login gets <c>People:Avatars:ServiceAccountIcon</c>. After a team sync or a membership override, people whose icon was assigned
/// at random and is shared with a teammate get another one.
/// </summary>
public sealed class AvatarAssigner(ITeamHomeStore store, IOptions<PeopleAvatarSettings> settings, ILogger<AvatarAssigner> logger)
{
    /// <summary>Assigns an icon when the person has none (source never set). Returns the icon, or null when nothing was assigned.</summary>
    public async Task<string?> AssignIfUnsetAsync(User person, CancellationToken ct)
    {
        if (person.AvatarSource is not null)
            return null;
        var icon = await PickAsync(person.UserName, ct);
        return await store.SetAvatarAsync(person.UserName, icon, AvatarSources.Auto, null, conditional: true, onlyIf: null, ct) ? icon : null;
    }

    /// <summary>An icon for the login: the service icon for a bot, else the fallback or a random one no teammate has, never a reserved one.</summary>
    public async Task<string> PickAsync(string login, CancellationToken ct)
    {
        var service = settings.Value.ServiceAccountIcon;
        if (PersonAvatars.IsServiceLogin(login) && AvatarIconSet.Contains(service))
            return service;
        var reserved = (await store.ListAvatarReservationsAsync(ct)).Select(r => r.Key).Append(service).ToHashSet(StringComparer.Ordinal);
        var used = await TeammateIconsAsync(login, ct);
        return Pick(AvatarIconSet.All.Select(i => i.Key).ToList(), reserved, used, AvatarIconSet.FallbackFor(login), Random.Shared);
    }

    /// <summary>
    /// The fallback when it is free (neither reserved nor used), else a random free icon; when every icon is reserved or used, a random
    /// unreserved one; when every icon is reserved, the fallback.
    /// </summary>
    public static string Pick(IReadOnlyList<string> keys, IReadOnlySet<string> reserved, IReadOnlySet<string> used, string fallback, Random random)
    {
        if (!reserved.Contains(fallback) && !used.Contains(fallback))
            return fallback;
        var free = keys.Where(k => !reserved.Contains(k) && !used.Contains(k)).ToList();
        if (free.Count == 0)
            free = keys.Where(k => !reserved.Contains(k)).ToList();
        return free.Count == 0 ? fallback : free[random.Next(free.Count)];
    }

    /// <summary>
    /// GitHub #290: within every team, a randomly assigned icon another member also has moves to an icon no member of the person's teams
    /// has (the person who got it later moves; chosen icons never move). Returns how many people got another icon.
    /// </summary>
    public async Task<int> SpreadTeamsAsync(CancellationToken ct)
    {
        var users = (await store.ListUsersAsync(ct)).ToDictionary(u => u.UserName, StringComparer.OrdinalIgnoreCase);
        var memberships = (await store.ListMembershipsAsync(null, null, ct)).Where(m => m.IsEffective).ToList();
        var moved = 0;
        foreach (var team in memberships.GroupBy(m => m.TeamKey, StringComparer.OrdinalIgnoreCase))
        {
            var members = team.Select(m => users.GetValueOrDefault(m.Login)).OfType<User>().Where(u => u.AvatarIcon is not null)
                .OrderBy(u => u.AvatarSource == AvatarSources.Auto ? 1 : 0).ThenBy(u => u.CreatedAt).ToList();
            var taken = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in members)
            {
                if (taken.Add(member.AvatarIcon!) || member.AvatarSource != AvatarSources.Auto)
                    continue;
                var icon = await PickAsync(member.UserName, ct);
                if (taken.Contains(icon) || !await store.SetAvatarAsync(member.UserName, icon, AvatarSources.Auto, null, conditional: true,
                        onlyIf: AvatarSources.Auto, ct))
                    continue;
                logger.LogInformation("Avatar of {Login} moved from {Old} to {New}: a teammate in {Team} has it", member.UserName,
                    member.AvatarIcon, icon, team.Key);
                member.AvatarIcon = icon;
                taken.Add(icon);
                moved++;
            }
        }

        return moved;
    }

    private async Task<IReadOnlySet<string>> TeammateIconsAsync(string login, CancellationToken ct)
    {
        var teams = (await store.ListMembershipsAsync(null, login, ct)).Where(m => m.IsEffective).Select(m => m.TeamKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (teams.Count == 0)
            return new HashSet<string>();
        var mates = (await store.ListMembershipsAsync(null, null, ct))
            .Where(m => m.IsEffective && teams.Contains(m.TeamKey) && !string.Equals(m.Login, login, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Login).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (await store.ListUsersAsync(ct)).Where(u => mates.Contains(u.UserName) && u.AvatarIcon is not null)
            .Select(u => u.AvatarIcon!).ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>
/// GitHub #289: reads and edits people's profiles (display name, short alias, avatar). GitHub #290: avatar uploads (with optional
/// approval), reserved icons, and an operator's reset.
/// </summary>
public sealed class PersonProfileService(
    ITeamHomeStore store,
    PersonDirectory directory,
    AvatarAssigner assigner,
    ICurrentUser user,
    IAskStore asks,
    IAskChatStore chat,
    ReviewService reviews,
    IOptions<PeopleAvatarSettings> avatarSettings,
    TimeProvider time,
    ILogger<PersonProfileService> logger)
{
    public async Task<PersonProfileDto> GetAsync(string login, CancellationToken ct)
    {
        var name = Login(login);
        var row = await store.FindUserAsync(name, ct);
        var who = row?.UserName ?? name;
        var teams = await directory.TeamsOfAsync(who, ct);
        var preference = await asks.FindPreferenceAsync(who, ct);
        var identities = new List<PersonIdentityDto> { new("code-host", "github", "@" + who, $"https://github.com/{who}") };
        identities.AddRange((await chat.ListActiveLinksAsync([who], ct)).Where(l => l.Enabled)
            .Select(l => new PersonIdentityDto("chat", l.Provider, l.DisplayName ?? l.ProviderUserId, null))
            .DistinctBy(i => (i.Provider, i.Handle)));
        var (reviewing, waiting) = await GatesAsync(who, ct);
        var email = row is null || row.Email.EndsWith("@users.antiphon.local", StringComparison.OrdinalIgnoreCase) ? null : row.Email;
        string? pending = null;
        if (row is not null && CanEdit(who) && await store.FindAvatarUploadAsync(row.Id, ct) is { Status: AvatarUploadStatuses.Pending } upload)
            pending = AvatarUrl(who, upload.Sha256, pending: true);
        return new PersonProfileDto(who, row?.DisplayName, row?.ShortAlias ?? PersonAvatars.DefaultAlias(row?.DisplayName, name),
            row?.ShortAlias, row?.AvatarIcon, row is not null, (row?.IsOperator ?? false) || directory.IsConfiguredOperator(name), email, teams,
            row?.IdentitySource, row?.LastSeenAt, preference?.TimeZone, identities, reviewing, waiting, CanEdit(who),
            AvatarOf(row, who, avatarSettings.Value.ServiceAccountIcon), pending);
    }

    /// <summary>GitHub #290: what the avatar of a known person (or a login nobody stored) shows.</summary>
    public static PersonAvatarDto AvatarOf(User? row, string login, string serviceIcon) =>
        row switch
        {
            { AvatarSource: AvatarSources.Upload, AvatarUploadSha: { } sha } => new(AvatarSources.Upload, row.AvatarIcon, AvatarUrl(row.UserName, sha), row.AvatarSource),
            { AvatarSource: AvatarSources.Alias } => new(AvatarSources.Alias, null, null, row.AvatarSource),
            { AvatarIcon: { } icon } when AvatarIconSet.Contains(icon) => new("icon", icon, null, row.AvatarSource),
            _ => new("icon", PersonAvatars.IsServiceLogin(login) ? "robot" : AvatarIconSet.FallbackFor(login), null, row?.AvatarSource),
        };

    /// <summary>The person edits their own profile; an operator edits anyone's (service accounts included).</summary>
    public async Task<PersonProfileDto> SaveAsync(string login, PersonProfileUpdate update, CancellationToken ct)
    {
        var name = Login(login);
        if (!CanEdit(name))
            throw new ForbiddenException("Only the person or an operator changes a profile.");
        var displayName = Blank(update.DisplayName);
        if (displayName is { Length: > PersonAvatars.MaxDisplayName })
            throw new ValidationException(nameof(update.DisplayName), $"A display name is at most {PersonAvatars.MaxDisplayName} characters.");
        var alias = Blank(update.ShortAlias);
        if (alias is not null && !PersonAvatars.ValidAlias(alias))
            throw new ValidationException(nameof(update.ShortAlias), $"A short alias is 1 to {PersonAvatars.MaxAlias} characters, without spaces.");
        var icon = Blank(update.AvatarIcon)?.ToLowerInvariant();
        if (icon is not null && !AvatarIconSet.Contains(icon))
            throw new ValidationException(nameof(update.AvatarIcon), $"Unknown icon '{icon}'.");
        var kind = Blank(update.AvatarKind)?.ToLowerInvariant() ?? (icon is null ? AvatarSources.Alias : "icon");
        var now = time.GetUtcNow().UtcDateTime;
        var row = await store.GetOrAddUserAsync(PersonDirectory.IdFor(name), name, now, ct);
        var self = string.Equals(user.UserName, row.UserName, StringComparison.OrdinalIgnoreCase);
        PersonProfileChange change;
        switch (kind)
        {
            case "icon":
                if (icon is null)
                    throw new ValidationException(nameof(update.AvatarIcon), "Choose an icon to show one.");
                if (!user.IsOperator && icon != row.AvatarIcon && await IsReservedAsync(icon, ct))
                    throw new ValidationException(nameof(update.AvatarIcon), $"The icon '{icon}' is reserved; ask an operator.");
                // Saving the icon already shown (an alias edit, say) keeps how it was set; another icon is the editor's choice.
                var source = icon == row.AvatarIcon && row.AvatarSource is AvatarSources.Auto or AvatarSources.Admin
                    ? row.AvatarSource
                    : self ? AvatarSources.Chosen : AvatarSources.Admin;
                change = new(row.Id, row.UserName, displayName, alias, icon, source, ClearUpload: true, now);
                break;
            case AvatarSources.Alias:
                change = new(row.Id, row.UserName, displayName, alias, null, AvatarSources.Alias, ClearUpload: true, now);
                break;
            case AvatarSources.Upload:
                if (row.AvatarUploadSha is null)
                    throw new ValidationException(nameof(update.AvatarKind), "There is no approved picture to show; upload one first.");
                change = new(row.Id, row.UserName, displayName, alias, row.AvatarIcon, AvatarSources.Upload, ClearUpload: false, now);
                break;
            default:
                throw new ValidationException(nameof(update.AvatarKind), "AvatarKind is icon, alias or upload.");
        }

        await store.SaveProfileAsync(change, ct);
        directory.Invalidate();
        logger.LogInformation("Profile of {Login} changed by {Actor} (avatar {Kind})", row.UserName, user.UserName, kind);
        return await GetAsync(row.UserName, ct);
    }

    /// <summary>
    /// GitHub #290: stores an uploaded picture: a square PNG (the browser crops and scales it) within the size limits. It shows at once,
    /// unless <c>People:Avatars:UploadsNeedApproval</c> holds it for an operator (an operator's uploads never wait).
    /// </summary>
    public async Task<PersonProfileDto> UploadAsync(string login, string? contentType, byte[] content, CancellationToken ct)
    {
        var name = Login(login);
        if (!CanEdit(name))
            throw new ForbiddenException("Only the person or an operator changes a profile picture.");
        var limits = avatarSettings.Value;
        if (!string.Equals(contentType?.Split(';')[0].Trim(), "image/png", StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("contentType", "Upload the picture as image/png (the page crops and converts it).");
        if (content.Length > limits.MaxUploadBytes)
            throw new ValidationException("content", $"The picture is {content.Length} bytes; the limit is {limits.MaxUploadBytes}.");
        if (!PngHeader.TryRead(content, out var width, out var height))
            throw new ValidationException("content", "The upload is not a PNG picture.");
        if (width != height || width < 16 || width > limits.MaxUploadPixels)
            throw new ValidationException("content", $"The picture must be square, 16 to {limits.MaxUploadPixels} pixels a side ({width}x{height} given).");
        var now = time.GetUtcNow().UtcDateTime;
        var row = await store.GetOrAddUserAsync(PersonDirectory.IdFor(name), name, now, ct);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
        var approved = !limits.UploadsNeedApproval || user.IsOperator;
        await store.SaveAvatarUploadAsync(new UserAvatarUpload
        {
            UserId = row.Id, Content = content, Sha256 = sha, Size = content.Length, UploadedBy = user.UserName, UploadedAt = now,
            Status = approved ? AvatarUploadStatuses.Approved : AvatarUploadStatuses.Pending,
            ReviewedBy = approved ? user.UserName : null, ReviewedAt = approved ? now : null,
        }, ct);
        if (approved)
            await store.SetAvatarAsync(row.UserName, row.AvatarIcon, AvatarSources.Upload, sha, conditional: false, onlyIf: null, ct);
        else if (row.AvatarSource == AvatarSources.Upload)
            // A new picture waiting for approval replaces the shown one: until it is approved, the person shows their icon.
            await store.SetAvatarAsync(row.UserName, row.AvatarIcon, row.AvatarIcon is null ? AvatarSources.Alias : AvatarSources.Chosen, null,
                conditional: false, onlyIf: null, ct);
        directory.Invalidate();
        logger.LogInformation("Avatar picture of {Login} uploaded by {Actor} ({Bytes} bytes, {Status})", row.UserName, user.UserName,
            content.Length, approved ? "approved" : "pending");
        return await GetAsync(row.UserName, ct);
    }

    /// <summary>
    /// GitHub #290: the picture's bytes and hash: the approved one, or (<paramref name="pending"/>, for the person and operators) the one
    /// waiting. Null when there is none to show.
    /// </summary>
    public async Task<(byte[] Content, string Sha)?> PictureAsync(string login, bool pending, CancellationToken ct)
    {
        var row = await store.FindUserAsync(Login(login), ct);
        if (row is null || await store.FindAvatarUploadAsync(row.Id, ct) is not { } upload)
            return null;
        if (upload.Status == AvatarUploadStatuses.Approved || (pending && (CanEdit(row.UserName))))
            return (upload.Content, upload.Sha256);
        return null;
    }

    /// <summary>GitHub #290 (operators): uploads, oldest first; by default those waiting for approval.</summary>
    public async Task<IReadOnlyList<AvatarUploadDto>> UploadsAsync(string? status, CancellationToken ct)
    {
        RequireOperator();
        return (await store.ListAvatarUploadsAsync(Blank(status) ?? AvatarUploadStatuses.Pending, ct))
            .Select(u => new AvatarUploadDto(u.Login, u.Status, u.Size, u.UploadedBy, u.UploadedAt,
                AvatarUrl(u.Login, u.Sha256, pending: u.Status == AvatarUploadStatuses.Pending)))
            .ToList();
    }

    /// <summary>GitHub #290 (operators): approve the waiting picture (it shows at once) or reject it (it is deleted).</summary>
    public async Task<PersonProfileDto> ReviewUploadAsync(string login, bool approve, CancellationToken ct)
    {
        RequireOperator();
        var row = await store.FindUserAsync(Login(login), ct) ?? throw new NotFoundException("Person", login);
        var upload = await store.FindAvatarUploadAsync(row.Id, ct);
        if (upload is not { Status: AvatarUploadStatuses.Pending })
            throw new ConflictException($"@{row.UserName} has no picture waiting for approval.", "avatar_upload_not_pending");
        if (approve)
        {
            await store.ApproveAvatarUploadAsync(row.Id, user.UserName, time.GetUtcNow().UtcDateTime, ct);
            await store.SetAvatarAsync(row.UserName, row.AvatarIcon, AvatarSources.Upload, upload.Sha256, conditional: false, onlyIf: null, ct);
        }
        else
            await store.DeleteAvatarUploadAsync(row.Id, ct);

        directory.Invalidate();
        logger.LogInformation("Avatar picture of {Login} {Decision} by {Actor}", row.UserName, approve ? "approved" : "rejected", user.UserName);
        return await GetAsync(row.UserName, ct);
    }

    /// <summary>GitHub #290 (operators): drop the person's picture and choices and assign a new icon as on first sight.</summary>
    public async Task<PersonProfileDto> ResetAvatarAsync(string login, CancellationToken ct)
    {
        RequireOperator();
        var name = Login(login);
        var row = await store.GetOrAddUserAsync(PersonDirectory.IdFor(name), name, time.GetUtcNow().UtcDateTime, ct);
        await store.DeleteAvatarUploadAsync(row.Id, ct);
        var icon = await assigner.PickAsync(row.UserName, ct);
        await store.SetAvatarAsync(row.UserName, icon, AvatarSources.Auto, null, conditional: false, onlyIf: null, ct);
        directory.Invalidate();
        logger.LogInformation("Avatar of {Login} reset to {Icon} by {Actor}", row.UserName, icon, user.UserName);
        return await GetAsync(row.UserName, ct);
    }

    /// <summary>GitHub #290: the icon set, reserved icons and the instance's avatar settings.</summary>
    public async Task<AvatarConfigDto> ConfigAsync(CancellationToken ct)
    {
        var s = avatarSettings.Value;
        var reserved = (await store.ListAvatarReservationsAsync(ct)).Select(r => new AvatarReservationDto(r.Key, r.Note, r.ReservedBy, r.ReservedAt));
        return new AvatarConfigDto(s.EffectiveStyle, s.UploadsNeedApproval, s.MaxUploadBytes, s.MaxUploadPixels, s.ServiceAccountIcon,
            AvatarIconSet.All, reserved.ToList());
    }

    /// <summary>GitHub #290 (operators): keep an icon out of the random pick and the picker (or change its note).</summary>
    public async Task<AvatarReservationDto> ReserveAsync(string key, string? note, CancellationToken ct)
    {
        RequireOperator();
        var icon = key.Trim().ToLowerInvariant();
        if (!AvatarIconSet.Contains(icon))
            throw new ValidationException(nameof(key), $"Unknown icon '{icon}'.");
        var trimmed = Blank(note);
        if (trimmed is { Length: > 200 })
            throw new ValidationException(nameof(note), "A note is at most 200 characters.");
        var row = await store.ReserveAvatarIconAsync(new AvatarIconReservation
        {
            Key = icon, Note = trimmed, ReservedBy = user.UserName, ReservedAt = time.GetUtcNow().UtcDateTime,
        }, ct);
        return new AvatarReservationDto(row.Key, row.Note, row.ReservedBy, row.ReservedAt);
    }

    public async Task UnreserveAsync(string key, CancellationToken ct)
    {
        RequireOperator();
        if (!await store.UnreserveAvatarIconAsync(key.Trim().ToLowerInvariant(), ct))
            throw new NotFoundException("Avatar icon reservation", key);
    }

    /// <summary>The URL of a person's picture; the hash in it changes with the picture, so it may be cached for good.</summary>
    public static string AvatarUrl(string login, string sha, bool pending = false) =>
        $"/api/people/{Uri.EscapeDataString(login)}/avatar?v={sha[..12]}{(pending ? "&pending=true" : "")}";

    private async Task<bool> IsReservedAsync(string icon, CancellationToken ct) =>
        icon == avatarSettings.Value.ServiceAccountIcon || (await store.ListAvatarReservationsAsync(ct)).Any(r => r.Key == icon);

    private bool CanEdit(string login) => string.Equals(user.UserName, login, StringComparison.OrdinalIgnoreCase) || user.IsOperator;

    private void RequireOperator()
    {
        if (!user.IsOperator)
            throw new ForbiddenException("This needs an operator.");
    }

    private async Task<(IReadOnlyList<PersonGateDto> Reviewing, IReadOnlyList<PersonGateDto> Waiting)> GatesAsync(string login, CancellationToken ct)
    {
        try
        {
            var items = (await reviews.GetQueueAsync("All", null, ct)).Items;
            return (items.Where(i => string.Equals(i.Gate.AssigneeLogin, login, StringComparison.OrdinalIgnoreCase)).Select(Gate).ToList(),
                items.Where(i => string.Equals(i.Run.Subject.AuthorLogin, login, StringComparison.OrdinalIgnoreCase)).Select(Gate).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the open gates for {Login}'s profile", login);
            return ([], []);
        }
    }

    private static PersonGateDto Gate(QueueItemDto i) => new(i.Run.Id, i.Gate.Id, i.Gate.Kind, i.Run.Subject.Repo, i.Run.Subject.PrNumber,
        i.Run.Subject.Title, i.Run.Subject.Url, i.Gate.AssigneeLogin, i.Gate.TeamKey, i.AgeWorkingMinutes, i.SlaWorkingMinutes, i.SlaState);

    private static string Login(string login)
    {
        var name = login.Trim().TrimStart('@');
        if (name.Length is 0 or > 100)
            throw new ValidationException("login", "A login is 1 to 100 characters.");
        return name;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
