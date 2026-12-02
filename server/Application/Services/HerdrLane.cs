using System.Diagnostics.CodeAnalysis;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// In-process <see cref="IHerdrLane"/>: delegates to the Herdr services and policies without
/// changing their behaviour. Scoped, because the supervision hold shares the caller's
/// <see cref="AppDbContext"/> and transaction.
/// </summary>
public sealed class HerdrLane : IHerdrLane
{
    private readonly HerdrSupervisionStateService? _supervision;

    public HerdrLane(HerdrSupervisionStateService supervision) => _supervision = supervision;

    private HerdrLane() { }

    /// <summary>
    /// Pairing, headline and evidence only, for callers outside a request scope and for hand-built
    /// harnesses. Supervision observation throws: it needs the caller's database context.
    /// </summary>
    public static IHerdrLane PolicyOnly { get; } = new HerdrLane();

    /// <summary>A full lane over the caller's own context, for services built without DI.</summary>
    public static IHerdrLane Create(
        AppDbContext db, IOptions<SupervisionSettings> settings, TimeProvider clock,
        AgentSessionLaunchQueue launchQueue, IEventBus? eventBus = null) =>
        new HerdrLane(new HerdrSupervisionStateService(db, settings, clock, launchQueue, eventBus));

    public bool SupportsKind(AgentKind kind) => HerdrAgentKindMap.TryMap(kind, out _);

    public bool TryMapKind(AgentKind kind, [NotNullWhen(true)] out string? herdrKind)
    {
        var mapped = HerdrAgentKindMap.TryMap(kind, out var value);
        herdrKind = mapped ? value : null;
        return mapped;
    }

    public void ValidateSessionBackendPairing(SessionBackend backend, AgentKind kind)
    {
        if (backend != SessionBackend.Herdr)
            return;

        if (!SupportsKind(kind))
        {
            throw new ConflictException(
                $"Herdr sessions are not available for {kind} agents (supported: ClaudeCode, Grok, Codex).",
                "herdr_refused");
        }
    }

    public Task<AgentSupervisionState> ObserveSupervisionAsync(
        Guid agentId, bool reset, bool observeRunning, CancellationToken cancellationToken) =>
        Supervision.ObserveAsync(agentId, reset, observeRunning, cancellationToken);

    public string HeldMessage(string agentName, AgentSupervisionState state) =>
        Supervision.HeldMessage(agentName, state);

    public string HeldHeadline(string agentName, AgentSupervisionState state, int failureLimit) =>
        HerdrSupervisionStateService.Headline(agentName, state, failureLimit);

    public void RecordExitEvidence(AgentSession session, AgentExitReason exitReason) =>
        HerdrSupervisionFailureEvidence.Record(session, HerdrSupervisionFailureEvidence.FromExitReason(exitReason));

    public void RecordLaunchFailureEvidence(AgentSession session, Exception failure) =>
        HerdrSupervisionFailureEvidence.Record(session, HerdrSupervisionFailureEvidence.FromLaunchFailure(failure));

    private HerdrSupervisionStateService Supervision => _supervision
        ?? throw new InvalidOperationException(
            "This Herdr lane has no supervision state; resolve IHerdrLane from the request scope.");
}
