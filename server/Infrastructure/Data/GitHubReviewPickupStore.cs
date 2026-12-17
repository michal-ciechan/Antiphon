using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class GitHubReviewPickupStore(AppDbContext db) : IGitHubReviewPickupStore
{
    public async Task<bool> InsertAsync(GitHubReviewPickup p, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "GitHubReviewPickups"
                ("Repository", "IssueNumber", "EventId", "BoardId", "EnabledAtUtc", "EventAtUtc", "ActorId", "Disposition")
            VALUES ({p.Repository}, {p.IssueNumber}, {p.EventId}, {p.BoardId}, {p.EnabledAtUtc}, {p.EventAtUtc},
                    {p.ActorId}, {(int)p.Disposition})
            ON CONFLICT DO NOTHING
            """, ct) == 1;
}
