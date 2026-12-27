using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public class AgentTaskLivenessTests
{
    [Test]
    public void ClassifyFailure_empty_stopped_without_operator_source_is_StoppedBeforeFirstPrompt()
    {
        var sessionId = Guid.NewGuid();
        var snapshot = new AgentTaskLiveness.SessionSnapshot(
            SessionStatus.Stopped, DateTime.UtcNow, null, SessionTerminationSource.Unknown);

        var result = AgentTaskLiveness.ClassifyFailure(sessionId, snapshot, hasTranscriptEntries: false);

        result.FailureCode.ShouldBe(AgentTaskFailureCode.StoppedBeforeFirstPrompt);
        result.Reason.ShouldContain("StoppedBeforeFirstPrompt");
        result.Reason.ShouldNotContain("operator");
        result.Reason.ShouldContain(sessionId.ToString());
    }

    /// <summary>CARD-2787: the confirmed end on a stopped row says that the process is gone, not why the task failed.</summary>
    [Test]
    [Arguments(SessionTerminationSource.Unknown)]
    [Arguments(SessionTerminationSource.OperatorRequest)]
    public void ClassifyFailure_does_not_take_a_confirmed_end_for_a_cause(SessionTerminationSource source)
    {
        var id = Guid.NewGuid();
        AgentTaskLiveness.DeadSessionFailure Classify(string? reason) => AgentTaskLiveness.ClassifyFailure(
            id, new AgentTaskLiveness.SessionSnapshot(SessionStatus.Stopped, null, reason, source), hasTranscriptEntries: false);

        Classify(SessionEndProof.Runner).ShouldBe(Classify(null));
        Classify(SessionEndProof.Operator).ShouldBe(Classify(null));
    }

    [Test]
    public void ClassifyFailure_empty_stopped_with_OperatorRequest_names_the_source()
    {
        var snapshot = new AgentTaskLiveness.SessionSnapshot(
            SessionStatus.Stopped, DateTime.UtcNow, null, SessionTerminationSource.OperatorRequest);

        var result = AgentTaskLiveness.ClassifyFailure(Guid.NewGuid(), snapshot, hasTranscriptEntries: false);

        result.FailureCode.ShouldBeNull();
        result.Reason.ShouldContain("operator request");
        result.Reason.ShouldNotContain("StoppedBeforeFirstPrompt");
    }

    [Test]
    public void ClassifyFailure_process_exit_and_legacy_unknown_are_not_operator_stops()
    {
        foreach (var source in new[]
                 {
                     SessionTerminationSource.ProcessExit,
                     SessionTerminationSource.Unknown,
                     SessionTerminationSource.PolicyRefresh,
                 })
        {
            var result = AgentTaskLiveness.ClassifyFailure(
                Guid.NewGuid(),
                new AgentTaskLiveness.SessionSnapshot(SessionStatus.Stopped, DateTime.UtcNow, null, source),
                hasTranscriptEntries: false);

            result.FailureCode.ShouldBe(AgentTaskFailureCode.StoppedBeforeFirstPrompt, source.ToString());
            result.Reason.ShouldNotContain("operator");
        }
    }

    [Test]
    public void ClassifyFailure_names_SystemRequest_and_ProcessExit_and_reserves_not_recorded_for_Unknown()
    {
        var system = AgentTaskLiveness.ClassifyFailure(
            Guid.NewGuid(),
            new AgentTaskLiveness.SessionSnapshot(
                SessionStatus.Stopped, DateTime.UtcNow, null, SessionTerminationSource.SystemRequest),
            hasTranscriptEntries: false);
        // CARD-2798: Antiphon ended it, so the launch did not fail and its retry is no repeat.
        system.FailureCode.ShouldBeNull();
        system.Reason.ShouldNotContain("operator");
        system.Reason.ShouldContain("SystemRequest");
        system.Reason.ShouldNotContain("not recorded");

        var process = AgentTaskLiveness.ClassifyFailure(
            Guid.NewGuid(),
            new AgentTaskLiveness.SessionSnapshot(
                SessionStatus.Stopped, DateTime.UtcNow, null, SessionTerminationSource.ProcessExit, ExitCode: 0),
            hasTranscriptEntries: false);
        process.FailureCode.ShouldBe(AgentTaskFailureCode.StoppedBeforeFirstPrompt);
        process.Reason.ShouldContain("ProcessExit");
        process.Reason.ShouldContain("exit code 0");
        process.Reason.ShouldNotContain("not recorded");

        var unknown = AgentTaskLiveness.ClassifyFailure(
            Guid.NewGuid(),
            new AgentTaskLiveness.SessionSnapshot(
                SessionStatus.Stopped, DateTime.UtcNow, null, SessionTerminationSource.Unknown),
            hasTranscriptEntries: false);
        unknown.FailureCode.ShouldBe(AgentTaskFailureCode.StoppedBeforeFirstPrompt);
        unknown.Reason.ShouldContain("not recorded");
    }

    [Test]
    public void ClassifyFailure_preserves_an_existing_session_failure_reason()
    {
        var snapshot = new AgentTaskLiveness.SessionSnapshot(
            SessionStatus.Failed, DateTime.UtcNow, "the pty-host exited (code 1)");

        var result = AgentTaskLiveness.ClassifyFailure(Guid.NewGuid(), snapshot, hasTranscriptEntries: false);

        result.FailureCode.ShouldBeNull();
        result.Reason.ShouldContain("the pty-host exited (code 1)");
        result.Reason.ShouldNotContain("StoppedBeforeFirstPrompt");
    }

    [Test]
    public void ClassifyFailure_ProviderSignInRequired_is_AuthenticationRequired_with_reason_verbatim()
    {
        const string reason =
            "ProviderSignInRequired: Grok opened on its sign-in screen — run grok login";
        var snapshot = new AgentTaskLiveness.SessionSnapshot(
            SessionStatus.Failed,
            DateTime.UtcNow,
            reason,
            SessionTerminationSource.SystemRequest,
            LaunchBlock: SessionLaunchBlock.ProviderSignInRequired);

        var result = AgentTaskLiveness.ClassifyFailure(Guid.NewGuid(), snapshot, hasTranscriptEntries: false);

        result.FailureCode.ShouldBe(AgentTaskFailureCode.AuthenticationRequired);
        result.Reason.ShouldContain(reason);
        result.Reason.ShouldNotContain("StoppedBeforeFirstPrompt");
    }
}
