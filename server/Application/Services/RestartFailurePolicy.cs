using System.Data.Common;
using System.Net.Sockets;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>Retry pacing evidence never grants permission to replace a conversation.</summary>
public sealed class RestartFailurePolicy
{
    public RestartFailureKind Classify(Exception exception)
    {
        var chain = Flatten(exception).ToArray();
        if (chain.Any(e => e is DbException { IsTransient: true }
            or HttpRequestException or SocketException or IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException
            // CARD-0679 D-5: a lost phone-home socket is pacing evidence, never permission to replace a
            // conversation.
            or PhoneHomeTransportException or ServiceUnavailableException { Code: PhoneHomeProblemTypes.Unavailable }
            // CARD-0679 D-8: a remote launch whose transport retries ran out.
            or RemoteLaunchTransportLostException
            // CARD-2787: the start waits for an earlier process on another runner; no resume was tried.
            or EarlierSessionConflictException
            // CARD-2790: the named tab is not free yet; no resume was tried.
            or PaneOccupiedException))
            return RestartFailureKind.Infrastructure;
        if (chain.Any(e => e is ResumeTargetMissingException))
            return RestartFailureKind.ContinuityUnavailable;
        if (chain.Any(e => e is AgentLaunchBlockedException or ArgumentException
            or System.ComponentModel.Win32Exception
            // CARD-0679 R5 repair 2 (review 18f52a40): the runner confirmed the launch's process ran and
            // exited before it was ready. A process failure, so it charges ConsecutiveFailures.
            or RemoteLaunchAlreadyExitedException))
            return RestartFailureKind.LaunchOrProcessFailure;
        return RestartFailureKind.Unknown;
    }

    private IEnumerable<Exception> Flatten(Exception exception)
    {
        yield return exception;
        var children = exception is AggregateException aggregate ? aggregate.InnerExceptions
            : exception.InnerException is { } inner ? new[] { inner }.AsEnumerable() : [];
        foreach (var child in children)
            foreach (var item in Flatten(child)) yield return item;
    }

    /// <param name="serverOutage">
    /// GitHub #188: the attempt ended while the server was down (<c>ServerBootClock.EndedWhileServerDown</c>). An
    /// unclassified or process end is then charged as infrastructure: pacing evidence, never a failed resume.
    /// </param>
    public bool Observe(AgentSupervisionState state, AgentSession session, bool serverOutage = false)
    {
        if (session.Status is not (SessionStatus.Stopped or SessionStatus.Failed)) return false;
        var kind = session.RestartFailureKind ?? (session.InteractiveLaunchCompletedAt is not null
            && session.TerminationSource == SessionTerminationSource.ProcessExit
                ? RestartFailureKind.LaunchOrProcessFailure : RestartFailureKind.Unknown);
        if (serverOutage && kind is RestartFailureKind.Unknown or RestartFailureKind.LaunchOrProcessFailure)
            kind = RestartFailureKind.Infrastructure;
        return ConsumeGeneration(state, session, kind);
    }

    /// <summary>Shared by terminal observation and failure after a committed launch reservation.</summary>
    public bool ConsumeGeneration(AgentSupervisionState state, AgentSession session, RestartFailureKind kind)
    {
        if (state.LastObservedRestartSessionId == session.Id
            && state.LastObservedRestartStartedAt == session.StartedAt) return false;
        if (state.LastAutomaticResumeSessionId == session.Id
            && state.LastAutomaticResumeStartedAt == session.StartedAt
            && kind is RestartFailureKind.Unknown or RestartFailureKind.LaunchOrProcessFailure
            && session.TerminationSource != SessionTerminationSource.OperatorRequest
            // Failed boot cleanup also writes SystemRequest. Its typed failure remains evidence;
            // an unclassified system stop does not prove a failed resume.
            && (session.RestartFailureKind is not null
                || session.TerminationSource is SessionTerminationSource.Unknown or SessionTerminationSource.ProcessExit))
            state.AutomaticResumeFailures = Math.Min(state.AutomaticResumeFailures, int.MaxValue - 1) + 1;
        state.LastObservedRestartSessionId = session.Id;
        state.LastObservedRestartStartedAt = session.StartedAt;
        Charge(state, kind);
        return true;
    }

    public void ResetAutomaticEpisode(AgentSupervisionState state)
    {
        state.AutomaticResumeFailures = 0;
        state.LastAutomaticResumeSessionId = null;
        state.LastAutomaticResumeStartedAt = null;
        state.AutomaticFreshConsumed = false;
        state.AutomaticFreshAlertedHoldAt = null;
    }

    public void Charge(AgentSupervisionState state, RestartFailureKind kind)
    {
        if (kind == RestartFailureKind.ContinuityUnavailable) return;
        state.RestartBackoffFailures = Math.Min(state.RestartBackoffFailures, int.MaxValue - 1) + 1;
        if (kind == RestartFailureKind.LaunchOrProcessFailure)
            state.ConsecutiveFailures = Math.Min(state.ConsecutiveFailures, int.MaxValue - 1) + 1;
        if (kind is RestartFailureKind.Unknown or RestartFailureKind.LaunchOrProcessFailure)
            state.ContinuityResumeFailures = Math.Min(state.ContinuityResumeFailures, int.MaxValue - 1) + 1;
    }
}
