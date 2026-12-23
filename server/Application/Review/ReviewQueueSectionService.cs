using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #281: one section of the runs list and the review queue, as the viewer sees it. <c>Key</c> is the built-in's own key (<c>me</c>,
/// <c>teams</c>, <c>anyone</c>, <c>rest</c>), <c>s:&lt;name&gt;</c> for a configured section or <c>my:&lt;name&gt;</c> for the viewer's own
/// (names lower-cased). <c>Collapsed</c> and <c>Hidden</c> are the section's defaults; the viewer's choices are in
/// <see cref="ReviewQueueSectionsDto.State"/>. <c>Source</c> is <c>built-in</c>, <c>instance</c>, <c>org:&lt;org&gt;</c>,
/// <c>team:&lt;org/team&gt;</c> or <c>mine</c>.
/// </summary>
public sealed record ReviewQueueSectionDto(string Key, string Name, string? Query, string? BuiltIn, int Order, bool Collapsed, bool Hidden,
    bool Repeat, string Source);

/// <summary>
/// GitHub #281: a viewer's choice for one section (or one team's section, key <c>team:&lt;org/team&gt;</c>); null keeps the default.
/// GitHub #344: <c>Ignored</c> is what the section does with the pull requests the viewer ignores: <c>hide</c> (null, the default),
/// <c>show</c> (dimmed, marked) or <c>only</c>.
/// </summary>
public sealed record ReviewQueueSectionStateDto(bool? Collapsed = null, bool? Hidden = null, string? Ignored = null)
{
    public const string HideIgnored = "hide";
    public const string ShowIgnored = "show";
    public const string OnlyIgnored = "only";

    public static readonly IReadOnlyList<string> IgnoredModes = [HideIgnored, ShowIgnored, OnlyIgnored];
}

/// <summary>GitHub #281: <c>GET /api/review-queue-sections</c>: the viewer's sections in order and what they collapsed or hid.</summary>
public sealed record ReviewQueueSectionsDto(IReadOnlyList<ReviewQueueSectionDto> Sections, IReadOnlyDictionary<string, ReviewQueueSectionStateDto> State);

/// <summary>
/// GitHub #281: <c>PUT /api/review-queue-sections</c>: the viewer's own sections and their collapsed and hidden choices. Either may be left
/// out to keep what is stored.
/// </summary>
public sealed record ReviewQueueSectionPreferencesUpdate(
    IReadOnlyList<ReviewQueueSectionSettings>? Personal = null, IReadOnlyDictionary<string, ReviewQueueSectionStateDto>? State = null);

