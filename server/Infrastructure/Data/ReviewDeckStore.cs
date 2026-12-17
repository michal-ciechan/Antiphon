using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// GitHub #217: the <c>ReviewDecks</c> table. GitHub #218 follow-up: a deck whose story and hunks JSON together exceed
/// <see cref="PartThresholdChars"/> is stored in <c>ReviewDeckParts</c> instead of one blob per column: the story without its slides, one
/// part per slide, the hunks JSON without its hunks, and one part per file's hunks. Listings never read either; <see cref="FindAsync"/>
/// assembles the whole deck for the Deck tab, the standalone page and the download.
/// </summary>
public sealed class ReviewDeckStore(AppDbContext db) : IReviewDeckStore
{
    /// <summary>Above this many characters of story plus hunks JSON a deck is stored in parts.</summary>
    public const int PartThresholdChars = 256 * 1024;

    public async Task AddAsync(ReviewDeck deck, CancellationToken ct)
    {
        var (story, hunks) = (deck.StoryJson, deck.HunksJson);
        var parts = story.Length + hunks.Length > PartThresholdChars ? Parts(deck.Id, story, hunks) : null;
        if (parts is not null)
        {
            deck.StoredInParts = true;
            deck.StoryJson = "";
            deck.HunksJson = "";
            db.ReviewDeckParts.AddRange(parts);
        }

        db.ReviewDecks.Add(deck);
        await db.SaveChangesAsync(ct);
        if (parts is not null)
        {
            // The caller keeps the whole deck; the row stays as stored.
            db.Entry(deck).State = EntityState.Detached;
            foreach (var part in parts)
                db.Entry(part).State = EntityState.Detached;
            (deck.StoryJson, deck.HunksJson) = (story, hunks);
        }
    }

    public async Task<ReviewDeck?> FindAsync(Guid id, CancellationToken ct)
    {
        var deck = await db.ReviewDecks.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (deck is not { StoredInParts: true })
            return deck;
        var parts = await db.ReviewDeckParts.AsNoTracking().Where(p => p.DeckId == id).OrderBy(p => p.Ordinal).ToListAsync(ct);
        deck.StoryJson = Assemble(parts, "story", "slide/", "slides");
        deck.HunksJson = Assemble(parts, "hunks", "hunks/", "hunks");
        return deck;
    }

    // A run pins its provider identity. Only two legacy runs can match by name alone.
    private IQueryable<ReviewRun> SameRepository(Guid runId) =>
        db.ReviewRuns.Where(r => db.ReviewRuns.Any(source =>
            source.Id == runId && source.Subject.Host == r.Subject.Host &&
            source.Subject.ProviderRepositoryKey == r.Subject.ProviderRepositoryKey &&
            (source.Subject.ProviderRepositoryKey != null || source.Subject.Repo.ToLower() == r.Subject.Repo.ToLower())));

    // Lookup and listing use the same spelling and identity. A stored member with a
    // run ID is already pinned, so its PR's history remains accessible from that run.
    private IQueryable<ReviewDeck> PrDecks(Guid runId, string repo, int? prNumber, bool includeMemberships = false)
    {
        var name = repo.ToLowerInvariant();
        var sameRepo = SameRepository(runId);
        var samePr = sameRepo.Where(r => r.Subject.PrNumber == prNumber).Select(r => r.Id);
        return db.ReviewDecks.AsNoTracking()
            .Where(d => d.RunId == runId || prNumber != null && (
                d.Repo.ToLower() == name && d.PrNumber == prNumber && samePr.Contains(d.RunId)
                || includeMemberships && db.ReviewDeckMembers.Any(m => m.DeckId == d.Id && m.PrNumber == prNumber
                    && (m.RunId != null ? samePr.Contains(m.RunId.Value)
                        : m.Repo.ToLower() == name && sameRepo.Any(r => r.Id == d.RunId)))));
    }

    public async Task<IReadOnlyList<ReviewDeckHeader>> ListAsync(Guid runId, string repo, int? prNumber, CancellationToken ct) =>
        await Headers(PrDecks(runId, repo, prNumber, includeMemberships: true)
            .OrderByDescending(d => d.CreatedAt)
            .Take(200))
            .ToListAsync(ct);

