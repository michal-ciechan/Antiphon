using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>Holds ownership of a persisted review run while sending one GitHub write.</summary>
public interface IGitHubReviewWriteFence
{
    Task<HttpResponseMessage> SendAsync(Guid runId, CodeHostTarget target,
        Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct);
}

public sealed class GitHubReviewWriteFence(IServiceScopeFactory scopes) : IGitHubReviewWriteFence
{
    public async Task<HttpResponseMessage> SendAsync(Guid runId, CodeHostTarget target,
        Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Close takes the same row lock. Each reaction, reply and retry observes the committed state.
        var open = await db.Database.SqlQuery<Guid>(
            $"""
             SELECT "Id" AS "Value" FROM "ReviewRuns"
             WHERE "Id" = {runId} AND "Status" <> 'Closed' AND NOT "IsDemo" AND "GitHubRepo" IS NULL
                 AND "GitHubAuthority" = {target.GitHubAuthority} AND "GitHubRepositoryId" = {target.GitHubRepositoryId}
                 AND "GitHubPrNumber" = {target.PrNumber}
             FOR SHARE
             """).ToListAsync(ct);
        if (open.Count == 0)
            throw new CodeHostException(CodeHostFailureKind.Rejected, "No writable review run matches this GitHub pull request.");
        return await send(ct);
    }
}
