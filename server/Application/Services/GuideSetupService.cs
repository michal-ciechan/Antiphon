using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #244: the home page's first-day Set up checklist for the signed-in person (docs/features/017-team-home/design.md "The Set up
/// checklist"). Four items, each ticked from what Antiphon already knows and linked to its guide:
/// <list type="number">
/// <item>a repo followed: for a sign-in that sees every repo, any repo Antiphon follows; otherwise one of the person's own repos
/// (<see cref="GuidesDto.YourRepos"/>) that Antiphon follows;</item>
/// <item>its own flows: one of those repos has declared flows;</item>
/// <item>notifications on: a browser push subscription, or a linked chat account that receives asks;</item>
/// <item>a BYOA key made: any key the person made, even one since revoked or expired.</item>
/// </list>
/// The person may hide it; the dismissal is stored per person (<see cref="PersonSetting"/>) and the page hides it once every item is done.
/// </summary>
public sealed class GuideSetupService(GuidesService guides, ITeamHomeStore teamHome, IAskChatStore chats, IByoaKeyStore keys, TimeProvider time)
{
    public async Task<GuideSetupDto> GetAsync(ReviewViewer viewer, string baseUrl, CancellationToken ct)
    {
        var list = await guides.ListAsync(viewer, baseUrl, ct);
        var followed = list.CanSeeRepos
            ? list.Repos.Select(r => (r.Repo, r.Flows)).ToList()
            : list.YourRepos.Where(r => r.Followed).Select(r => (r.Repo, r.Flows)).ToList();
        var items = new List<GuideSetupItemDto>
        {
            RepoItem(followed, list.CanSeeRepos, list.YourRepos.Count),
            FlowsItem(followed),
            await NotificationsItemAsync(viewer.Login, ct),
            await ByoaItemAsync(viewer.Login, ct),
        };
        var setting = await teamHome.FindPersonSettingAsync(viewer.Login, ct);
        return new GuideSetupDto(items, setting?.SetupDismissedAt is not null);
    }

    public async Task<GuideSetupDto> SetDismissedAsync(ReviewViewer viewer, GuideSetupRequest request, string baseUrl, CancellationToken ct)
    {
        if (request.Dismissed is not { } dismissed)
            throw new ValidationException("dismissed", "Say whether the checklist is dismissed (true) or shown (false).");
        var now = time.GetUtcNow().UtcDateTime;
        await teamHome.SetSetupDismissedAsync(viewer.Login, dismissed ? now : null, now, ct);
        return await GetAsync(viewer, baseUrl, ct);
    }

    private static GuideSetupItemDto RepoItem(List<(string Repo, string Flows)> followed, bool fleet, int yours)
    {
        const string title = "A repo followed";
        if (followed.Count > 0)
            return new(GuideSetupItems.Repo, title, true,
                followed.Count == 1 ? $"Antiphon follows {followed[0].Repo}." : $"Antiphon follows {followed.Count} {(fleet ? "repos" : "of your repos")}.",
                "/guides/add-a-repo");
        var detail = fleet ? "Antiphon follows no repo yet."
            : yours > 0 ? "Antiphon follows none of the repos you can push to yet."
            : "Antiphon found no repo you can push to: add one, or sign in again after you are given push access.";
        return new(GuideSetupItems.Repo, title, false, detail, "/guides/add-a-repo");
    }

    private static GuideSetupItemDto FlowsItem(List<(string Repo, string Flows)> followed)
    {
        const string title = "Its own flows";
        if (followed.FirstOrDefault(r => r.Flows == GuideFlowStates.Declared) is { Repo: not null } declared)
            return new(GuideSetupItems.Flows, title, true, $"{declared.Repo} has its own flows.", "/guides/flows");
        if (followed.Count == 0)
            return new(GuideSetupItems.Flows, title, false, "Follow a repo first; then describe how its changes move.", "/guides/flows");
        var first = followed[0].Repo;
        return new(GuideSetupItems.Flows, title, false,
            followed.Count == 1 ? $"{first} uses the built-in flow (build, code review, merge)." : "Your repos use the built-in flow (build, code review, merge).",
            $"/guides/flows?repo={Uri.EscapeDataString(first)}");
    }

    private async Task<GuideSetupItemDto> NotificationsItemAsync(string login, CancellationToken ct)
    {
        const string title = "Notifications on";
        var push = await teamHome.HasPushSubscriptionAsync(login, ct);
        var chat = (await chats.ListLinksAsync(login, includeRevoked: false, ct)).FirstOrDefault(l => l.Enabled);
        var detail = (push, chat) switch
        {
            (true, not null) => $"Browser push is on, and asks go to {Provider(chat.Provider)}.",
            (true, null) => "Browser push is on.",
            (false, not null) => $"Asks go to {Provider(chat.Provider)}.",
            _ => "No browser push and no linked chat yet.",
        };
        return new(GuideSetupItems.Notifications, title, push || chat is not null, detail, "/guides/notifications");
    }

    private async Task<GuideSetupItemDto> ByoaItemAsync(string login, CancellationToken ct)
    {
        const string title = "A BYOA key made";
        var owner = login.Length <= ByoaKey.LoginMaxLength ? login : login[..ByoaKey.LoginMaxLength];
        var count = (await keys.ListKeysAsync(owner, ct)).Count;
        return new(GuideSetupItems.Byoa, title, count > 0,
            count switch
            {
                0 => "No key yet: one lets your own coding agent act in Antiphon for you.",
                1 => "You made a BYOA key.",
                _ => $"You made {count} BYOA keys.",
            },
            "/guides/agents-and-runners");
    }

    private static string Provider(string provider) => provider switch
    {
        "slack" => "Slack",
        "telegram" => "Telegram",
        _ => provider,
    };
}
