using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.SessionRunner;
using Shouldly;

namespace Antiphon.Tests.Application;

internal static class LandReceiptFixture
{
    internal static async Task<AgentTaskLandNotification> SeedAsync(AppDbContext db, Guid session, AgentTaskReplyTo replyTo = AgentTaskReplyTo.Session, string? detail = null, Guid? id = null, bool save = true)
    {
        var taskId = Guid.NewGuid();
        var task = new AgentTask { Id = taskId, RootTaskId = taskId, Title = "C467 receipt", Goal = "receipt fixture",
            WorkingDirectory = Path.GetTempPath(), Status = AgentTaskStatus.Succeeded, ReplyTo = replyTo,
            ParentSessionId = session, CreatedAt = DateTime.UtcNow };
        var request = new AgentTaskLandRequest { Id = Guid.NewGuid(), TaskId = taskId, ReplyTo = replyTo,
            ParentSessionId = session, RequestedAt = DateTime.UtcNow, LastEvaluatedAt = DateTime.UtcNow, LastProgressAt = DateTime.UtcNow,
            State = LandRequestState.Completed, IsPending = false };
        var terminal = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = taskId, LandRequestId = request.Id, IsLandTerminal = true,
            Type = AgentTaskEventType.LandRefused, At = DateTime.UtcNow,
            Detail = detail ?? "distinct beginning\n" + string.Join("\n", Enumerable.Range(0, 50).Select(i => $"line {i}: preserved outcome evidence and immutable payload")) + "\ndistinct final tail" };
        request.TerminalEventId = terminal.Id;
        task.CurrentLandRequestId = request.Id;
        var note = LandNotificationPayload.Create(request, terminal, LandNotificationKind.Outcome);
        // CARD-1705: a caller that needs a fixed scan order names the row id; the body keeps its generated header.
        if (id is Guid fixedId) note.Id = fixedId;
        db.AgentTasks.Add(task);
        db.AgentTaskLandRequests.Add(request);
        db.AgentTaskEvents.Add(terminal);
        db.AgentTaskLandNotifications.Add(note);
        if (save) await db.SaveChangesAsync();
        return note;
    }
}