    public async Task AddMembersAsync(IReadOnlyList<ReviewDeckMember> members, CancellationToken ct)
    {
        if (members.Count == 0)
            return;
        db.ReviewDeckMembers.AddRange(members);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<ReviewDeckMember>> ListMembersAsync(IReadOnlyCollection<Guid> deckIds, CancellationToken ct) =>
        deckIds.Count == 0
            ? []
            : await db.ReviewDeckMembers.AsNoTracking().Where(m => deckIds.Contains(m.DeckId)).OrderBy(m => m.DeckId).ThenBy(m => m.Ordinal).ToListAsync(ct);

    public async Task<IReadOnlyList<ReviewDeckPrRun>> FindPrRunsAsync(IReadOnlyCollection<(string Repo, int PrNumber)> prs, CancellationToken ct)
    {
        if (prs.Count == 0)
            return [];
        var repos = prs.Select(p => p.Repo.ToLowerInvariant()).Distinct().ToList();
        var numbers = prs.Select(p => (int?)p.PrNumber).Distinct().ToList();
        return await PrRuns(LiveRuns().Where(r => numbers.Contains(r.Subject.PrNumber) && repos.Contains(r.Subject.Repo.ToLower())))
            .Take(500).ToListAsync(ct);
    }

    private IQueryable<ReviewRun> LiveRuns() => ReviewHeadRunQueries.NonEvaluationRuns(db)
        .Where(r => !r.Nodes.Any(n => n.NodeId == "intake" && n.ItemKey == null && n.OutputJson != null
            && EF.Functions.JsonExists(n.OutputJson, "pin")));

    public async Task<IReadOnlyList<ReviewDeckPrRun>> FindRunsMentioningAsync(string text, int take, CancellationToken ct)
    {
        var needle = text.Trim().ToLowerInvariant();
        if (needle.Length == 0)
            return [];
        return await PrRuns(LiveRuns().Where(r => r.Subject.PrNumber != null
                && (r.Subject.Title.ToLower().Contains(needle) || r.Subject.HeadRef.ToLower().Contains(needle))))
            .Take(Math.Clamp(take, 1, 100)).ToListAsync(ct);
    }

    // Consult the whole subject table for identity, never the bounded page of PR runs.
    private IQueryable<ReviewDeckPrRun> PrRuns(IQueryable<ReviewRun> runs) =>
        runs.OrderByDescending(r => r.StartedAt)
            .Select(r => new ReviewDeckPrRun(r.Id, r.Subject.Repo, r.Subject.PrNumber ?? 0, r.Subject.Title,
                r.Iterations.OrderByDescending(i => i.Iteration).Select(i => i.HeadSha).FirstOrDefault() ?? r.Subject.HeadSha,
                r.Iterations.OrderByDescending(i => i.Iteration).Select(i => i.BaseSha).FirstOrDefault() ?? r.Subject.BaseSha,
                r.Subject.Url, r.StartedAt, r.Subject.Host, r.Subject.ProviderRepositoryKey,
                db.ReviewSubjects.Any(s => s.Host == r.Subject.Host && s.Repo.ToLower() == r.Subject.Repo.ToLower()
                    && s.ProviderRepositoryKey != null && s.ProviderRepositoryKey != r.Subject.ProviderRepositoryKey),
                r.Subject.ProviderRepositoryKey == null || !db.ReviewSubjects.Any(s => s.Host == r.Subject.Host
                    && s.ProviderRepositoryKey == r.Subject.ProviderRepositoryKey && s.CreatedAt >= r.Subject.CreatedAt
                    && s.Repo.ToLower() != r.Subject.Repo.ToLower())));

    public async Task<IReadOnlyList<ReviewDeckHeader>> FindCachedAsync(Guid runId, string repo, int? prNumber, string headSha, string kind,
        string promptVersion, CancellationToken ct, string? finding = null) =>
        await Headers(PrDecks(runId, repo, prNumber)
            .Where(d => d.HeadSha == headSha && d.Kind == kind && d.PromptVersion == promptVersion && d.Finding == finding)
            .OrderByDescending(d => d.CreatedAt)
            .Take(20))
            .ToListAsync(ct);

    public async Task<IReadOnlyList<ReviewDeckHeader>> FindPreviousAsync(Guid runId, string repo, int? prNumber, string headSha, string kind,
        CancellationToken ct) =>
        await Headers(PrDecks(runId, repo, prNumber)
            .Where(d => d.HeadSha != headSha && d.Kind == kind)
            .OrderByDescending(d => d.CreatedAt)
            .Take(20))
            .ToListAsync(ct);

    public async Task UpdateSlidesAsync(Guid id, string storyJson, string slideVersionsJson, decimal regenerationCostUsd, CancellationToken ct)
    {
        var deck = await db.ReviewDecks.FirstOrDefaultAsync(d => d.Id == id, ct)
            ?? throw new InvalidOperationException($"Review deck {id} is gone.");
        if (deck.StoredInParts)
        {
            // The story's parts are replaced; the hunks' parts stay.
            db.ReviewDeckParts.RemoveRange(await db.ReviewDeckParts.Where(p => p.DeckId == id && (p.Name == "story" || p.Name.StartsWith("slide/")))
                .ToListAsync(ct));
            db.ReviewDeckParts.AddRange(Split(id, storyJson, "story", "slide/", "slides", 0));
        }
        else
        {
            deck.StoryJson = storyJson;
        }

        deck.SlideVersionsJson = slideVersionsJson;
        deck.RegenerationCostUsd = regenerationCostUsd;
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateOpenedSlideAsync(Guid id, string storyJson, decimal costUsd, long inputTokens, long outputTokens, string? model,
        CancellationToken ct)
    {
        var deck = await db.ReviewDecks.FirstOrDefaultAsync(d => d.Id == id, ct)
            ?? throw new InvalidOperationException($"Review deck {id} is gone.");
        if (deck.StoredInParts)
        {
            db.ReviewDeckParts.RemoveRange(await db.ReviewDeckParts.Where(p => p.DeckId == id && (p.Name == "story" || p.Name.StartsWith("slide/")))
                .ToListAsync(ct));
            db.ReviewDeckParts.AddRange(Split(id, storyJson, "story", "slide/", "slides", 0));
        }
        else
        {
            deck.StoryJson = storyJson;
        }

        deck.CostUsd += costUsd;
        deck.InputTokens += inputTokens;
        deck.OutputTokens += outputTokens;
        deck.Model ??= model;
        await db.SaveChangesAsync(ct);
    }

    public async Task<decimal?> RecentCostAsync(string repo, CancellationToken ct)
    {
        var costs = await db.ReviewDecks.AsNoTracking().Where(d => d.Repo == repo && d.CostUsd > 0)
            .OrderByDescending(d => d.CreatedAt).Take(10).Select(d => d.CostUsd).ToListAsync(ct);
        return costs.Count == 0 ? null : Math.Round(costs.Average(), 6);
    }

    private static IQueryable<ReviewDeckHeader> Headers(IQueryable<ReviewDeck> decks) =>
        decks.Select(d => new ReviewDeckHeader(d.Id, d.RunId, d.Repo, d.PrNumber, d.HeadSha, d.Iteration, d.Kind, d.Title, d.FocusFile, d.Source,
            d.CreatedBy, d.Slides, d.Model, d.CostUsd, d.CreatedAt, d.PromptVersion, d.InputTokens, d.OutputTokens, d.RegenerationCostUsd,
            d.PreviousDeckId, d.PreviousHeadSha, d.UpdateMode, d.BaseSha, d.Finding));

    private static List<ReviewDeckPart> Parts(Guid id, string story, string hunks) =>
        [.. Split(id, story, "story", "slide/", "slides", 0), .. Split(id, hunks, "hunks", "hunks/", "hunks", 100_000, byPath: true)];

    /// <summary>
    /// The JSON object <paramref name="json"/> as a head part (the object without <paramref name="arrayName"/>) plus one part per item of
    /// that array (per file's items when <paramref name="byPath"/>); JSON of any other shape is one head part.
    /// </summary>
    private static IEnumerable<ReviewDeckPart> Split(Guid id, string json, string head, string prefix, string arrayName, int ordinal, bool byPath = false)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            root = null;
        }

        if (root?[arrayName] is not JsonArray items)
        {
            yield return new ReviewDeckPart { DeckId = id, Name = head, Ordinal = ordinal, Content = json };
            yield break;
        }

        root.Remove(arrayName);
        yield return new ReviewDeckPart { DeckId = id, Name = head, Ordinal = ordinal, Content = root.ToJsonString() };
        var groups = byPath
            ? items.GroupBy(i => (i as JsonObject)?["path"]?.GetValue<string>() ?? "").Select(g => new JsonArray(g.Select(i => i?.DeepClone()).ToArray()))
            : items.Select(i => new JsonArray(i?.DeepClone()));
        var n = 0;
        foreach (var group in groups)
        {
            n++;
            yield return new ReviewDeckPart { DeckId = id, Name = $"{prefix}{n:D4}", Ordinal = ordinal + n, Content = group.ToJsonString() };
        }
    }

