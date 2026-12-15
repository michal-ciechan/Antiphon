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

/// <summary>GitHub #281: a viewer's choice for one section (or one team's section, key <c>team:&lt;org/team&gt;</c>); null keeps the default.</summary>
public sealed record ReviewQueueSectionStateDto(bool? Collapsed = null, bool? Hidden = null);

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
    ILogger<ReviewQueueSectionService>? logger = null)
{
    public const int MaxPersonal = 30;
    public const string Mine = "mine";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly IReadOnlyList<ReviewQueueSectionDto> BuiltInDefaults =
    [
        new("me", "Waiting for me", null, "me", 10, false, false, false, "built-in"),
        new("teams", "Waiting for my teams", null, "teams", 30, false, false, false, "built-in"),
        new("anyone", "Waiting for anyone", null, "anyone", 40, false, false, false, "built-in"),
        new("rest", "Everything else", null, "rest", 100, true, false, false, "built-in"),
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
        var state = update.State is null ? current.State
            : update.State.Where(entry => !string.IsNullOrWhiteSpace(entry.Key) && entry.Key.Length <= 200
                    && (entry.Value?.Collapsed is not null || entry.Value?.Hidden is not null))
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
    public async Task<IReadOnlyList<ReviewRunGroupDto>> GroupAsync(IReadOnlyList<ReviewRunSummaryDto> runs, CancellationToken ct)
    {
        var stored = string.IsNullOrWhiteSpace(viewer.Login) ? StoredSections.Empty : Stored((await preferences.FindAsync(Login(), ct))?.QueueSections);
        var sections = await SectionsAsync(stored, ct);
        if (Tagger(sections, ct) is { } tagger)
        {
            var tag = await tagger;
            foreach (var run in runs)
                tag(run);
        }

        return ReviewRunSections.Group(runs, sections, stored.State, viewer.Login, viewer.Teams);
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
            (earlier, later) => later.BuiltIn is not null && earlier.BuiltIn == later.BuiltIn);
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
/// unless that section repeats. A run no section took goes to a built-in one (GitHub #226): waiting for me (a gate assigned or addressed to
/// the viewer, or their own PR waiting on its author), one per team of the viewer's that owns the change and waits on a person, waiting for
/// anyone (waits on a person, no team of theirs), or everything else. A hidden section keeps its runs: hiding it hides them.
/// </summary>
public static class ReviewRunSections
{
    private static readonly ReviewRunStatus[] Finished = [ReviewRunStatus.Merged, ReviewRunStatus.Closed, ReviewRunStatus.SkippedBudget, ReviewRunStatus.Failed];

    public static IReadOnlyList<ReviewRunGroupDto> Group(IReadOnlyList<ReviewRunSummaryDto> runs, IReadOnlyList<ReviewQueueSectionDto> sections,
        IReadOnlyDictionary<string, ReviewQueueSectionStateDto> state, string login, IReadOnlyList<string> viewerTeams)
    {
        var custom = sections.Where(s => s.BuiltIn is null).ToList();
        var placed = custom.ToDictionary(s => s.Key, _ => new List<Guid>());
        var me = new List<Guid>();
        var anyone = new List<Guid>();
        var rest = new List<Guid>();
        var teams = new SortedDictionary<string, (string Team, List<Guid> Runs)>(StringComparer.Ordinal);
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
            if (ForMe(run, login))
            {
                me.Add(run.Id);
                continue;
            }

            if (!WaitsOnHuman(run))
            {
                rest.Add(run.Id);
                continue;
            }

            var owners = run.Subject.Owners.Where(o => o.Kind == "Team").Select(o => o.Name).ToList();
            var mine = run.ViewerTeams ?? (viewerTeams.Count > 0 ? owners.Where(o => viewerTeams.Any(t => TeamMatches(o, t))).ToList() : owners);
            if (mine.Count == 0)
            {
                anyone.Add(run.Id);
                continue;
            }

            foreach (var owner in mine)
            {
                var key = owner.TrimStart('@').ToLowerInvariant();
                if (!teams.TryGetValue(key, out var group))
                    teams[key] = group = (owner, []);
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
                case "me":
                    groups.Add(Of(section, "me", section.Name, "me", null, me));
                    break;
                case "anyone":
                    groups.Add(Of(section, "anyone", section.Name, "anyone", null, anyone));
                    break;
                case "rest":
                    groups.Add(Of(section, "rest", section.Name, "rest", null, rest));
                    break;
                default:
                    foreach (var (key, (team, ids)) in teams)
                        groups.Add(Of(section, "team:" + key, $"Waiting for {team}", "team", team, ids));
                    break;
            }
        }

        return groups;

        ReviewRunGroupDto Of(ReviewQueueSectionDto section, string key, string name, string kind, string? team, List<Guid> ids)
        {
            var choice = state.GetValueOrDefault(key) ?? (key != section.Key ? state.GetValueOrDefault(section.Key) : null);
            return new(key, name, kind, team, section.Order, choice?.Collapsed ?? section.Collapsed, choice?.Hidden ?? section.Hidden, ids);
        }
    }

    /// <summary>A team owner (<c>@org/platform</c>) matches a viewer team written <c>org/platform</c>, <c>@org/platform</c> or <c>platform</c>.</summary>
    public static bool TeamMatches(string owner, string viewerTeam) =>
        Same(owner, viewerTeam) || Same(owner.TrimStart('@').Split('/')[^1], viewerTeam);

    private static bool WaitsOnHuman(ReviewRunSummaryDto run) =>
        !Finished.Contains(run.Status) && (run.Status == ReviewRunStatus.AtGate || run.WaitingOn == ReviewWaitingOn.Humans || run.OpenGate is not null);

    private static bool ForMe(ReviewRunSummaryDto run, string login)
    {
        if (Finished.Contains(run.Status))
            return false;
        if (run.OpenGate is { } gate && (Same(gate.AssigneeLogin, login) || gate.AddressedTo.Any(to => Same(to, login))))
            return true;
        return run.WaitingOn == ReviewWaitingOn.Author && Same(run.Subject.AuthorLogin, login);
    }

    private static bool Same(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && string.Equals(a.TrimStart('@'), b.TrimStart('@'), StringComparison.OrdinalIgnoreCase);
}
