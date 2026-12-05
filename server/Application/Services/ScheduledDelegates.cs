using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

/// <summary>What a Delegate schedule needs from task creation (GitHub #98): create a task, and ask whether one is still open.</summary>
public interface IScheduledDelegates
{
    /// <summary>Creates the task as <c>POST /api/agent-tasks</c> does for a manual caller; a refusal throws as it would there.</summary>
    Task<Guid> CreateAsync(Guid fireId, CreateAgentTaskRequest request, CancellationToken ct);

    Task<bool> WasCreatedAsync(Guid fireId, CancellationToken ct);

    /// <summary>Whether the task is neither Succeeded, Failed nor Canceled.</summary>
    Task<bool> IsOpenAsync(Guid taskId, CancellationToken ct);
}

/// <summary>
/// Delegate schedules over <see cref="AgentTaskService"/>: a fire is a manual (operator) creation, with every cap and refusal.
/// CARD-2194: each create runs in its own scope and database context. On the schedule service's context, a create whose save
/// failed left its task rows queued there, and the Failed fire record's own save then wrote them, outside the admission
/// transaction and with no <c>CreatedTaskId</c>.
/// </summary>
public sealed class ScheduledDelegates(IServiceScopeFactory scopes, AppDbContext db) : IScheduledDelegates
{
    /// <summary>How a schedule stores its <see cref="CreateAgentTaskRequest"/>.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<Guid> CreateAsync(Guid fireId, CreateAgentTaskRequest request, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var tasks = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        try
        {
            return (await tasks.CreateScheduledTaskAsync(request, fireId, ct)).Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Another retry may have won, or the save may have committed before an error reached us.
            if (await WasCreatedAsync(fireId, ct))
                return fireId;
            throw;
        }
    }

    public Task<bool> WasCreatedAsync(Guid fireId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.Id == fireId, ct);

    public Task<bool> IsOpenAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.Id == taskId
            && t.Status != AgentTaskStatus.Succeeded && t.Status != AgentTaskStatus.Failed && t.Status != AgentTaskStatus.Canceled, ct);
}