    private static string Assemble(IReadOnlyList<ReviewDeckPart> parts, string head, string prefix, string arrayName)
    {
        var headPart = parts.FirstOrDefault(p => p.Name == head);
        if (headPart is null)
            return "";
        var items = parts.Where(p => p.Name.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(p => p.Ordinal).ToList();
        if (items.Count == 0 || JsonNode.Parse(headPart.Content) is not JsonObject root)
            return headPart.Content;
        var array = new JsonArray();
        foreach (var part in items)
        {
            if (JsonNode.Parse(part.Content) is not JsonArray chunk)
                continue;
            foreach (var item in chunk.ToList())
            {
                chunk.Remove(item);
                array.Add(item);
            }
        }

        root[arrayName] = array;
        return root.ToJsonString();
    }
}

/// <summary>GitHub #218: the <c>ReviewUserPreferences</c> table.</summary>
public sealed class ReviewUserPreferenceStore(AppDbContext db) : IReviewUserPreferenceStore
{
    public Task<ReviewUserPreference?> FindAsync(string login, CancellationToken ct) =>
        db.ReviewUserPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.Login == login, ct);

    public async Task<ReviewUserPreference> SetDeckGenerationAsync(string login, string? deckGeneration, DateTime now, CancellationToken ct)
    {
        var row = await db.ReviewUserPreferences.FirstOrDefaultAsync(p => p.Login == login, ct);
        if (row is null)
        {
            row = new ReviewUserPreference { Login = login };
            db.ReviewUserPreferences.Add(row);
        }

        row.DeckGeneration = deckGeneration;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task<ReviewUserPreference> SetSummaryLayoutAsync(string login, string? summaryLayout, DateTime now, CancellationToken ct)
    {
        var row = await db.ReviewUserPreferences.FirstOrDefaultAsync(p => p.Login == login, ct);
        if (row is null)
        {
            row = new ReviewUserPreference { Login = login };
            db.ReviewUserPreferences.Add(row);
        }

        row.SummaryLayout = summaryLayout;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task<ReviewUserPreference> SetPeopleDisplayAsync(string login, string? peopleDisplay, DateTime now, CancellationToken ct)
    {
        var row = await db.ReviewUserPreferences.FirstOrDefaultAsync(p => p.Login == login, ct);
        if (row is null)
        {
            row = new ReviewUserPreference { Login = login };
            db.ReviewUserPreferences.Add(row);
        }

        row.PeopleDisplay = peopleDisplay;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task<ReviewUserPreference> SetQueueFiltersAsync(string login, string? queueFilters, DateTime now, CancellationToken ct)
    {
        var row = await db.ReviewUserPreferences.FirstOrDefaultAsync(p => p.Login == login, ct);
        if (row is null)
        {
            row = new ReviewUserPreference { Login = login };
            db.ReviewUserPreferences.Add(row);
        }

        row.QueueFilters = queueFilters;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task<ReviewUserPreference> SetQueueSectionsAsync(string login, string? queueSections, DateTime now, CancellationToken ct)
    {
        var row = await db.ReviewUserPreferences.FirstOrDefaultAsync(p => p.Login == login, ct);
        if (row is null)
        {
            row = new ReviewUserPreference { Login = login };
            db.ReviewUserPreferences.Add(row);
        }

        row.QueueSections = queueSections;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return row;
    }
}
