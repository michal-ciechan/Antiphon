using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2787. Before an agent gets a new process, the remote runners that recorded its earlier conversations are asked
/// whether one of those processes still lives. The routing client lists the local runner only, so a conversation
/// written off here could go on working on another runner beside its replacement.
/// </summary>
/// <remarks>
/// A runner that answers decides. One that does not answer holds the start only for the conversation the agent
/// points at: the pointer moves past it only with proof or with the caller's accepted risk, so an older one is not
/// asked about again. Accepting never overrides a process that a runner reports alive.
/// A task that leaves its session for a new one follows the same rule (CARD-2798).
/// </remarks>
public sealed class EarlierSessionGuard(
    ISessionRunnerDirectory? directory, PhoneHomeLaunchPolicy? phoneHome, IAgentControlStore store,
    AgentSessionService sessions, TimeProvider clock)
{
    /// <summary>The runner cannot answer until its configuration or retirement changes, so waiting does not help.</summary>
    public const string UnverifiedCode = "standing_resume_runner_unverified";

    internal static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// CARD-2798: nobody is asked about a session on the desktop or about one with a recorded end. True when the row is
    /// live and its runner can take the stop: then the caller stops the session and calls <see cref="RequireStoppedAsync"/>.
    /// </summary>
    public async Task<bool> RequireSessionGoneAsync(Guid sessionId, EarlierSessionCall call, CancellationToken ct)
    {
        if (await FindWithoutEndAsync(sessionId, ct) is not { } session)
            return false;
        if (session.Status is not (SessionStatus.Stopped or SessionStatus.Failed))
            return await AskAboutLiveAsync(session, call, stopped: false, ct);
        await RequireGoneAsync([session], sessionId, call, AnswerLimit, ct);
        return false;
    }

    /// <summary>
    /// CARD-2798: the stop of a session is best-effort. Its task goes on only when the row has ended or the runner
    /// reports the end. The stop has already waited for the process, so this does not wait again.
    /// </summary>
    public async Task RequireStoppedAsync(Guid sessionId, EarlierSessionCall call, CancellationToken ct)
    {
        if (await FindWithoutEndAsync(sessionId, ct) is not { } session)
            return;
        if (session.Status is SessionStatus.Stopped or SessionStatus.Failed)
            await RequireGoneAsync([session], sessionId, call, AnswerLimit, ct);
        else
            await AskAboutLiveAsync(session, call, stopped: true, ct);
    }

    private async Task<EarlierSession?> FindWithoutEndAsync(Guid sessionId, CancellationToken ct) =>
        (await store.ListRemoteSessionsWithoutEndAsync(Guid.Empty, sessionId, ct)).SingleOrDefault();

    private async Task<bool> AskAboutLiveAsync(EarlierSession session, EarlierSessionCall call, bool stopped, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(AnswerLimit, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var answer = await AskAsync(directory, session.RunnerId, linked.Token, ct);
        var process = answer?.FirstOrDefault(s => s.SessionId == session.Id);
        var other = process?.AcceptedStartedAt is { } held && !SessionGeneration.Equal(held, session.StartedAt);
        var alive = process is not null && Lives(process);
        if (alive && other)
            throw Alive(session, process!);
        // Before the stop any answer will do. After it, a process in no list can be a launch in its sign-in probes.
        if (answer is not null && (!stopped || process?.AcceptedStartedAt is not null && !alive && !other))
            return true;
        var retirement = await store.FindRetiredRunnerAsync(session.RunnerId, ct);
        if (answer is null && IsSettled(session, stopOwed: true, retirement) || call.Accept && !alive)
            return false;
        throw Unverified(session, answer is not null, retirement is not null, call, stopped: true);
    }

    /// <summary>
    /// Returns the conversation whose unknown process the caller accepted, or null when nothing is unknown.
    /// <paramref name="earlier"/> holds no conversation with a recorded end, so an agent without such a one
    /// causes no request.
    /// </summary>
    public async Task<EarlierSession?> RequireGoneAsync(IReadOnlyList<EarlierSession> earlier, Guid? pointer,
        EarlierSessionCall call, TimeSpan timeout, CancellationToken ct)
    {
        var byRunner = earlier.GroupBy(s => s.RunnerId, StringComparer.Ordinal).ToArray();
        if (byRunner.Length == 0)
            return null;

        using var deadline = new CancellationTokenSource(timeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var answers = await Task.WhenAll(byRunner.Select(group => AskAsync(directory, group.Key, linked.Token, ct)));

        EarlierSession? unknown = null;
        var answered = false;
        for (var i = 0; i < byRunner.Length; i++)
        {
            foreach (var process in answers[i] ?? [])
                if (Lives(process)
                    && byRunner[i].FirstOrDefault(s => s.Id == process.SessionId) is { } alive)
                    throw Alive(alive, process);
            if (byRunner[i].FirstOrDefault(s => s.Id == pointer) is { } current)
                (unknown, answered) = (current, answers[i] is not null);
        }

        if (unknown is null)
            return null;
        // A launch in its sign-in probes is in no list yet (CARD-0683). The stop owed for it is the evidence.
        var stopOwed = await sessions.OwesStopAsync(unknown, ct);
        if (answered && !stopOwed)
            return null;
        var retirement = await store.FindRetiredRunnerAsync(unknown.RunnerId, ct);
        if (!answered && IsSettled(unknown, stopOwed, retirement))
            return null;
        return call.Accept ? unknown : throw Unverified(unknown, answered, retirement is not null, call);
    }

    internal static bool Lives(SessionRunnerSessionDto process) =>
        process.Status != "Exited" && process.ExitCode is null && process.ExitSignal is not > 0;

    /// <summary>What the runner lists, or null when it does not answer before <paramref name="bounded"/> ends.</summary>
    internal static async Task<IReadOnlyList<SessionRunnerSessionDto>?> AskAsync(
        ISessionRunnerDirectory? directory, string runnerId, CancellationToken bounded, CancellationToken ct)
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

    /// <summary>The end was established while the runner could still say so, or by an operator.</summary>
    private static bool IsSettled(EarlierSession session, bool stopOwed, SessionRunnerState? retirement) =>
        session.FailureReason?.StartsWith(RunnerRetireService.RetiredByOperator(session.RunnerId), StringComparison.Ordinal) == true
        // A disconnected runner is retired on silence alone, which says nothing about its processes.
        || retirement is { RetireReason: not RunnerRetireService.IdleDisconnected } && retirement.RetiredAt!.Value.UtcDateTime >= session.StartedAt
        || !stopOwed && (session.FailureReason?.EndsWith(SessionEndProof.Operator, StringComparison.Ordinal) == true
            || session.Status == SessionStatus.Failed && session.FailureReason
                is SessionReconciliationService.RunnerUnknownSessionReason or AgentSessionService.MissingRuntimeReason);

    private static EarlierSessionConflictException Alive(EarlierSession session, SessionRunnerSessionDto process) => new(
        $"Conversation {session.Id:D} still has a live process on runner '{session.RunnerId}'. "
        + "Nothing was started, because two processes would do the same work. "
        // The kill by session id stops the generation of the row and leaves any other one running.
        + (process.AcceptedStartedAt is { } held && !SessionGeneration.Equal(held, session.StartedAt)
            ? "It is another generation than the session row, so a kill of the session does not reach it. "
                + $"Stop it with POST /api/session-runners/{session.RunnerId}/slots/{session.Id:D}/release and a \"reason\", "
                + "which needs the operator token (X-Antiphon-Operator-Token), then retry."
            : $"Stop it with POST /api/sessions/{session.Id:D}/kill, then retry."), "standing_resume_target_active");

    private HttpException Unverified(EarlierSession session, bool answered, bool retired, EarlierSessionCall call,
        bool stopped = false)
    {
        var runner = session.RunnerId;
        var configured = phoneHome is null || phoneHome.IsRunnerBound(runner);
        var why = answered
            ? stopped ? $"The stop of conversation {session.Id:D} is on its way to runner '{runner}', but its end is not confirmed yet"
                : $"A stop of conversation {session.Id:D} is still owed to runner '{runner}'"
            : $"Runner '{runner}' {(!configured ? "is no longer configured" : retired ? "is retired" : "does not answer")}";
        var wait = answered ? "Wait a few minutes until the stop is confirmed"
            : !configured ? $"Configure '{runner}' again"
            : retired ? $"Clear the drain of '{runner}' and let it connect"
            : $"Wait until '{runner}' is back";
        var message = $"{why}, so conversation {session.Id:D} may still have a live process there. Nothing was started. "
            + $"{wait}, then send {call.Route} {{{call.Body}}}. "
            + "If that is not possible, first make sure on that host that the process is gone, then send "
            + $"{call.Route} {{{call.Body},\"acceptUnverifiedRunner\":true}} with the operator token (X-Antiphon-Operator-Token). "
            + "You then accept that both may work at the same time, in the same files and accounts, "
            + $"until '{runner}' is back and Antiphon stops the old one.";
        return answered || configured && !retired
            // The inner timeout makes automatic recovery wait and retry, as for any runner that is away.
            ? new ServiceUnavailableException(message, "standing_resume_runner_unavailable", new TimeoutException(why))
            : new ConflictException(message, UnverifiedCode);
    }
}

/// <summary>The caller's own request, so that a refusal can name the one to send next.</summary>
public readonly record struct EarlierSessionCall(string Route, string Body, bool Accept);
