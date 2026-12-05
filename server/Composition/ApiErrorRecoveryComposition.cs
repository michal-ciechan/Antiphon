using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Server.Composition;

public static class ApiErrorRecoveryComposition
{
    public static void AddApiErrorRecoveryPersistence(this IServiceCollection services)
    {
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<ISetBasedWriter, EfSetBasedWriter>();
        services.TryAddScoped<ITranscriptPromptSpanStore, TranscriptPromptSpanStore>();
        services.AddScoped<IApiErrorRecoveryStore, ApiErrorRecoveryStore>();
        services.AddScoped<IApiErrorRecoveryPromptReader, PromptReader>();
        services.AddScoped<IApiErrorRecoveryCapacity, Capacity>();
    }

    private sealed class PromptReader(ITranscriptPromptSpanStore store, IUnitOfWork work) : IApiErrorRecoveryPromptReader
    {
        public Task<bool> HasTurnPromptAfterAsync(Guid sessionId, long sequence, CancellationToken ct) =>
            TranscriptPromptSpan.HasTurnPromptAfterAsync(store, work, sessionId, sequence, ct);
    }

    // CapacityRecoveryService still supports context-based callers. Passing the scoped context
    // preserves its existing transaction ownership checks and intermediate SaveChanges calls.
    private sealed class Capacity(AppDbContext db, CapacityRecoveryService? recovery = null) : IApiErrorRecoveryCapacity
    {
        public bool IsEnabled => recovery is { IsEnabled: true };

        public Task SupersedeTaskWaitsAsync(Guid taskId, string reason, CancellationToken ct) =>
            recovery is null ? Task.CompletedTask : recovery.SupersedeTaskWaitsOnAsync(db, taskId, reason, ct);

        public Task<CapacityRecoveryWait> EnsureWaitAsync(CapacityWaitRegistration registration, CancellationToken ct) =>
            recovery!.EnsureWaitOnAsync(db, registration, ct);

        public Task BumpWaveAsync(AgentKind kind, DateTime observedAt, CancellationToken ct) =>
            recovery!.BumpWaveOnAsync(db, kind, observedAt, ct);
    }
}
