using System.Globalization;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class AgentTaskReplyIntegrationTests
{
    /// <summary>
    /// CARD-2719 item 3 (CARD-0731): a task that settles while a refinement sent to it is still
    /// queued tells its caller so, in the completion note's header block. A refinement the delegate
    /// did receive is not mentioned.
    /// </summary>
    [Test]
    public async Task C2719_settling_with_an_unread_refinement_says_so_in_the_completion()
    {
        using var workspace = new TempWorkspace();
        var parent = await SeedSessionAsync(workspace.Path);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, parent);
        var now = DateTime.UtcNow;
        var unread = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc).AddMinutes(-14);
        await using (var db = CreateContext())
        {
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session, Sequence = 1, Origin = QueuedMessageOrigin.Delegation,
                ConversationKey = MidTurnInterruptPolicy.ConversationKey(task.Id, Guid.NewGuid()),
                Body = "an earlier refinement", Status = QueuedMessageStatus.Sent, SentAt = unread.AddMinutes(-9),
                CreatedAt = unread.AddMinutes(-10), DeliveryVerdict = DeliveryVerdict.Delivered, DeliveryAttempts = 1,
            });
            // An ordinary refinement shares the task-input key with replies; its Refined event names it.
            var refined = new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, AgentSessionId = session, Type = AgentTaskEventType.Refined,
                Detail = "Caller refined the running task: use multiple runner ids", At = unread,
            };
            db.AgentTaskEvents.Add(refined);
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session, Sequence = 2, Origin = QueuedMessageOrigin.Delegation,
                ConversationKey = AgentTaskInputService.ConversationKey(task.Id, refined.Id),
                Body = "use multiple runner ids", Status = QueuedMessageStatus.Pending, CreatedAt = unread,
            });
            // A pending reply on the same key shape is not a refinement.
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session, Sequence = 3, Origin = QueuedMessageOrigin.Delegation,
                ConversationKey = AgentTaskInputService.ConversationKey(task.Id, Guid.NewGuid()),
                Body = "an answer", Status = QueuedMessageStatus.Pending, CreatedAt = unread.AddMinutes(1),
            });
            await db.SaveChangesAsync();
        }

        using var factory = NewDeliveryFactory();
        await SeedTurnAsync(session, DelegationReportFormatter.TaskMarker(task.Id) + "\n\nDo the thing.", "Plan written.");
        await CreateService(factory).OnTurnEndAsync(session, CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Succeeded);
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parent);
        var stamp = unread.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        note.NoteHeader.ShouldNotBeNull().ShouldContain($"A refinement sent at {stamp} was not read before this task settled");
        note.Body.ShouldContain($"A refinement sent at {stamp} was not read before this task settled");
        note.Body.ShouldNotContain(unread.AddMinutes(-10).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        note.Body.ShouldNotContain(unread.AddMinutes(1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
    }
}
