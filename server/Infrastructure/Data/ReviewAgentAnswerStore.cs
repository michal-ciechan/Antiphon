using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #330: the <c>ReviewAgentAnswers</c> table, one scope per call.</summary>
public sealed class ReviewAgentAnswerStore(IServiceScopeFactory scopes, TimeProvider time) : IReviewAgentAnswerStore
{
    /// <summary>How long a saved answer is kept: a walk takes its answer within minutes, or after a restart within hours.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    public async Task SaveAsync(ReviewAgentAnswer answer, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.ReviewAgentAnswers.FirstOrDefaultAsync(a => a.Handle == answer.Handle, ct);
        if (row is null)
            db.ReviewAgentAnswers.Add(answer);
        else
            db.Entry(row).CurrentValues.SetValues(answer);
        await db.SaveChangesAsync(ct);
        var cutoff = time.GetUtcNow().UtcDateTime - Retention;
        await db.ReviewAgentAnswers.Where(a => a.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
    }

    public async Task<ReviewAgentAnswer?> FindAsync(string handle, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ReviewAgentAnswers.AsNoTracking().FirstOrDefaultAsync(a => a.Handle == handle, ct);
    }
}
