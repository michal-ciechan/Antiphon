using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

// CARD-2896 S1. Reads every reason to keep a task tree from TaskReferenceInventory.
public sealed partial class DataRetentionStore
{
    private sealed record ShortIdMatch(string Prefix, Guid Id);
    private sealed record TaskCardIdentity(Guid Id, Guid? CardId, WorkspaceMode Workspace);

    public async Task<List<TaskRetentionReference>> ReadTaskRetentionReferencesAsync(DateTime cutoff, CancellationToken ct)
    {
        var references = TaskReferenceInventory.References;
        var dependencies = TaskReferenceInventory.ExistenceDependencies;
        var result = new List<TaskRetentionReference>();
        var shortIds = new List<(string Entry, string Prefix)>();

        var rows = await db.Database.SqlQueryRaw<TaskReferenceRow>(TaskReferenceQuery.BuildReferences(db.Model, references))
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            var reference = references[row.Entry];
            var text = row.Target?.Trim();
            if (Guid.TryParse(text, out var id))
                result.Add(new(reference.Name, row.OwnerTaskId, id));
            else if (reference.Form == TaskReferenceForm.JsonIdOrShortId && text is { Length: 8 } && text.All(Uri.IsHexDigit))
                shortIds.Add((reference.Name, text.ToLowerInvariant()));
        }

        result.AddRange(await ResolveShortIdsAsync(shortIds, ct));

        var holds = await db.Database.SqlQueryRaw<TaskReferenceRow>(TaskReferenceQuery.BuildExistenceHolds(db.Model, dependencies),
                new NpgsqlParameter(TaskReferenceSqlScope.CutoffParameter.TrimStart('@'), cutoff))
            .ToListAsync(ct);
        result.AddRange(holds.Select(hold => new TaskRetentionReference(dependencies[hold.Entry].Name, null, Guid.Parse(hold.Target!))));

