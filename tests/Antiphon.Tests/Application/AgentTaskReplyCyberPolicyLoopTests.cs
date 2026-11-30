using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class AgentTaskReplyIntegrationTests
{
    private const string CyberPolicyErrorText =
        "This request has been flagged for potentially high-risk cyber activity.";

    /// <summary>
    /// 2026-11-30 dev-loop investigation: Codex <c>cyber_policy</c> kills looped (Review 8310081d
    /// was killed 203 times in 354 minutes) because each stub is a new recovery row whose Unknown
    /// cap starts again at zero. The task-level cap resumes the first two kills and settles the
    /// third as Failed(<c>cyber_policy_loop</c>) with no further resume scheduled.
    /// </summary>
    [Test]
    public async Task Cyber_policy_third_kill_fails_the_task_instead_of_resuming()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId);
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        var service = CreateService();

        // Kill 1 (dispatch prompt) and kill 2 (the scheduled resume prompt): both resume.
        for (var kill = 1; kill <= 2; kill++)
        {
            await SeedApiErrorStubTurnAsync(
                sessionId, kill == 1 ? marker + "\n\nDo the thing." : marker + " Continue the work.",
                errorText: CyberPolicyErrorText, apiErrorClass: "cyber_policy", apiErrorStatus: null);
            await service.OnTurnEndAsync(sessionId, CancellationToken.None);

            await using var check = CreateContext();
            var open = await check.AgentTasks.SingleAsync(t => t.Id == task.Id);
            open.Status.ShouldBe(AgentTaskStatus.Working, $"cyber_policy kill {kill} is still resumed");
            var recovery = await LatestRecoveryAsync(check, sessionId);
            recovery.ResolvedAt.ShouldBeNull($"kill {kill} keeps its scheduled resume");
            recovery.NextAttemptAt.ShouldNotBeNull($"kill {kill} keeps its scheduled resume");
        }

        // Kill 3: no third resume.
        await SeedApiErrorStubTurnAsync(
            sessionId, marker + " Continue the work.",
            errorText: CyberPolicyErrorText, apiErrorClass: "cyber_policy", apiErrorStatus: null);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason.ShouldStartWith("cyber_policy_loop:");
        failed.FailureCode.ShouldBe(AgentTaskFailureCode.CyberPolicyLoop);
        failed.Result.ShouldBeNull();
        var last = await LatestRecoveryAsync(verify, sessionId);
        last.ResolvedReason.ShouldBe(ApiErrorRecoveryReasons.CyberPolicyLoop);
        last.ResolvedAt.ShouldNotBeNull("the third kill must not schedule a resume");
        last.NextAttemptAt.ShouldBeNull("the third kill must not schedule a resume");
        (await verify.ApiErrorRecoveries.CountAsync(
            r => r.AgentSessionId == sessionId && r.ResolvedAt == null && r.NextAttemptAt != null))
            .ShouldBe(0, "no recovery row of this session may still fire a resume");
        (await verify.AgentTaskEvents.CountAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.ApiErrorDeferred))
            .ShouldBe(2, "only the first two kills were deferred");

        var note = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation);
        note.Body.Split('\n')[0].ShouldContain("failure=cyber_policy_loop");
    }

    private static async Task<ApiErrorRecovery> LatestRecoveryAsync(
        Antiphon.Server.Infrastructure.Data.AppDbContext db, Guid sessionId) =>
        await db.ApiErrorRecoveries.AsNoTracking()
            .Where(r => r.AgentSessionId == sessionId)
            .OrderByDescending(r => r.StubSequence)
            .FirstAsync();
}
