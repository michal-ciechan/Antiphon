using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #159: the stored LLM credentials and their audit trail, and the usage recorded under each one (the node executions whose
/// credential profile is the credential's <c>cred:&lt;id&gt;</c> name).
/// </summary>
public interface IReviewStoredCredentialStore
{
    /// <summary>Every stored credential, untracked, newest first.</summary>
    Task<IReadOnlyList<ReviewStoredCredential>> ListAsync(CancellationToken ct);

    Task<ReviewStoredCredential?> FindAsync(Guid id, bool tracked, CancellationToken ct);

    void Add(ReviewStoredCredential credential);

    void AddEvent(ReviewStoredCredentialEvent entry);

    Task SaveAsync(CancellationToken ct);

    /// <summary>The newest <paramref name="limit"/> audit events of one credential, newest first.</summary>
    Task<IReadOnlyList<ReviewStoredCredentialEvent>> EventsAsync(Guid id, int limit, CancellationToken ct);

    /// <summary>Cost, executions and tokens recorded under each of <paramref name="profiles"/> (all time); profiles with none are left out.</summary>
    Task<IReadOnlyDictionary<string, ReviewStoredCredentialUsage>> UsageAsync(IReadOnlyCollection<string> profiles, CancellationToken ct);

    /// <summary>The cost recorded under <paramref name="profile"/> in the last <paramref name="days"/> days (all time when null).</summary>
    Task<decimal> SpentAsync(string profile, int? days, DateTime now, CancellationToken ct);

    /// <summary>
    /// Stamps <see cref="ReviewStoredCredential.LastUsedAt"/> and records one <c>used</c> event per run, without saving anything else
    /// the caller's unit of work is tracking.
    /// </summary>
    Task RecordUseAsync(Guid id, Guid runId, string actor, DateTime at, CancellationToken ct);
}

/// <summary>GitHub #159: what the node executions under one stored credential used and cost.</summary>
public sealed record ReviewStoredCredentialUsage(decimal CostUsd, int Executions, long InputTokens, long OutputTokens);
