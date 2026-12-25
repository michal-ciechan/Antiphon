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
        services.TryAddScoped<ICapacityRecoveryStore, CapacityRecoveryStore>();
        services.AddScoped<IApiErrorRecoveryCapacity, Capacity>();
    }

    private sealed class PromptReader(ITranscriptPromptSpanStore store, IUnitOfWork work) : IApiErrorRecoveryPromptReader
    {
        public Task<bool> HasTurnPromptAfterAsync(Guid sessionId, long sequence, CancellationToken ct) =>
            TranscriptPromptSpan.HasTurnPromptAfterAsync(store, work, sessionId, sequence, ct);

        public async Task<IReadOnlyList<ApiErrorPromptRow>> LoadTurnPromptsAfterAsync(
            Guid sessionId, long afterSequence, CancellationToken ct) =>
            (await TranscriptPromptSpan.LoadAsync(store, work, sessionId, dispatchedAt: null, ct)).TurnPrompts
                .Where(p => p.Sequence > afterSequence)
                .Select(p => new ApiErrorPromptRow(p.Sequence, p.Text))
                .ToList();
    }

    // CapacityRecoveryService's caller-store methods run on the scoped context's store, which keeps
    // its existing transaction ownership checks and intermediate saves.
    private sealed class Capacity(ICapacityRecoveryStore store, CapacityRecoveryService? recovery = null) : IApiErrorRecoveryCapacity
    {
        public bool IsEnabled => recovery is { IsEnabled: true };

        public Task SupersedeTaskWaitsAsync(Guid taskId, string reason, CancellationToken ct) =>
            recovery is null ? Task.CompletedTask : recovery.SupersedeTaskWaitsOnAsync(store, taskId, reason, ct);

        public Task<CapacityRecoveryWait> EnsureWaitAsync(CapacityWaitRegistration registration, CancellationToken ct) =>
            recovery!.EnsureWaitOnAsync(store, registration, ct);

        public Task BumpWaveAsync(AgentKind kind, DateTime observedAt, CancellationToken ct) =>
            recovery!.BumpWaveOnAsync(store, kind, observedAt, ct);
    }
}