/// <summary>
/// GitHub #281: the runs list's and review queue's sections. The built-in ones (waiting for me, one per team of the viewer's, waiting for
/// anyone, everything else) are always there; <c>Review:Policy:QueueSections</c> and the viewer's org and team layers add sections or
/// change a built-in one (layered like the #280 filters), and the viewer adds their own. Each run is tagged with the sections its query
/// matches; the list places it in the first, or every <c>repeat</c> one, and only runs no section took reach the built-in ones.
/// </summary>
public sealed class ReviewQueueSectionService(
    IOptions<ReviewPolicySettings> policy,
    ReviewViewer viewer,
    IReviewUserPreferenceStore preferences,
    TimeProvider time,
    ReviewRunQueryService queries,
    IReviewPolicyStore? layers = null,
    ILogger<ReviewQueueSectionService>? logger = null,
    Layers.IReviewBundlePolicies? bundles = null)
{
    public const int MaxPersonal = 30;
    public const string Mine = "mine";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly IReadOnlyList<ReviewQueueSectionDto> BuiltInDefaults =
    [
        // GitHub #361: what the viewer must do: their own PRs that need them, and gates asked of them for themselves.
        new("me", "Mine: waiting for me", null, "me", 10, false, false, false, "built-in"),
        // GitHub #288: the viewer's own PRs that wait on someone else (author:@me, waiting on a person), apart from what they can review.
        new("my-prs", "Mine: waiting for approval", null, "my-prs", 20, false, false, false, "built-in"),
        new("teams", "Waiting for my teams", null, "teams", 30, false, false, false, "built-in"),
        // GitHub #285: owner teams the viewer is not in (one section each, collapsed), the rest split by state, and evals apart.
        new("other-teams", "Waiting for other teams", null, "other-teams", 35, true, false, false, "built-in"),
        // GitHub #361: runs waiting on a person that nobody owns: no owner team, or an author still unresolved behind a service account.
        new("anyone", "Unauthored or unowned", null, "anyone", 40, false, false, false, "built-in"),
        new("fixes", "Awaiting fixes", null, "fixes", 70, true, false, false, "built-in"),
        new("running", "Running", null, "running", 72, true, false, false, "built-in"),
        new("queued", "Queued", null, "queued", 74, true, false, false, "built-in"),
        new("failed", "Failed", null, "failed", 76, false, false, false, "built-in"),
        new("evals", "Evals and dry runs", null, "evals", 90, true, false, false, "built-in"),
        new("rest", "Everything else", null, "rest", 100, true, false, false, "built-in"),
        new("finished", "Finished", null, "finished", 110, true, false, false, "built-in"),
    ];

    public async Task<ReviewQueueSectionsDto> GetAsync(CancellationToken ct)
    {
        var stored = Stored((await preferences.FindAsync(Login(), ct))?.QueueSections);
        return new(await SectionsAsync(stored, ct), stored.State);
    }

    /// <summary>Saves the viewer's own sections and choices; a section that would not work is a 400 naming it.</summary>
    public async Task<ReviewQueueSectionsDto> SetAsync(ReviewQueueSectionPreferencesUpdate update, CancellationToken ct)
    {
        var current = Stored((await preferences.FindAsync(Login(), ct))?.QueueSections);
        var personal = update.Personal?.Select(s => new ReviewQueueSectionSettings
        {
            Name = s?.Name?.Trim() ?? "", Query = s?.Query?.Trim(), BuiltIn = s?.BuiltIn, Order = s?.Order, Collapsed = s?.Collapsed,
            Hidden = s?.Hidden, Repeat = s?.Repeat ?? false,
        }).ToList() ?? current.Personal;
        if (personal.Count > MaxPersonal)
            throw new BadRequestException($"At most {MaxPersonal} sections of your own.", ReviewRunQueryService.InvalidQueryCode);
        if (ReviewPolicySettingsValidator.QueueSectionProblems("personal", personal, personal: true).FirstOrDefault() is { } problem)
            throw new BadRequestException(problem, ReviewRunQueryService.InvalidQueryCode);
        if (update.State?.FirstOrDefault(entry => entry.Value?.Ignored is { } mode && !ReviewQueueSectionStateDto.IgnoredModes.Contains(mode)) is
            { Key: { } badKey } bad)
            throw new BadRequestException($"Section '{badKey}': ignored '{bad.Value!.Ignored}' is not {string.Join(", ", ReviewQueueSectionStateDto.IgnoredModes)}.",
                ReviewRunQueryService.InvalidQueryCode);
        // GitHub #344: hide is the default, so it is not stored.
        var state = update.State is null ? current.State
            : update.State.Select(entry => KeyValuePair.Create(entry.Key,
                    entry.Value is { Ignored: ReviewQueueSectionStateDto.HideIgnored } value ? value with { Ignored = null } : entry.Value))
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Key) && entry.Key.Length <= 200
                    && (entry.Value?.Collapsed is not null || entry.Value?.Hidden is not null || entry.Value?.Ignored is not null))
                .Take(200).ToDictionary(entry => entry.Key.Trim().ToLowerInvariant(), entry => entry.Value!, StringComparer.OrdinalIgnoreCase);
        var document = new StoredSections(personal, state);
        var text = personal.Count == 0 && state.Count == 0 ? null : JsonSerializer.Serialize(document, Json);
        await preferences.SetQueueSectionsAsync(Login(), text, time.GetUtcNow().UtcDateTime, ct);
        return new(await SectionsAsync(document, ct), document.State);
    }

    /// <summary>
    /// The sections in order: the built-in ones as configured, the configured ones, then the viewer's own (a viewer without a login has
    /// none). Ties keep that order.
    /// </summary>
    public async Task<IReadOnlyList<ReviewQueueSectionDto>> SectionsAsync(CancellationToken ct) =>
        await SectionsAsync(string.IsNullOrWhiteSpace(viewer.Login) ? StoredSections.Empty
            : Stored((await preferences.FindAsync(Login(), ct))?.QueueSections), ct);

    /// <summary>
    /// The tagger for the list endpoints: each run gets the keys of the configured and own sections whose query it matches, in section
    /// order. Null when the viewer has no such section, so no run carries an empty list.
    /// </summary>
    public async Task<Action<ReviewRunSummaryDto>?> TaggerAsync(CancellationToken ct) =>
        Tagger(await SectionsAsync(ct), ct) is { } tagger ? await tagger : null;

    /// <summary>GitHub #281, <c>groupBy=sections</c>: tags the runs and places them in the viewer's sections, with the viewer's choices.</summary>
    public async Task<IReadOnlyList<ReviewRunGroupDto>> GroupAsync(IReadOnlyList<ReviewRunSummaryDto> runs, CancellationToken ct, string? query = null)
    {
        var stored = string.IsNullOrWhiteSpace(viewer.Login) ? StoredSections.Empty : Stored((await preferences.FindAsync(Login(), ct))?.QueueSections);
        var sections = await SectionsAsync(stored, ct);
        if (Tagger(sections, ct) is { } tagger)
        {
            var tag = await tagger;
            foreach (var run in runs)
                tag(run);
        }

        return ReviewRunSections.Group(runs, sections, stored.State, viewer.Login, viewer.Teams, ReviewRunSections.NamesIgnored(query));
    }

    private Task<Action<ReviewRunSummaryDto>>? Tagger(IReadOnlyList<ReviewQueueSectionDto> sections, CancellationToken ct)
    {
        var custom = sections.Where(s => s.BuiltIn is null && s.Query is not null).ToList();
        return custom.Count == 0 ? null : TaggerFor(custom, ct);
    }

    private async Task<Action<ReviewRunSummaryDto>> TaggerFor(IReadOnlyList<ReviewQueueSectionDto> custom, CancellationToken ct)
    {
        var matchers = await queries.MatchersAsync(custom.Select(s => s.Query!).ToList(), ct);
        return run => run.Sections = custom.Where((_, i) => matchers[i](run)).Select(s => s.Key).ToList();
    }

    private async Task<IReadOnlyList<ReviewQueueSectionDto>> SectionsAsync(StoredSections stored, CancellationToken ct)
    {
        var sections = BuiltInDefaults.ToList();
        var configured = await ReviewViewerLayerRows.CollectAsync<ReviewQueueSectionSettings>(policy.Value.QueueSections, "queueSections", viewer,
            layers, (source, section) => ReviewPolicySettingsValidator.QueueSectionProblems(source, [section]).FirstOrDefault(), logger, ct,
            (earlier, later) => later.BuiltIn is not null && earlier.BuiltIn == later.BuiltIn, bundles);
        foreach (var (row, source) in configured)
        {
            if (row.BuiltIn is { } builtIn)
            {
                var index = sections.FindIndex(s => s.BuiltIn == builtIn);
                var defaults = sections[index];
                sections[index] = defaults with
                {
                    Name = row.Name.Trim(), Order = row.Order ?? defaults.Order, Collapsed = row.Collapsed ?? defaults.Collapsed,
                    Hidden = row.Hidden ?? defaults.Hidden, Source = source,
                };
            }
            else
            {
                sections.Add(Custom("s:", row, source));
            }
        }

        sections.AddRange(stored.Personal.Select(row => Custom("my:", row, Mine)));
        return sections.Select((section, index) => (section, index)).OrderBy(s => s.section.Order).ThenBy(s => s.index).Select(s => s.section).ToList();
    }

    private static ReviewQueueSectionDto Custom(string prefix, ReviewQueueSectionSettings row, string source) =>
        new(prefix + row.Name.Trim().ToLowerInvariant(), row.Name.Trim(), row.Query!.Trim(), null, row.Order ?? ReviewQueueSectionSettings.DefaultOrder,
            row.Collapsed ?? false, row.Hidden ?? false, row.Repeat, source);

    private StoredSections Stored(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return StoredSections.Empty;
        try
        {
            var stored = JsonSerializer.Deserialize<StoredSections>(json, Json);
            return new StoredSections(stored?.Personal ?? [],
                new Dictionary<string, ReviewQueueSectionStateDto>(stored?.State ?? [], StringComparer.OrdinalIgnoreCase));
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "The queue sections of {Login} do not read; they are ignored", Login());
            return StoredSections.Empty;
        }
    }

    // The same row the other preferences use (ReviewPreferenceService).
    private string Login() => string.IsNullOrWhiteSpace(viewer.Login)
        ? throw new BadRequestException("Preferences need a signed-in review viewer.")
        : viewer.Login.Length > 200 ? viewer.Login[..200] : viewer.Login;

    private sealed record StoredSections(List<ReviewQueueSectionSettings> Personal, Dictionary<string, ReviewQueueSectionStateDto> State)
    {
        public static StoredSections Empty => new([], new(StringComparer.OrdinalIgnoreCase));
    }
}

