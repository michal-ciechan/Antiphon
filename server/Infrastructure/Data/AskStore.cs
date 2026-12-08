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
            .Where(a => a.State == AskState.Open && ((a.ExpiresAt != null && a.ExpiresAt <= now) || (a.DeferredUntil != null && a.DeferredUntil <= now)))
            .OrderBy(a => a.ExpiresAt).Select(a => a.Id).Take(limit).ToListAsync(ct);

    public async Task<IReadOnlyList<Guid>> ListWithPendingPromptsAsync(int limit, CancellationToken ct) =>
        await db.Set<AskThreadEntry>().AsNoTracking().Where(t => t.Pending).Select(t => t.AskId).Distinct().Take(limit).ToListAsync(ct);
}
