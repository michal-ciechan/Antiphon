using System.Collections.Concurrent;
using System.Security.Cryptography;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2436 D-2: which census rule a reset preview applies. <see cref="Stale"/> is the 24-hour idle rule
/// (<c>restart-session-runner --kill-sessions</c>, and an operator retire without the expendable grant).
/// <see cref="Expendable"/> is the orchestrator's <c>--expendable-leftovers</c>: every session at least a day old, and
/// <c>AlwaysOn</c> refuses the preview. <see cref="OperatorExpendable"/> is the same with the operator's grant, so an
/// <c>AlwaysOn</c> seat may be included.
/// </summary>
public enum RunnerResetAdmission
{
    Stale = 0,
    Expendable = 1,
    OperatorExpendable = 2,
}

/// <summary>
/// One live session in a reset census. <see cref="ServerKnown"/> false is <c>server=absent</c>: the runner lists it and the
/// server has no non-terminal row. <see cref="StartedAtUtc"/> is the runner's clock when the runner lists the session.
/// <see cref="Refusal"/> is null when the session is admitted.
/// </summary>
public sealed record RunnerResetSession(
    Guid SessionId,
    bool ServerKnown,
    DateTime StartedAtUtc,
    double AgeHours,
    string? RunnerStatus,
    string? AgentStatus,
    SessionStatus? ServerStatus,
    IReadOnlyList<RunnerResetTaskRow> Tasks,
    bool AlwaysOn,
    bool Young,
    string? Refusal)
{
    /// <summary><c>server=known</c> or <c>server=absent</c>.</summary>
    public string Server => ServerKnown ? "known" : "absent";

    // The runner clock used for age can differ from the server generation.
    internal RunnerResetSessionRow? ServerRow { get; init; }
}

/// <summary>A preview: the census, whether it is admitted, and the one-time operation id an apply must present.</summary>
public sealed record RunnerResetPreview(
    string OperationId,
    string RunnerId,
    string Admission,
    bool AllowYounger,
    bool Admitted,
    bool InventoryAvailable,
    IReadOnlyList<string> Refusals,
    IReadOnlyList<RunnerResetSession> Sessions,
    IReadOnlyList<Guid> QueuedTaskIds,
    string CensusDigest,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// A reset census. <see cref="Digest"/> covers who is alive and what binds them (ids, server side, start, statuses, tasks,
/// AlwaysOn, queued unbound tasks, whether the inventory was read), never the ages, so an apply that recomputes it refuses
/// when the census changed rather than when the clock moved.
/// </summary>
public sealed record RunnerResetCensus(
    string RunnerId,
    RunnerResetAdmission Admission,
    bool AllowYounger,
    bool InventoryAvailable,
    IReadOnlyList<RunnerResetSession> Sessions,
    IReadOnlyList<Guid> QueuedTaskIds)
{
    public IReadOnlyList<string> Refusals =>
        Sessions.Where(session => session.Refusal is not null).Select(session => session.Refusal!).ToList();

    public bool Admitted => Sessions.All(session => session.Refusal is null);

    public string Digest
    {
        get
        {
            var lines = new List<string> { $"runner={RunnerId}", $"inventory={InventoryAvailable}" };
            lines.AddRange(Sessions.Select(session => string.Join("|",
                session.SessionId.ToString("D"), session.Server, session.StartedAtUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                session.RunnerStatus ?? "-", session.AgentStatus ?? "-", session.ServerStatus?.ToString() ?? "-",
                session.AlwaysOn ? "always-on" : "-",
                string.Join(";", session.Tasks.OrderBy(task => task.TaskId)
                    .Select(task => $"{task.TaskId:D}:{task.Status}:{task.LandInFlight}")))));
            lines.AddRange(QueuedTaskIds.Select(id => $"queued={id:D}"));
            return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines)))).ToLowerInvariant();
        }
    }

    public RunnerResetPreview ToPreview(RunnerResetTicket ticket) => new(
        ticket.OperationId, RunnerId, Admission.ToString(), AllowYounger, Admitted, InventoryAvailable, Refusals, Sessions,
        QueuedTaskIds, Digest, ticket.ExpiresAtUtc);
}

/// <summary>An applied reset: the sessions the forced retire covered and the open tasks it failed.</summary>
public sealed record RunnerResetApplyResult(
    string OperationId, string RunnerId, IReadOnlyList<Guid> Killed, IReadOnlyList<Guid> FailedTasks);

/// <summary>The stored half of a preview. The operator token is never part of it.</summary>
public sealed record RunnerResetTicket(
    string OperationId,
    string RunnerId,
    string CensusDigest,
    RunnerResetAdmission Admission,
    bool AllowYounger,
    DateTimeOffset ExpiresAtUtc,
    string Reason,
    string Requester)
{
    internal RunnerResetCensus? Acknowledged { get; init; }
    internal DateTimeOffset? DrainedAt { get; init; }
}

/// <summary>
/// CARD-2436 D-3: the process singleton holding reset preview tickets. A ticket is one-time and expires
/// <see cref="Lifetime"/> after its preview; a server restart drops every ticket, so an apply after a restart refuses.
/// The retire endpoint is the only caller.
/// </summary>
public sealed class RunnerResetPreviewStore
{
    /// <summary>The Ready lifetime retire-temp already uses.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(900);

    /// <summary>Operation ids are this prefix plus 32 lowercase hex; a c1008 volume token cannot be presented here.</summary>
    public const string Prefix = "c2436";

    private readonly ConcurrentDictionary<string, RunnerResetTicket> _tickets = new(StringComparer.Ordinal);

    public static string NewOperationId() => Prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public RunnerResetTicket Issue(string runnerId, string digest, RunnerResetAdmission admission, bool allowYounger,
        DateTimeOffset now, string reason, string requester)
    {
        foreach (var expired in _tickets.Where(pair => pair.Value.ExpiresAtUtc <= now).Select(pair => pair.Key).ToList())
            _tickets.TryRemove(expired, out _);
        var ticket = new RunnerResetTicket(NewOperationId(), runnerId, digest, admission, allowYounger, now + Lifetime, reason, requester);
        _tickets[ticket.OperationId] = ticket;
        return ticket;
    }

    /// <summary>The ticket with this id, or null; nothing is consumed.</summary>
    public RunnerResetTicket? Find(string operationId) =>
        _tickets.TryGetValue(operationId, out var ticket) ? ticket : null;

    /// <summary>Consumes the ticket. Only one caller removes it, so a second apply of the same id refuses.</summary>
    public bool Consume(RunnerResetTicket ticket) =>
        _tickets.TryRemove(new KeyValuePair<string, RunnerResetTicket>(ticket.OperationId, ticket));

    // Only a failed database transaction after an acknowledged retire can restore a ticket.
    // Its original expiry stands and this operation can never send another retire.
    internal void RetrySave(RunnerResetTicket ticket, RunnerResetCensus census, DateTimeOffset? drainedAt) =>
        _tickets.TryAdd(ticket.OperationId, ticket with { Acknowledged = census, DrainedAt = drainedAt });
}
