using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Live, persisted admission budgets for the desktop and configured remote runners. A write is one transaction that
/// serializes every budget writer on the <c>antiphon-host-budget</c> advisory lock (CARD-1729 Phase 9 slice: the
/// transaction, the lock and the rows reach the database through ports).
/// </summary>
public sealed class HostBudgetService(
    IHostBudgetStore budgets, IUnitOfWork unitOfWork, IAdvisoryLocks locks, ISessionRunnerDirectory runners, IOptions<DelegationSettings> settings,
    TimeProvider clock, IServiceProvider? services = null)
{
    public IReadOnlyList<string> KnownHostIds =>
        new[] { "local" }.Concat(runners.KnownRunnerIds.Where(id => id != "local"))
            .Distinct(StringComparer.Ordinal).ToArray();

    public async Task<IReadOnlyList<HostLimit>> ListAsync(CancellationToken ct)
    {
        var rows = await budgets.ListAsync(ct);
        return KnownHostIds.Select(id => Limit(id, rows.GetValueOrDefault(id))).ToArray();
    }

    public async Task<HostLimit> EffectiveAsync(string hostId, CancellationToken ct)
    {
        RequireKnown(hostId);
        var row = await budgets.FindAsync(hostId, ct);
        return Limit(hostId, row);
    }

    public async Task<HostLimit> UpsertAsync(string hostId, int? maxInFlight, string? reason, CancellationToken ct)
    {
        RequireKnown(hostId);
        if (maxInFlight is < 0 or > 512)
            throw new ValidationException("maxInFlight", "Must be between 0 and 512, or null to clear.");
        var why = reason?.Trim() ?? "";
        if (why.Length is < 1 or > 400)
            throw new ValidationException("reason", "A reason of 1 to 400 characters is required.");

        await using var tx = await unitOfWork.BeginAsync(ct);
        await locks.AcquireAsync(BudgetLock, ct);
        var row = await budgets.FindTrackedAsync(hostId, ct);
        var old = row?.MaxInFlight;
        if (row is null)
        {
            row = new HostBudget { HostId = hostId };
            budgets.Add(row);
        }
        row.MaxInFlight = maxInFlight;
        row.Reason = why;
        row.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        row.Revision++;
        var result = Limit(hostId, row);
        budgets.AddAudit(new AgentIncident
        {
            Id = Guid.NewGuid(), Kind = AgentIncidentKind.HostBudgetChanged,
            Severity = AlertSeverity.Info, CreatedAt = row.UpdatedAt,
            Message = $"Host '{hostId}' budget {Describe(old)} -> {Describe(maxInFlight)} " +
                $"(effective {Describe(result.Effective)}, runner declares {Describe(result.Declared)}): {why}"
        });
        await unitOfWork.SaveAsync(ct);
        await tx.CommitAsync(ct);
        OrchestratorInstructionsSignal.Fire(services, $"host-budget {hostId}");
        return result;
    }

    /// <summary>The advisory lock every budget writer takes, hashed by name as <c>hashtext('antiphon-host-budget')</c>.</summary>
    public const string BudgetLock = "antiphon-host-budget";

    private HostLimit Limit(string id, HostBudget? row)
    {
        var declared = id == "local" ? null : runners.DeclaredCapacity(id);
        var configured = row?.MaxInFlight;
        var effective = id == "local"
            ? configured ?? settings.Value.MaxConcurrentTasks
            : configured is null ? declared : declared is null ? configured : Math.Min(configured.Value, declared.Value);
        return new HostLimit(id, configured, declared, effective,
            configured is not null ? "budget" : id == "local" ? "config" : "runner",
            row?.Reason, row?.UpdatedAt, row?.Revision ?? 0);
    }

    private void RequireKnown(string hostId)
    {
        if (!KnownHostIds.Contains(hostId, StringComparer.Ordinal))
            throw new NotFoundException("Host", hostId);
    }

    private static string Describe(int? value) => value?.ToString() ?? "default";
}
