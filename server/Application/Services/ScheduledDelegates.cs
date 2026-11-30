using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Services;

/// <summary>What a Delegate schedule needs from task creation (GitHub #98): create a task, and ask whether one is still open.</summary>
public interface IScheduledDelegates
{
    /// <summary>Creates the task as <c>POST /api/agent-tasks</c> does for a manual caller; a refusal throws as it would there.</summary>
    Task<Guid> CreateAsync(CreateAgentTaskRequest request, CancellationToken ct);

    /// <summary>Whether the task is neither Succeeded, Failed nor Canceled.</summary>
    Task<bool> IsOpenAsync(Guid taskId, CancellationToken ct);
}

/// <summary>Delegate schedules over <see cref="AgentTaskService"/>: a fire is a manual (operator) creation, with every cap and refusal.</summary>
public sealed class ScheduledDelegates(AgentTaskService tasks, AppDbContext db) : IScheduledDelegates
{
    /// <summary>How a schedule stores its <see cref="CreateAgentTaskRequest"/>.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<Guid> CreateAsync(CreateAgentTaskRequest request, CancellationToken ct) =>
        (await tasks.CreateAsync(request, new AgentTaskService.Caller(null, null, string.Empty), ct)).Id;

    public Task<bool> IsOpenAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.Id == taskId
            && t.Status != AgentTaskStatus.Succeeded && t.Status != AgentTaskStatus.Failed && t.Status != AgentTaskStatus.Canceled, ct);
}