/// <summary>
/// GitHub #281: places runs in sections, as the runs list does (client/src/features/review/runs/runSectionModel.ts, which this mirrors).
/// The configured and own sections come first, in order: a run goes to the first whose query it matches (its tags) and stops there,
/// unless that section repeats. A run no section took goes to a built-in one (GitHub #226, #285), the first that fits of: evals and dry runs
/// (an eval case run or a dry run: no live section shows them), waiting for me (a gate assigned or addressed to the viewer, or their own PR
/// waiting on its author), failed, finished (merged, closed or skipped), then for a run that waits on a person: one section per team of the
/// viewer's that owns the change, else one per owner team (the viewer is not in it), else waiting for anyone (no owner team); else awaiting
/// fixes (waits on its author), running, queued, or everything else. A hidden section keeps its runs: hiding it hides them.
/// </summary>
/// <summary>GitHub #361: the gate ask reasons (AskService.GateAsk) that name a person for themselves; a team member, the starter or a widened ask is not personal.</summary>
public static class ReviewGateAskReasons
{
    public const string Assigned = "assigned to the gate";
    public const string CodeOwner = "code owner";

    public static bool IsPersonal(string? reason) =>
        string.Equals(reason, Assigned, StringComparison.Ordinal) || string.Equals(reason, CodeOwner, StringComparison.Ordinal);
}

