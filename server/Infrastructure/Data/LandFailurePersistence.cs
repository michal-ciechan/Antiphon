using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence half of <c>LandFailureDiagnostic</c>. It recognises the save
/// failures the land classifies (a concurrency token mismatch, any other failed save) and summarises the conflicting
/// entries, so the Application diagnostic names no EF type. Pure: it reads only the exception.
/// </summary>
public static class LandFailurePersistence
{
    /// <summary>A save refused because a row's concurrency token changed (or the row vanished).</summary>
    public static bool IsConcurrencyConflict(Exception exception) => exception is DbUpdateConcurrencyException;

    /// <summary>Any failed save, a concurrency conflict included.</summary>
    public static bool IsSaveFailure(Exception exception) => exception is DbUpdateException;

    /// <summary>
    /// For a concurrency conflict, the first four entries' land request or task row and their original and attempted
    /// tokens (<c>entity=unknown</c> when none of them is one); null for any other exception.
    /// </summary>
    public static string? CaptureConcurrency(Exception exception)
    {
        if (exception is not DbUpdateConcurrencyException conflict) return null;
        var parts = new List<string>();
        foreach (var entry in conflict.Entries.Take(4))
        {
            var entity = entry.Entity switch
            {
                AgentTaskLandRequest => "AgentTaskLandRequest",
                AgentTask => "AgentTask",
                _ => null,
            };
            if (entity is null) continue;
            try
            {
                var id = entry.Property("Id").CurrentValue is Guid key ? key.ToString("N") : "unknown";
                var original = entry.OriginalValues["ConcurrencyToken"] is Guid before ? before.ToString("N") : "unknown";
                var attempted = entry.CurrentValues["ConcurrencyToken"] is Guid after ? after.ToString("N") : "unknown";
                parts.Add($"entity={entity}; row={id}; originalToken={original}; attemptedToken={attempted}");
            }
            catch (Exception) { parts.Add($"entity={entity}; row=unknown"); }
        }
        return parts.Count == 0 ? "entity=unknown" : string.Join(" | ", parts);
    }
}
