using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class AgentTaskReplyIntegrationTests
{
    /// <summary>
    /// CARD-0373 S4 review D-2: a Working delegate whose dispatch turn and timed resume both die
    /// on a passing error, a day later, is given up by the recovery sweep; the next settlement
    /// pass fails the task with that reason and tells its caller once.
    /// </summary>
    [Test]
    public async Task a_working_task_whose_session_is_given_up_fails_with_that_reason_and_tells_its_caller_once()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = await SeedSessionAsync(workspace.Path);
        var (task, sessionId) = await SeedDispatchedTaskAsync(workspace.Path, parentSessionId,
            t => t.Status = AgentTaskStatus.Working);
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        using var factory = new TestScopeFactory();
        AttachTerminal(factory, sessionId);
        var service = CreateService(factory);

        await SeedApiErrorStubTurnAsync(sessionId, marker + "\n\nDo the thing.",
            errorText: "API Error: 529 Overloaded.", apiErrorClass: "server_error", apiErrorStatus: 529);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        // The sweep sent that row its timed resume (a fake terminal would answer it healthily, so the
        // resume and its dying turn are seeded here, and the row records the send as the sweep does).
        await using (var sent = CreateContext())
            await sent.ApiErrorRecoveries.Where(r => r.AgentSessionId == sessionId)
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.AttemptCount, 1));
        await SeedApiErrorStubTurnAsync(sessionId, $"{marker} {new ApiErrorRecoverySettings().TransientPrompt}",
            errorText: "API Error: 529 Overloaded.", apiErrorClass: "server_error", apiErrorStatus: 529);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await using (var open = CreateContext())
            (await open.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Working);

        var dayLater = new FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(25));
        // The second row kept sending hourly resumes that never showed up; its last went out half an
        // hour ago, so the day is not a silence.
        var lastResume = dayLater.GetUtcNow().UtcDateTime.AddMinutes(-30);
        await using (var hourly = CreateContext())
            await hourly.ApiErrorRecoveries.Where(r => r.AgentSessionId == sessionId && r.ResolvedAt == null)
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.LastEnqueuedAt, lastResume));
        await new ApiErrorRecoveryService(
                factory, Queue(factory), factory.ServiceProvider.GetRequiredService<AgentSessionRuntime>(),
                Options.Create(new SupervisionSettings()), dayLater, NullLogger<ApiErrorRecoveryService>.Instance)
            .SweepAsync(CancellationToken.None);
        await using (var parked = CreateContext())
            (await LatestRecoveryAsync(parked, sessionId)).ResolvedReason.ShouldBe(ApiErrorRecoveryReasons.TransientParked);

        await service.OnTurnEndAsync(sessionId, CancellationToken.None);
        await service.OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason.ShouldNotBeNull().ShouldContain($"Recovery ended ({ApiErrorRecoveryReasons.TransientParked}).");
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Failed))
            .ShouldBe(1);
        var note = await verify.SessionQueuedMessages.SingleAsync(
            m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation);
        note.SourceTaskId.ShouldBe(task.Id);
        note.Body.ShouldContain(ApiErrorRecoveryReasons.TransientParked);
    }
}