        result.AddRange(await ReadStoredReviewReferencesAsync(ct));
        return result;
    }

    /// <summary>
    /// CARD-2896 S3. What <see cref="ReadTaskRetentionReferencesAsync"/> gives for <paramref name="targets"/>, read for them alone: the
    /// fresh check inside the delete transaction must not scan whole tables for a batch of a few dozen tasks.
    /// </summary>
    public Task<List<TaskRetentionReference>> ReadTaskRetentionReferencesForAsync(IReadOnlyCollection<Guid> targets,
        DateTime cutoff, CancellationToken ct) => ReadTaskRetentionReferencesForAsync(targets, cutoff, null, ct);

    /// <summary>
    /// <paramref name="changedAge"/>: only the reference rows written within that many transactions (see
    /// <see cref="TaskReferenceQuery.BuildReferences"/>); existence holds and stored review reports are read whole.
    /// </summary>
    private async Task<List<TaskRetentionReference>> ReadTaskRetentionReferencesForAsync(IReadOnlyCollection<Guid> targets,
        DateTime cutoff, int? changedAge, CancellationToken ct)
    {
        var ids = targets.Distinct().ToArray();
        if (ids.Length == 0)
            return [];
        var wanted = ids.ToHashSet();
        var references = TaskReferenceInventory.References;
        var dependencies = TaskReferenceInventory.ExistenceDependencies;
        var result = new List<TaskRetentionReference>();
        var shortIds = new List<(string Entry, string Prefix)>();
        NpgsqlParameter[] Parameters() =>
        [
            new(TaskReferenceSqlScope.TargetsParameter.TrimStart('@'), ids),
            new(TaskReferenceSqlScope.CutoffParameter.TrimStart('@'), cutoff),
            new(TaskReferenceSqlScope.ChangedAgeParameter.TrimStart('@'), changedAge ?? int.MaxValue),
        ];

        var rows = await db.Database.SqlQueryRaw<TaskReferenceRow>(
                TaskReferenceQuery.BuildReferences(db.Model, references, scoped: true, changedOnly: changedAge is not null), Parameters())
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            var reference = references[row.Entry];
            var text = row.Target?.Trim();
            if (Guid.TryParse(text, out var id))
                result.Add(new(reference.Name, row.OwnerTaskId, id));
            else if (reference.Form == TaskReferenceForm.JsonIdOrShortId && text is { Length: 8 } && text.All(Uri.IsHexDigit))
                shortIds.Add((reference.Name, text.ToLowerInvariant()));
        }
        // Only a prefix of a wanted task can resolve to one.
        var prefixes = ids.Select(id => id.ToString("N")[..8]).ToHashSet(StringComparer.Ordinal);
        result.AddRange(await ResolveShortIdsAsync(shortIds.Where(s => prefixes.Contains(s.Prefix)).ToList(), ct));

        var holds = await db.Database.SqlQueryRaw<TaskReferenceRow>(
                TaskReferenceQuery.BuildExistenceHolds(db.Model, dependencies, scoped: true), Parameters())
            .ToListAsync(ct);
        result.AddRange(holds.Select(hold => new TaskRetentionReference(dependencies[hold.Entry].Name, null, Guid.Parse(hold.Target!))));

        result.AddRange(await ReadStoredReviewReferencesAsync(ct));
        return result.Where(r => wanted.Contains(r.TargetTaskId)).ToList();
    }

    /// <summary>
    /// A short id resolves to every task it can name, so an ambiguous one keeps them all. Each prefix reads a primary-key range.
    /// </summary>
    private async Task<List<TaskRetentionReference>> ResolveShortIdsAsync(List<(string Entry, string Prefix)> shortIds, CancellationToken ct)
    {
        if (shortIds.Count == 0)
            return [];
        var prefixes = shortIds.Select(s => s.Prefix).Distinct().ToArray();
        var matches = await db.Database.SqlQuery<ShortIdMatch>($"""
            SELECT p.prefix AS "Prefix", task."Id" AS "Id"
            FROM unnest({prefixes}) AS p(prefix)
            CROSS JOIN LATERAL (
                SELECT "Id" FROM "AgentTasks"
                WHERE "Id" BETWEEN (p.prefix || '-0000-0000-0000-000000000000')::uuid
                    AND (p.prefix || '-ffff-ffff-ffff-ffffffffffff')::uuid
            ) task
            """).ToListAsync(ct);
        var byPrefix = matches.ToLookup(m => m.Prefix, m => m.Id);
        return shortIds.SelectMany(s => byPrefix[s.Prefix].Select(id => new TaskRetentionReference(s.Entry, null, id))).ToList();
    }

    /// <summary>
    /// An unbound same-card Final Review can recover the subject named in its stored report. The heading match ignores
    /// case like <see cref="ReviewEvidence"/> does (review 93a332e2 finding 2). Declared and follow-up subjects are
    /// columns and already read.
    /// </summary>
    private async Task<List<TaskRetentionReference>> ReadStoredReviewReferencesAsync(CancellationToken ct)
    {
        var pattern = "%" + ReviewEvidence.Heading + "%";
        var reports = await db.AgentTasks.AsNoTracking()
            .Where(review => review.Role == AgentTaskRole.Review && review.Stage == OrchestrationStage.Review
                && review.Status == AgentTaskStatus.Succeeded && review.Workspace == WorkspaceMode.Worktree
                && review.VerificationProfileVersion == 1 && review.VerificationRound == VerificationRound.Final
                && review.CardId != null && review.ReviewSubjectTaskId == null && review.FollowUpOfTaskId == null
                && review.Result != null && EF.Functions.ILike(review.Result, pattern)
                && db.StageOutcomes.Any(outcome => outcome.StageTaskId == review.Id
                    && outcome.Stage == OrchestrationStage.Review && outcome.Source == StageOutcomeSource.Delegate
                    && outcome.Outcome == StageOutcomeKind.Clean
                    && outcome.ReviewedSourceSha == null && outcome.ReviewedSourceRef == null
                    && outcome.ReviewedRepositoryPath == null
                    && !db.StageOutcomes.Any(successor => successor.SupersedesId == outcome.Id)))
            .Select(review => new { review.Id, CardId = review.CardId!.Value, review.Result })
            .ToListAsync(ct);

        var candidates = new List<(Guid Review, Guid Card, Guid Subject)>();
        foreach (var report in reports)
        {
            var evidence = ReviewEvidence.TryParseStoredBody(report.Result);
            if (evidence.Usable && evidence.ReviewedSourceClean == true && evidence.Scope == VerificationScope.Full
                && evidence.SubjectTaskId is Guid subject)
                candidates.Add((report.Id, report.CardId, subject));
        }
        if (candidates.Count == 0)
            return [];

        var subjectIds = candidates.Select(c => c.Subject).Distinct().ToList();
        var subjects = await db.AgentTasks.AsNoTracking().Where(t => subjectIds.Contains(t.Id))
            .Select(t => new TaskCardIdentity(t.Id, t.CardId, t.Workspace))
            .ToDictionaryAsync(t => t.Id, ct);
        var name = TaskReferenceInventory.References.Single(r => r.Form == TaskReferenceForm.StoredReviewReport).Name;
        return candidates
            .Where(c => subjects.TryGetValue(c.Subject, out var s) && s.CardId == c.Card && s.Workspace == WorkspaceMode.Worktree)
            .Select(c => new TaskRetentionReference(name, c.Review, c.Subject))
            .ToList();
    }
}
