using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #284: the review chasers' state, and their digest events on the review outbox.</summary>
public sealed class ReviewChaserStore(AppDbContext db, IOptions<ReviewKafkaEventSettings> kafka) : IReviewChaserStore
{
    /// <summary>ReviewChasers.DigestEvent (the chasers live in the server project, which this one does not reference).</summary>
    public const string DigestEvent = "review.digest.ready";

    public Task<ReviewChaserState?> FindAsync(string kind, string target, CancellationToken ct) =>
        db.ReviewChaserStates.AsNoTracking().FirstOrDefaultAsync(s => s.Kind == kind && s.Target == target, ct);

    public async Task SaveAsync(ReviewChaserState state, object? digestEvent, CancellationToken ct, string? eventType = null)
    {
        var row = await db.ReviewChaserStates.FirstOrDefaultAsync(s => s.Kind == state.Kind && s.Target == state.Target, ct);
        if (row is null)
        {
            row = new ReviewChaserState { Kind = state.Kind, Target = state.Target };
            db.ReviewChaserStates.Add(row);
        }

        row.LastSlotAt = state.LastSlotAt;
        row.LastSentAt = state.LastSentAt;
        row.LastHash = state.LastHash;
        row.LastCount = state.LastCount;
        row.UpdatedAt = state.UpdatedAt;
        if (digestEvent is not null && kafka.Value.Enabled)
            ReviewOutboxCapture.Enqueue(db, Guid.Empty, eventType ?? DigestEvent, digestEvent, $"chaser:{state.Kind}:{state.Target}");
        await db.SaveChangesAsync(ct);
    }
}
