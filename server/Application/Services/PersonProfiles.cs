using System.Globalization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>GitHub #289: a person's identity on one system (the code host, a chat workspace).</summary>
public sealed record PersonIdentityDto(string Kind, string Provider, string Handle, string? Url);

/// <summary>GitHub #289: an open gate on a person's profile: one they review, or one on their pull request.</summary>
public sealed record PersonGateDto(Guid RunId, Guid GateId, ReviewGateKind Kind, string Repo, int? PrNumber, string Title, string? Url,
    string? AssigneeLogin, string? TeamKey, int AgeWorkingMinutes, int SlaWorkingMinutes, string SlaState);

/// <summary>
/// GitHub #289: a person's profile, for the avatar's hover card and <c>/people/{login}</c>. <c>Known</c> is false for a login seen only in
/// review data (no <c>Users</c> row yet); <c>Email</c> is null while it is the placeholder; <c>Reviewing</c> (gates assigned to the person)
/// and <c>PrsWaiting</c> (open gates on the person's PRs) list the open gates the viewer may see.
/// </summary>
public sealed record PersonProfileDto(string Login, string? DisplayName, string ShortAlias, string? ChosenAlias, string? AvatarIcon, bool Known,
    bool IsOperator, string? Email, IReadOnlyList<string> Teams, string? IdentitySource, DateTime? LastSeenAt, string? TimeZone,
    IReadOnlyList<PersonIdentityDto> Identities, IReadOnlyList<PersonGateDto> Reviewing, IReadOnlyList<PersonGateDto> PrsWaiting, bool CanEdit);

/// <summary>GitHub #289: <c>PUT /api/people/{login}/profile</c>: each field replaces the stored one; null or blank clears it.</summary>
public sealed record PersonProfileUpdate(string? DisplayName, string? ShortAlias, string? AvatarIcon);

/// <summary>GitHub #289: the avatar's alias and icons, shared by the profile service and its tests (the client mirrors both).</summary>
public static class PersonAvatars
{
    public const int MaxAlias = 3;
    public const int MaxDisplayName = 100;

    /// <summary>The icon keys a person may choose (the client draws each). The full cartoon set of GitHub #290 replaces this list.</summary>
    public static readonly IReadOnlyList<string> Icons =
    [
        "robot", "tool", "rocket", "bolt", "bug", "cat", "dog", "coffee", "star", "tree", "leaf", "flame", "anchor", "bell", "book", "camera",
        "cloud", "compass", "crown", "diamond", "feather", "fish", "flask", "gift", "world", "heart", "key", "moon", "music", "palette", "plane",
        "puzzle", "shield", "sun", "umbrella", "plant", "cactus", "mushroom", "pizza", "apple", "carrot", "bike", "car", "sailboat", "ghost",
        "alien", "butterfly", "paw", "snowflake", "mountain",
    ];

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

/// <summary>GitHub #289: reads and edits people's profiles (display name, short alias, avatar icon).</summary>
public sealed class PersonProfileService(
    ITeamHomeStore store,
    PersonDirectory directory,
    ICurrentUser user,
    IAskStore asks,
    IAskChatStore chat,
    ReviewService reviews,
    TimeProvider time,
    ILogger<PersonProfileService> logger)
{
    public async Task<PersonProfileDto> GetAsync(string login, CancellationToken ct)
    {
        var name = Login(login);
        var row = await store.FindUserAsync(name, ct);
        var teams = await directory.TeamsOfAsync(row?.UserName ?? name, ct);
        var preference = await asks.FindPreferenceAsync(row?.UserName ?? name, ct);
        var identities = new List<PersonIdentityDto> { new("code-host", "github", "@" + (row?.UserName ?? name), $"https://github.com/{row?.UserName ?? name}") };
        identities.AddRange((await chat.ListActiveLinksAsync([row?.UserName ?? name], ct)).Where(l => l.Enabled)
            .Select(l => new PersonIdentityDto("chat", l.Provider, l.DisplayName ?? l.ProviderUserId, null))
            .DistinctBy(i => (i.Provider, i.Handle)));
        var (reviewing, waiting) = await GatesAsync(row?.UserName ?? name, ct);
        var email = row is null || row.Email.EndsWith("@users.antiphon.local", StringComparison.OrdinalIgnoreCase) ? null : row.Email;
        return new PersonProfileDto(row?.UserName ?? name, row?.DisplayName, row?.ShortAlias ?? PersonAvatars.DefaultAlias(row?.DisplayName, name),
            row?.ShortAlias, row?.AvatarIcon, row is not null, (row?.IsOperator ?? false) || directory.IsConfiguredOperator(name), email, teams,
            row?.IdentitySource, row?.LastSeenAt, preference?.TimeZone, identities, reviewing, waiting, CanEdit(name));
    }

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
        if (icon is not null && !PersonAvatars.Icons.Contains(icon))
            throw new ValidationException(nameof(update.AvatarIcon), $"Unknown icon '{icon}'.");
        await store.SaveProfileAsync(new PersonProfileChange(PersonDirectory.IdFor(name), name, displayName, alias, icon, time.GetUtcNow().UtcDateTime), ct);
        directory.Invalidate();
        logger.LogInformation("Profile of {Login} changed by {Actor}", name, user.UserName);
        return await GetAsync(name, ct);
    }

    private bool CanEdit(string login) => string.Equals(user.UserName, login, StringComparison.OrdinalIgnoreCase) || user.IsOperator;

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
