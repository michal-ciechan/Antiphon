using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2787. Before an agent gets a new process, the runners that recorded its earlier conversations are asked
/// whether one of those processes still lives. The routing client lists the local runner only, so a conversation
/// written off here could go on working on another runner beside its replacement.
/// </summary>
/// <remarks>
/// A runner that answers decides. One that does not answer holds the start only for the conversation the agent
/// points at: the pointer moves past it only with proof or with the caller's accepted risk, so an older one is not
/// asked about again. Accepting never overrides a process that a runner reports alive.
/// </remarks>
internal sealed class EarlierSessionGuard(
    ISessionRunnerDirectory? directory, PhoneHomeLaunchPolicy? phoneHome, IAgentControlStore store,
    AgentSessionService sessions, TimeProvider clock)
{
    public const string AliveCode = "standing_resume_target_active";
    public const string NoAnswerCode = "standing_resume_runner_unavailable";
    /// <summary>The runner cannot answer until its configuration or retirement changes, so waiting does not help.</summary>
    public const string UnverifiedCode = "standing_resume_runner_unverified";

    public static bool IsRemote(EarlierSession session) =>
        !string.IsNullOrWhiteSpace(session.RunnerId) && session.RunnerId != PhoneHomeProtocol.LocalRunnerId;

    /// <summary>The local and the remote check share it.</summary>
    public static bool IsAlive(SessionRunnerSessionDto process) =>
        process.Status != "Exited" && process.ExitCode is null && process.ExitSignal is not > 0;

    public static ConflictException Alive(Guid sessionId, string? runnerId) => new(
        $"Conversation {sessionId:D} still has a live process on runner '{runnerId ?? RunnerPlatformWire.DesktopId}'. "
        + "Nothing was started, because two processes would work in this agent's name. "
        + $"Stop it with POST /api/sessions/{sessionId:D}/kill, then retry.", AliveCode);

    /// <summary>
    /// Returns the conversation whose unknown process the caller accepted, or null when nothing is unknown.
    /// <paramref name="earlier"/> holds no conversation with a recorded exit, so an agent without such a one
    /// causes no request.
    /// </summary>
    public async Task<EarlierSession?> RequireGoneAsync(
        IReadOnlyList<EarlierSession> earlier, Guid? pointer, bool accept, TimeSpan timeout, CancellationToken ct)
    {
        var byRunner = earlier.Where(IsRemote).GroupBy(s => s.RunnerId!, StringComparer.Ordinal).ToArray();
        if (byRunner.Length == 0)
            return null;

        using var deadline = new CancellationTokenSource(timeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var answers = await Task.WhenAll(byRunner.Select(group => AskAsync(group.Key, linked.Token, ct)));

        EarlierSession? unknown = null;
        var answered = false;
        for (var i = 0; i < byRunner.Length; i++)
        {
            if (answers[i] is { } listed)
            {
                var live = listed.Where(IsAlive).Select(p => p.SessionId).ToHashSet();
                if (byRunner[i].FirstOrDefault(s => live.Contains(s.Id)) is { } alive)
                    throw Alive(alive.Id, alive.RunnerId);
            }
            if (byRunner[i].FirstOrDefault(s => s.Id == pointer) is { } current)
                (unknown, answered) = (current, answers[i] is not null);
        }

        if (unknown is null)
            return null;
        // A launch in its sign-in probes is in no list yet (CARD-0683). The stop owed for it is the evidence.
        var stopOwed = await sessions.OwesStopAsync(unknown, ct);
        if (answered ? !stopOwed : await IsSettledAsync(unknown, stopOwed, ct))
            return null;
        if (accept)
            return unknown;
        throw Unverified(unknown, answered);
    }

    private async Task<IReadOnlyList<SessionRunnerSessionDto>?> AskAsync(string runnerId, CancellationToken bounded, CancellationToken ct)
    {
        try
        {
            return directory is not null
                && await directory.GetInventoryAsync(runnerId, bounded).WaitAsync(bounded) is RunnerInventory.Available available
                    ? available.Sessions : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The end was established while the runner could still say so, or by an operator's forced retirement.</summary>
    private async Task<bool> IsSettledAsync(EarlierSession session, bool stopOwed, CancellationToken ct)
    {
        var runner = session.RunnerId!;
        if (session.FailureReason?.StartsWith(RunnerRetireService.RetiredByOperator(runner), StringComparison.Ordinal) == true)
            return true;
        // A disconnected runner is retired on silence alone, which says nothing about its processes.
        if (directory?.DrainState(runner) is { RetiredAt: { } retired, RetireReason: not RunnerRetireService.IdleDisconnected }
            && retired.UtcDateTime >= session.StartedAt)
            return true;
        if (stopOwed)
            return false;
        return session.Status == SessionStatus.Failed
                && session.FailureReason is SessionReconciliationService.RunnerUnknownSessionReason or AgentSessionService.MissingRuntimeReason
            || await store.HasIncidentAsync(session.Id, AgentIncidentKind.RunnerSlotForceReleased,
                RunnerSlotService.DeferredKillAudit(runner, session.Id, SessionGeneration.Normalize(session.StartedAt)), ct);
    }

    private HttpException Unverified(EarlierSession session, bool answered)
    {
        var runner = session.RunnerId!;
        var retired = directory?.DrainState(runner)?.RetiredAt is not null;
        var configured = phoneHome is null || phoneHome.IsRunnerBound(runner);
        var why = answered
            ? $"A stop of conversation {session.Id:D} is still owed to runner '{runner}'"
            : $"Runner '{runner}' {(!configured ? "is no longer configured" : retired ? "is retired" : "does not answer")}";
        var wait = answered ? "Retry in a few minutes, when the stop is confirmed."
            : !configured ? $"Configure '{runner}' again and retry."
            : retired ? $"Clear the drain of '{runner}', let it connect and retry."
            : $"Retry when '{runner}' is back.";
        var message = $"{why}, so conversation {session.Id:D} may still have a live process there. Nothing was started. {wait} "
            + "Or send the start again with \"acceptUnverifiedRunner\":true. You then accept that both may work at the same time, "
            + $"in the same files and accounts, until '{runner}' is back and Antiphon stops the old one.";
        return answered || configured && !retired
            // The inner timeout makes automatic recovery wait and retry, as for any runner that is away.
            ? new ServiceUnavailableException(message, NoAnswerCode, new TimeoutException(why))
            : new ConflictException(message, UnverifiedCode);
    }
}
