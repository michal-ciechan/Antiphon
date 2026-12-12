using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #183: <see cref="IAskStore"/> on the Antiphon database.</summary>
public sealed class AskStore(AppDbContext db) : IAskStore
{
    private const string GateSubject = "review-gate";
    private const string FindingSubject = "review-finding";
    // Findings imported from other reviewers' threads (ReviewThreadSync.ExternalCheckPrefix) are not Antiphon's to send.
    private const string ExternalCheckPrefix = "external:";

    public Task<Ask?> FindAsync(Guid id, bool tracked, CancellationToken ct)
    {
        var asks = db.Set<Ask>().Include(a => a.Recipients).Include(a => a.Thread).AsSplitQuery();
        return (tracked ? asks : asks.AsNoTracking()).FirstOrDefaultAsync(a => a.Id == id, ct);
    }

    public Task<Ask?> FindByDedupeKeyAsync(string dedupeKey, CancellationToken ct) =>
        db.Set<Ask>().AsNoTracking().Include(a => a.Recipients).FirstOrDefaultAsync(a => a.DedupeKey == dedupeKey, ct);

    public async Task<bool> TryAddAsync(Ask ask, CancellationToken ct)
    {
        db.Set<Ask>().Add(ask);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<bool> TrySaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Two writers appended the same thread seq: the ask moved under us.
            return false;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task AppendAsync(Guid askId, AskThreadEntry entry, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var last = await db.Set<AskThreadEntry>().Where(t => t.AskId == askId).MaxAsync(t => (int?)t.Seq, ct) ?? 0;
            entry.AskId = askId;
            entry.Seq = last + 1;
            if (entry.Id == Guid.Empty)
                entry.Id = Guid.NewGuid();
            db.Set<AskThreadEntry>().Add(entry);
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateException e) when (attempt < 3 && e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                entry.Id = Guid.Empty;
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    public async Task<IReadOnlyList<Ask>> ListForRecipientAsync(string login, IReadOnlyCollection<AskState>? states, int limit, CancellationToken ct)
    {
        var lowered = login.ToLowerInvariant();
        var asks = db.Set<Ask>().AsNoTracking().Include(a => a.Recipients)
            .Where(a => a.Recipients.Any(r => r.Login.ToLower() == lowered));
        if (states is { Count: > 0 })
            asks = asks.Where(a => states.Contains(a.State));
        return await asks.OrderByDescending(a => a.UpdatedAt).Take(limit).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<AskGateCandidate>> ListOpenGatesWithoutAskAsync(int limit, CancellationToken ct)
    {
        var rows = await (
                from gate in db.ReviewGates.AsNoTracking()
                join run in db.ReviewRuns.AsNoTracking() on gate.RunId equals run.Id
                where gate.Status != ReviewQueueItemStatus.Done && !run.DryRun
                      && !db.Set<Ask>().Any(a => a.SubjectKind == GateSubject && a.SubjectId == gate.Id.ToString())
                orderby gate.OpenedAt
                select new
                {
                    gate.Id, gate.RunId, gate.Kind, gate.NodeId, gate.Reasons, gate.AssigneeLogin, gate.TeamKey, gate.OpenedAt, run.StartedBy,
                    run.Subject.Repo, run.Subject.PrNumber, run.Subject.Title, run.Subject.AuthorLogin, run.Subject.Url,
                    run.Subject.OwnerUsers, run.Subject.OwnerTeams,
                })
            .Take(limit).ToListAsync(ct);
        return rows.Select(r => new AskGateCandidate(r.Id, r.RunId, r.Kind, r.NodeId, r.Reasons, r.AssigneeLogin, r.TeamKey, r.OpenedAt,
            r.StartedBy, r.Repo, r.PrNumber, r.Title, r.AuthorLogin, r.Url, r.OwnerUsers, r.OwnerTeams)).ToList();
    }

    public async Task<IReadOnlyList<AskGateSettled>> ListSettledGateAsksAsync(int limit, CancellationToken ct)
    {
        var rows = await (
                from ask in db.Set<Ask>().AsNoTracking()
                join gate in db.ReviewGates.AsNoTracking() on ask.SubjectId equals gate.Id.ToString()
                where ask.State == AskState.Open && ask.SubjectKind == GateSubject && gate.Status == ReviewQueueItemStatus.Done
                select new { ask.Id, gate.Decision, gate.DecidedBy })
            .Take(limit).ToListAsync(ct);
        return rows.Select(r => new AskGateSettled(r.Id, r.Decision, r.DecidedBy)).ToList();
    }

    public async Task<IReadOnlyList<Guid>> ListDueAsync(DateTime now, int limit, CancellationToken ct) =>
        await db.Set<Ask>().AsNoTracking()
            .Where(a => a.State == AskState.Open && ((a.ExpiresAt != null && a.ExpiresAt <= now) || (a.DeferredUntil != null && a.DeferredUntil <= now)
                                                     || (a.NextDueAt != null && a.NextDueAt <= now)))
            .OrderBy(a => a.NextDueAt ?? a.ExpiresAt).Select(a => a.Id).Take(limit).ToListAsync(ct);

    public async Task<IReadOnlyList<Guid>> ListWithPendingPromptsAsync(int limit, CancellationToken ct) =>
        await db.Set<AskThreadEntry>().AsNoTracking().Where(t => t.Pending).Select(t => t.AskId).Distinct().Take(limit).ToListAsync(ct);

    // ---- GitHub #183 phase 3: findings to PR authors ----

    public async Task<IReadOnlyList<AskFindingCandidate>> ListFindingsWithoutAskAsync(ReviewSeverity minSeverity, DateTime since, int limit,
        CancellationToken ct)
    {
        // Severity is stored as its name, so "at or above" is a list of the names.
        var severities = Enum.GetValues<ReviewSeverity>().Where(s => s >= minSeverity).ToList();
        var rows = await (
                from finding in db.ReviewFindings.AsNoTracking()
                join run in db.ReviewRuns.AsNoTracking() on finding.RunId equals run.Id
                where finding.Posted && finding.Status == ReviewFindingStatus.Open && severities.Contains(finding.Severity)
                      && finding.CreatedAt >= since && (finding.CheckId == null || !finding.CheckId.StartsWith(ExternalCheckPrefix))
                      && !run.DryRun && run.Status != ReviewRunStatus.Closed && run.Status != ReviewRunStatus.Merged
                      && run.Status != ReviewRunStatus.SkippedBudget
                      && !db.Set<Ask>().Any(a => a.SubjectKind == FindingSubject && a.SubjectId == finding.Id.ToString())
                orderby finding.CreatedAt descending
                select new
                {
                    finding.Id, finding.RunId, finding.RoundRaised, finding.Key, finding.CheckId, finding.Severity, finding.Title, finding.Body,
                    finding.FilePath, finding.LineStart, finding.ExternalThreadUrl, run.Subject.Repo, run.Subject.PrNumber, PrTitle = run.Subject.Title,
                    run.Subject.AuthorLogin, finding.CreatedAt,
                })
            .Take(limit).ToListAsync(ct);
        if (rows.Count == 0)
            return [];
        // A round that already sent finding asks was throttled: its other findings stay in the digest line.
        var prefixes = rows.Select(r => $"{FindingSubject}:{r.RunId:D}:{r.RoundRaised}:").Distinct().ToList();
        var sent = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prefix in prefixes)
        {
            if (await db.Set<Ask>().AsNoTracking().AnyAsync(a => a.DedupeKey.StartsWith(prefix), ct))
                sent.Add(prefix);
        }

        return rows.Select(r => new AskFindingCandidate(r.Id, r.RunId, r.RoundRaised, r.Key, r.CheckId, r.Severity, r.Title, r.Body, r.FilePath,
            r.LineStart, r.ExternalThreadUrl, r.Repo, r.PrNumber, r.PrTitle, r.AuthorLogin, r.CreatedAt,
            sent.Contains($"{FindingSubject}:{r.RunId:D}:{r.RoundRaised}:"))).ToList();
    }

    public async Task<IReadOnlyList<AskFindingSettled>> ListSettledFindingAsksAsync(int limit, CancellationToken ct)
    {
        var rows = await (
                from ask in db.Set<Ask>().AsNoTracking()
                join finding in db.ReviewFindings.AsNoTracking() on ask.SubjectId equals finding.Id.ToString()
                join run in db.ReviewRuns.AsNoTracking() on finding.RunId equals run.Id
                where ask.State == AskState.Open && ask.SubjectKind == FindingSubject
                      && (finding.Status != ReviewFindingStatus.Open || run.Status == ReviewRunStatus.Closed || run.Status == ReviewRunStatus.Merged)
                select new
                {
                    ask.Id, finding.Status, RunStatus = run.Status,
                    LastActor = db.ReviewFindingEvents.Where(e => e.FindingId == finding.Id).OrderByDescending(e => e.CreatedAt)
                        .Select(e => e.ActorLogin).FirstOrDefault(),
                })
            .Take(limit).ToListAsync(ct);
        return rows.Select(r => new AskFindingSettled(r.Id, r.Status, r.RunStatus, r.LastActor)).ToList();
    }

    public Task<AskPreference?> FindPreferenceAsync(string login, CancellationToken ct)
    {
        var key = login.Trim().ToLowerInvariant();
        return db.Set<AskPreference>().AsNoTracking().FirstOrDefaultAsync(p => p.Login == key, ct);
    }

    public async Task SavePreferenceAsync(AskPreference preference, CancellationToken ct)
    {
        preference.Login = preference.Login.Trim().ToLowerInvariant();
        try
        {
            var existing = await db.Set<AskPreference>().FirstOrDefaultAsync(p => p.Login == preference.Login, ct);
            if (existing is null)
                db.Set<AskPreference>().Add(preference);
            else
                db.Entry(existing).CurrentValues.SetValues(preference);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<IReadOnlyList<AskPreference>> ListPreferencesAsync(IReadOnlyCollection<string> logins, CancellationToken ct)
    {
        var keys = logins.Select(l => l.Trim().ToLowerInvariant()).Distinct().ToList();
        return await db.Set<AskPreference>().AsNoTracking().Where(p => keys.Contains(p.Login)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<string>> ListFindingOptOutsAsync(IReadOnlyCollection<string> logins, CancellationToken ct)
    {
        var keys = logins.Select(l => l.Trim().ToLowerInvariant()).Distinct().ToList();
        return await db.Set<AskPreference>().AsNoTracking().Where(p => keys.Contains(p.Login) && !p.FindingAsks).Select(p => p.Login).ToListAsync(ct);
    }
}