public static class ReviewRunSections
{
    private static readonly ReviewRunStatus[] Finished = [ReviewRunStatus.Merged, ReviewRunStatus.Closed, ReviewRunStatus.SkippedBudget, ReviewRunStatus.Failed];
    private static readonly ReviewRunStatus[] Done = [ReviewRunStatus.Merged, ReviewRunStatus.Closed, ReviewRunStatus.SkippedBudget];

    /// <summary>GitHub #344: the query names <c>ignored:</c>, so it decides which ignored pull requests are listed (sections then show them).</summary>
    public static bool NamesIgnored(string? query) =>
        query is not null && System.Text.RegularExpressions.Regex.IsMatch(query, @"(^|[\s(-])ignored:", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static IReadOnlyList<ReviewRunGroupDto> Group(IReadOnlyList<ReviewRunSummaryDto> runs, IReadOnlyList<ReviewQueueSectionDto> sections,
        IReadOnlyDictionary<string, ReviewQueueSectionStateDto> state, string login, IReadOnlyList<string> viewerTeams, bool queryNamesIgnored = false)
    {
        var custom = sections.Where(s => s.BuiltIn is null).ToList();
        var ignoredIds = runs.Where(r => r.IgnoredByMe).Select(r => r.Id).ToHashSet();
        var placed = custom.ToDictionary(s => s.Key, _ => new List<Guid>());
        var simple = ReviewQueueSectionSettings.BuiltIns.Where(b => b is not ("teams" or "other-teams")).ToDictionary(b => b, _ => new List<Guid>());
        var teams = new SortedDictionary<string, (string Team, List<Guid> Runs)>(StringComparer.Ordinal);
        var otherTeams = new SortedDictionary<string, (string Team, List<Guid> Runs)>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            var taken = false;
            foreach (var section in custom.Where(s => run.Sections?.Contains(s.Key) == true))
            {
                placed[section.Key].Add(run.Id);
                if (!section.Repeat)
                {
                    taken = true;
                    break;
                }
            }

            if (taken)
                continue;
            if (BuiltInOf(run, login) is { } builtIn)
            {
                simple[builtIn].Add(run.Id);
                continue;
            }

            // GitHub #361: a run nobody owns (no owner team and no gate team, or its author unresolved) is "Unauthored or unowned".
            if (Unowned(run))
            {
                simple["anyone"].Add(run.Id);
                continue;
            }

            // GitHub #361: the gate's team first (the team its ask went to), else the owner teams.
            var gateTeam = run.OpenGate?.TeamKey is { Length: > 0 } key0 ? key0 : null;
            var owners = gateTeam is not null ? [gateTeam] : run.Subject.Owners.Where(o => o.Kind == "Team").Select(o => o.Name).ToList();
            var known = gateTeam is not null && run.ViewerTeams is { } listed ? listed.Where(t => TeamMatches(gateTeam, t) || TeamMatches(t, gateTeam)).Select(_ => gateTeam).Take(1).ToList()
                : run.ViewerTeams;
            var mine = known ?? (viewerTeams.Count > 0 ? owners.Where(o => viewerTeams.Any(t => TeamMatches(o, t))).ToList() : owners);

            // GitHub #285: a run waiting on an owner team the viewer is not in goes under that team's name, not "Waiting for anyone".
            foreach (var owner in mine.Count > 0 ? mine : owners)
            {
                var into = mine.Count > 0 ? teams : otherTeams;
                var key = owner.TrimStart('@').ToLowerInvariant();
                if (!into.TryGetValue(key, out var group))
                    into[key] = group = (owner, []);
                group.Runs.Add(run.Id);
            }
        }

        var groups = new List<ReviewRunGroupDto>();
        foreach (var section in sections)
        {
            switch (section.BuiltIn)
            {
                case null:
                    groups.Add(Of(section, section.Key, section.Name, "section", null, placed[section.Key]));
                    break;
                case "teams":
                    foreach (var (key, (team, ids)) in teams)
                        groups.Add(Of(section, "team:" + key, $"Waiting for {team}", "team", team, ids));
                    break;
                case "other-teams":
                    foreach (var (key, (team, ids)) in otherTeams)
                        groups.Add(Of(section, "other-team:" + key, $"Waiting for {team}", "other-team", team, ids));
                    break;
                case { } builtIn:
                    groups.Add(Of(section, builtIn, section.Name, builtIn, null, simple.GetValueOrDefault(builtIn) ?? []));
                    break;
            }
        }

        return groups;

        ReviewRunGroupDto Of(ReviewQueueSectionDto section, string key, string name, string kind, string? team, List<Guid> ids)
        {
            var choice = state.GetValueOrDefault(key) ?? (key != section.Key ? state.GetValueOrDefault(section.Key) : null);
            // GitHub #344: the viewer's ignored pull requests leave the section (hide), stay in it (show) or are all it lists (only).
            var mode = choice?.Ignored ?? (queryNamesIgnored ? ReviewQueueSectionStateDto.ShowIgnored : ReviewQueueSectionStateDto.HideIgnored);
            var ignored = ids.Count(id => ignoredIds.Contains(id));
            var shown = mode switch
            {
                ReviewQueueSectionStateDto.ShowIgnored => ids,
                ReviewQueueSectionStateDto.OnlyIgnored => ids.Where(ignoredIds.Contains).ToList(),
                _ => ids.Where(id => !ignoredIds.Contains(id)).ToList(),
            };
            return new(key, name, kind, team, section.Order, choice?.Collapsed ?? section.Collapsed, choice?.Hidden ?? section.Hidden, shown)
            {
                IgnoredMode = mode, Ignored = ignored,
            };
        }
    }

