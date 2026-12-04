using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DiagnoseStore(AppDbContext db, IUnitOfWork work) : IDiagnoseStore
{
    private const string RevisionNumberIndex = "IX_CardRevisions_CardId_RevisionNumber";

    public Task<AgentTask?> FindTaskAsync(Guid id, bool tracked, CancellationToken ct) =>
        (tracked ? db.AgentTasks : db.AgentTasks.AsNoTracking()).FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task<Card?> FindCardAsync(Guid id, bool tracked, CancellationToken ct) =>
        (tracked ? db.Cards : db.Cards.AsNoTracking()).FirstOrDefaultAsync(c => c.Id == id, ct);

    public Task<string?> FindCardIdentifierAsync(Guid id, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == id).Select(c => c.Identifier).FirstOrDefaultAsync(ct);

    public async Task<decimal> SumSpendAsync(DateTime start, DateTime end, CancellationToken ct) =>
        await db.AgentTasks
            .Where(t => t.Role == AgentTaskRole.Diagnose && t.CreatedAt >= start && t.CreatedAt < end)
            .SumAsync(t => (decimal?)t.CostUsd, ct) ?? 0m;

    public async Task<DiagnosisLedgerRows> ListAsync(Guid? cardId, Guid? taskId, DateTime? since,
        DiagnosisOutcome? outcome, DiagnosisKind? kind, int take, CancellationToken ct)
    {
        var query = db.Diagnoses.AsNoTracking().AsQueryable();
        if (cardId is Guid cid)
            query = query.Where(d => d.CardId == cid);
        if (taskId is Guid tid)
            query = query.Where(d => d.TaskId == tid);
        if (since is DateTime sinceUtc)
        {
            var start = DateTime.SpecifyKind(sinceUtc.ToUniversalTime(), DateTimeKind.Utc);
            query = query.Where(d => d.CreatedAt >= start);
        }

        if (outcome is DiagnosisOutcome o)
            query = query.Where(d => d.Outcome == o);
        if (kind is DiagnosisKind k)
            query = query.Where(d => d.Kind == k);

        var rows = await query
            .OrderByDescending(d => d.CreatedAt)
            .Take(take)
            .ToListAsync(ct);

        var cardIds = rows.Where(d => d.CardId is not null).Select(d => d.CardId!.Value).Distinct().ToList();
        var taskIds = rows.Where(d => d.TaskId is not null).Select(d => d.TaskId!.Value).Distinct().ToList();
        var cards = cardIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Cards.AsNoTracking()
                .Where(c => cardIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Identifier, ct);
        var tasks = taskIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await db.AgentTasks.AsNoTracking()
                .Where(t => taskIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.Id, ct);

        return new DiagnosisLedgerRows(rows, cards, tasks);
    }

    public async Task<IReadOnlyList<DiagnosisRecord>> ListForStatsAsync(DateTime? start, CancellationToken ct)
    {
        var query = db.Diagnoses.AsNoTracking();
        if (start is DateTime since)
            query = query.Where(d => d.CreatedAt >= since);
        return await query.ToListAsync(ct);
    }

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public void AddDiagnosis(DiagnosisRecord diagnosis) => db.Diagnoses.Add(diagnosis);

    public async Task SaveLabelsAsync(string cardIdentifier, CancellationToken ct)
    {
        try
        {
            await work.SaveAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConflictException(
                $"Card '{cardIdentifier}' was modified by another operation.", ex);
        }
        catch (DbUpdateException ex) when (IsDuplicateRevisionNumber(ex))
        {
            throw new ConflictException(
                $"Card '{cardIdentifier}' was modified by another operation "
                + $"(duplicate value on {RevisionNumberIndex}).",
                ex);
        }
    }

    private static bool IsDuplicateRevisionNumber(DbUpdateException ex) =>
        ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: RevisionNumberIndex
        };
}
