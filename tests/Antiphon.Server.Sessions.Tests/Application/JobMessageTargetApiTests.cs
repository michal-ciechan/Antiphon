using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2932: <c>POST /api/sessions/{id}/messages</c> with a <c>taskId</c> and <c>attempt</c> reaches the queue's job check
/// (the cases themselves are in SessionMessageQueueServiceTests). A message for an older attempt is a 409
/// <c>job_worker_changed</c> and nothing is queued; an attempt without its task is a 422.
/// </summary>
[Category("Integration")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerTestSession)]
public sealed class JobMessageTargetApiTests(AntiphonWebAppFactory factory)
{
    [Test]
    public async Task A_message_for_an_older_attempt_of_the_job_is_refused_and_nothing_is_queued()
    {
        var (session, task) = await SeedAsync();
        using var client = factory.CreateClient();

        using var refused = await client.PostAsJsonAsync($"/api/sessions/{session}/messages",
            new { body = "for the first attempt", taskId = task, attempt = 1 });
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().ShouldBe("job_worker_changed");

        using var orphan = await client.PostAsJsonAsync($"/api/sessions/{session}/messages", new { body = "no task", attempt = 2 });
        orphan.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await orphan.Content.ReadAsStringAsync());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == session)).ShouldBe(0);
    }

    private async Task<(Guid Session, Guid Task)> SeedAsync()
    {
        var session = Guid.NewGuid();
        var task = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AgentSessions.Add(new AgentSession
        {
            Id = session, DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
            Cwd = Path.GetTempPath(), Cols = 120, Rows = 30, CreatedAt = now, StartedAt = now, LastSeenAt = now,
        });
        db.AgentTasks.Add(new AgentTask
        {
            Id = task, RootTaskId = task, Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Plan, Title = "job", Goal = "g",
            WorkingDirectory = Path.GetTempPath(), Status = AgentTaskStatus.Working, ReplyTo = AgentTaskReplyTo.Session,
            AgentSessionId = session, ParentSessionId = session, Attempt = 2, CreatedAt = now,
        });
        await db.SaveChangesAsync();
        return (session, task);
    }
}