    /// <summary>A team owner (<c>@org/platform</c>) matches a viewer team written <c>org/platform</c>, <c>@org/platform</c> or <c>platform</c>.</summary>
    public static bool TeamMatches(string owner, string viewerTeam) =>
        Same(owner, viewerTeam) || Same(owner.TrimStart('@').Split('/')[^1], viewerTeam);

    /// <summary>
    /// The built-in section a run takes before the team sections (GitHub #226, #285), or null when it waits on a person: evals, me, failed,
    /// finished; a run that does not wait on a person goes to awaiting fixes, running, queued or everything else.
    /// </summary>
    private static string? BuiltInOf(ReviewRunSummaryDto run, string login)
    {
        if (ReviewRunQuery.RunKind(run) != "live")
            return "evals";
        if (ForMe(run, login))
            return "me";
        if (run.Status == ReviewRunStatus.Failed)
            return "failed";
        if (Done.Contains(run.Status))
            return "finished";
        if (WaitsOnHuman(run))
            return Same(run.Subject.AuthorLogin, login) ? "my-prs" : null;
        return run.Status switch
        {
            ReviewRunStatus.AwaitingFixes => "fixes",
            ReviewRunStatus.Running => "running",
            ReviewRunStatus.Queued => "queued",
            _ when run.WaitingOn == ReviewWaitingOn.Author => "fixes",
            _ => "rest",
        };
    }

