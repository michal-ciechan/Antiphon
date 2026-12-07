using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

/// <summary>What a Delegate schedule needs from task creation (GitHub #98): create a task, and ask whether one is still open.</summary>
public interface IScheduledDelegates
{
    /// <summary>Creates the task through ordinary admission with manual overrides disabled.</summary>
    Task<Guid> CreateAsync(CreateAgentTaskRequest request, CancellationToken ct);

    /// <summary>Whether the task is neither Succeeded, Failed nor Canceled.</summary>
    Task<bool> IsOpenAsync(Guid taskId, CancellationToken ct);
}

/// <summary>The owned task insertion transaction confirmed rollback before starting commit.</summary>
internal sealed class ScheduledAdmissionRolledBackException(Exception cause)
    : Exception("Scheduled task admission rolled back after PostgreSQL lock contention.", cause);

/// <summary>
/// Delegate schedules over <see cref="AgentTaskService"/> honor ordinary task admission and its refusals.
/// CARD-2194: each create runs in its own scope and database context. On the schedule service's context, a create whose save
/// failed left its task rows queued there, and the Failed fire record's own save then wrote them, outside the admission
/// transaction and with no <c>CreatedTaskId</c>. CARD-1729 Phase 9: the open-task read goes through
/// <see cref="IScheduledDelegatesStore"/> on the schedule service's own scope, as the context read did.
/// </summary>
public sealed class ScheduledDelegates(IServiceScopeFactory scopes, IScheduledDelegatesStore store) : IScheduledDelegates
{
    /// <summary>How a schedule stores its <see cref="CreateAgentTaskRequest"/>.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    internal static void ValidateForSave(CreateAgentTaskRequest? request)
    {
        var field = request switch
        {
            { IgnoreConcurrencyLimit: true } => nameof(CreateAgentTaskRequest.IgnoreConcurrencyLimit),
            { IgnoreSubscriptionQuota: true } => nameof(CreateAgentTaskRequest.IgnoreSubscriptionQuota),
            { IgnoreModelDisabled: true } => nameof(CreateAgentTaskRequest.IgnoreModelDisabled),
            { IgnoreRoutingPin: true } => nameof(CreateAgentTaskRequest.IgnoreRoutingPin),
            { AllowUnauthenticatedProvider: true } => nameof(CreateAgentTaskRequest.AllowUnauthenticatedProvider),
            _ => null,
        };
        if (field is not null)
        {
            var path = $"delegate.{JsonNamingPolicy.CamelCase.ConvertName(field)}";
            throw new ValidationException(path, $"{path} must be false for a Delegate schedule.");
        }

        if (WorkerRequestError(request) is { } error)
            throw error;
    }

    internal static ValidationException? WorkerRequestError(CreateAgentTaskRequest? request)
    {
        // A schedule uses fresh worker admission and lets routing resolve the launch alias.
        (string Field, string Rule)? violation = request switch
        {
            { Kind: not AgentTaskKind.Worker } => ("kind", "must be Worker"),
            {
                Role: not (AgentTaskRole.Investigate or AgentTaskRole.Plan or AgentTaskRole.TestDesign
                    or AgentTaskRole.Code or AgentTaskRole.Review or AgentTaskRole.Debug or AgentTaskRole.Docs
                    or AgentTaskRole.Test or AgentTaskRole.Coverage or AgentTaskRole.Commit or AgentTaskRole.Merge
                    or AgentTaskRole.Mutation or AgentTaskRole.Deploy or AgentTaskRole.Custom),
            } => ("role", "must be an ordinary worker role"),
            { FollowUpOnTask: not null } => ("followUpOnTask", "must be omitted"),
            { Model: not null } => ("model", "must be omitted"),
            { Agent: not null } => ("agent", "must be omitted"),
            { AgentId: not null } => ("agentId", "must be omitted"),
            _ => null,
        };
        if (violation is not { } invalid)
            return null;

        var path = $"delegate.{invalid.Field}";
        var detail = $"{path} {invalid.Rule} for a Delegate schedule.";
        return new ValidationException(path, detail, "scheduled_delegate_request_invalid", detail);
    }

    internal static async Task RefuseRoutingPinAsync(
        RoutingPinService? routingPins, AgentTaskRole role, Guid? cardId, CancellationToken ct)
    {
        if (routingPins is null)
            return;

        if (await routingPins.FindForScheduledAdmissionAsync(cardId, role, ct) is { } pin)
        {
            var detail = $"A Delegate schedule cannot use {RoutingPinService.Describe(pin, null)}.";
            throw new ValidationException("delegate.role", detail, "routing_pin_applies", detail);
        }
    }

    public async Task<Guid> CreateAsync(CreateAgentTaskRequest request, CancellationToken ct)
    {
        // Previously stored schedules can still carry manual admission overrides.
        request = request with
        {
            IgnoreConcurrencyLimit = false,
            IgnoreSubscriptionQuota = false,
            IgnoreModelDisabled = false,
            IgnoreRoutingPin = false,
            AllowUnauthenticatedProvider = false,
            RefuseIfExhausted = true,
        };
        await using var scope = scopes.CreateAsyncScope();
        var tasks = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        return (await tasks.CreateScheduledAsync(request, ct)).Id;
    }

    public Task<bool> IsOpenAsync(Guid taskId, CancellationToken ct) => store.IsTaskOpenAsync(taskId, ct);
}