    private static bool WaitsOnHuman(ReviewRunSummaryDto run) =>
        !Finished.Contains(run.Status) && (run.Status == ReviewRunStatus.AtGate || run.WaitingOn == ReviewWaitingOn.Humans || run.OpenGate is not null);

    /// <summary>
    /// GitHub #226/#361: "Mine: waiting for me": a gate assigned to the viewer or asking them for themselves (a named code owner), or the
    /// viewer's own PR (its resolved author, #346) that needs them: waiting on its author or awaiting fixes, a failed required check, or
    /// behind with no round queued. A team member's ask or the starter fallback is not personal: the team or unowned section shows it.
    /// </summary>
    public static bool ForMe(ReviewRunSummaryDto run, string login)
    {
        if (Finished.Contains(run.Status) || string.IsNullOrWhiteSpace(login))
            return false;
        if (run.OpenGate is { } gate && (Same(gate.AssigneeLogin, login) || gate.AddressedPersonally.Any(to => Same(to, login))))
            return true;
        if (!Same(run.Subject.AuthorLogin, login))
            return false;
        return run.WaitingOn == ReviewWaitingOn.Author || run.Status == ReviewRunStatus.AwaitingFixes
            || string.Equals(run.CurrentChecks?.State, "failed", StringComparison.OrdinalIgnoreCase)
            || (run.BehindHeadSha is not null && run.PendingRound is null && run.Status != ReviewRunStatus.Running && run.Status != ReviewRunStatus.Queued);
    }

    /// <summary>GitHub #361: nobody owns the run: its author is unresolved behind a service account, or no owner team (nor gate team) resolved.</summary>
    public static bool Unowned(ReviewRunSummaryDto run) =>
        string.Equals(run.Subject.AuthorResolvedBy, ReviewAuthorResolution.Unknown, StringComparison.OrdinalIgnoreCase)
        || (run.Subject.Owners.All(o => o.Kind != "Team") && string.IsNullOrWhiteSpace(run.OpenGate?.TeamKey));

    private static bool Same(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && string.Equals(a.TrimStart('@'), b.TrimStart('@'), StringComparison.OrdinalIgnoreCase);
}
