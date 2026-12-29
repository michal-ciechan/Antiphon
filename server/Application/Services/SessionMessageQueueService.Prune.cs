using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2878. One call cancels the stale notes a deaf session never got, so that its restart does not type them one after
/// another. A preview counts them; the confirmation names exactly that set, by its time, its last sequence number and a
/// digest of its ids. Later rows are not in it, and any other change refuses the confirmation with a fresh preview.
///
/// <para>The rows end as the single cancel ends them: Canceled, never deleted, so whatever hangs on them reads the same
/// state. Only never-typed notes are taken, and by default only of the origins in <see cref="PruneOrigins"/>. A person's
/// messages, scheduled prompts, notes about unfinished tasks, about landings that wait or were refused, about changed
/// instructions, and supervision notices stay unless named; briefs, answers to this session,
/// capacity waits and other rows that a part of Antiphon still owns always stay, and the single cancel remains for those.</para>
/// </summary>
public sealed partial class SessionMessageQueueService
{
    public const int PruneOlderThanHoursDefault = 24;
    private const string OpenTaskKind = "OpenTask";
    private const string OpenLandingKind = "OpenLanding";
    private const string FailedLandingKind = "FailedLanding";
    private const string InstructionsKind = "Instructions";
    private const string NoticeKind = "SupervisionNotice";

    /// <summary>How long a confirmation waits for the session's queue. A test shortens it.</summary>
    internal TimeSpan PruneLockWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long one statement of it may take, waiting for a row lock included. A test shortens it.</summary>
    internal TimeSpan PruneStatementTimeout { get; set; } = TimeSpan.FromSeconds(15);

    private string PruneStatementTimeoutText => PruneStatementTimeout.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture);

    /// <summary>Notes of these origins may go without being named. A new origin stays until somebody decides otherwise.</summary>
    private static readonly QueuedMessageOrigin[] PruneOrigins =
        [QueuedMessageOrigin.System, QueuedMessageOrigin.Check, QueuedMessageOrigin.Delegation];

    /// <summary>The kinds that stay unless a request names them.</summary>
    private static readonly string[] PruneNamedKinds =
        [nameof(QueuedMessageOrigin.Ui), nameof(QueuedMessageOrigin.Channel), nameof(QueuedMessageOrigin.Mention),
         nameof(QueuedMessageOrigin.Scheduled), OpenTaskKind,
         OpenLandingKind, FailedLandingKind, InstructionsKind, NoticeKind];

    private sealed record PruneScope(Guid SessionId, int Hours, IReadOnlyList<string> Include);

    public async Task<QueuePruneDto> PruneAsync(Guid sessionId, PruneQueueRequest request, string by, CancellationToken ct)
    {
        var hours = request.OlderThanHours ?? PruneOlderThanHoursDefault;
        if (hours is < 1 or > 8760)
            throw new ValidationException("olderThanHours", "The age must be from 1 to 8760 hours.");
        var named = request.Include ?? [];
        if (named.FirstOrDefault(n => !PruneNamedKinds.Contains(n, StringComparer.OrdinalIgnoreCase)) is { } unknown)
            throw new ValidationException("include", $"'{unknown}' is not one of {string.Join(", ", PruneNamedKinds)}.");
        var scope = new PruneScope(sessionId, hours, PruneNamedKinds.Where(k => named.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList());

        if (string.IsNullOrWhiteSpace(request.Confirm))
        {
            await using var services = _scopeFactory.CreateAsyncScope();
            var store = services.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            if (!await store.SessionExistsUntrackedAsync(sessionId, ct))
                throw new NotFoundException(nameof(AgentSession), sessionId);
            return (await PreviewAsync(store, scope, UtcNow(), ct)).Preview;
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 1000)
            throw new ValidationException("reason", "A reason of 1 to 1000 characters is required.");
        QueuePruneDto result;
        try { result = await ConfirmPruneAsync(scope, request.Confirm.Trim(), reason, by, ct); }
        catch (QueueStatementTimeoutException) { throw QueueBusy(); }
        await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
        return result;
    }

    private async Task<QueuePruneDto> ConfirmPruneAsync(PruneScope scope, string confirm, string reason, string by, CancellationToken ct)
    {
        var parts = confirm.Split('.');
        if (parts.Length != 3 || parts[2].Length != 64 || !parts[2].All(char.IsAsciiHexDigit)
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks > DateTime.MaxValue.Ticks
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var through))
            throw new ValidationException("confirm", "Pass the confirm value of a preview unchanged.");
        var cutoff = new DateTime(ticks, DateTimeKind.Utc);

        var sem = GetLock(scope.SessionId);
        if (!await sem.WaitAsync(PruneLockWait, ct))
            throw QueueBusy();
        try
        {
            await using var services = _scopeFactory.CreateAsyncScope();
            var store = services.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            return await store.WithinStatementTimeoutAsync(() => CancelAsync(store), ct);
        }
        finally { sem.Release(); }

        async Task<QueuePruneDto> CancelAsync(ISessionMessageQueueStore store)
        {
            await using var tx = await store.BeginAsync(ct);
            await store.SetLocalStatementTimeoutAsync(PruneStatementTimeoutText, ct);
            _ = await store.LockSessionRowAsync(scope.SessionId, ct)
                ?? throw new NotFoundException(nameof(AgentSession), scope.SessionId);
            var now = MicrosecondNow();
            // The record's id comes from the digest, so a confirmation whose answer was lost is answered again: from the record.
            var recordId = new Guid(Convert.FromHexString(parts[2])[..16]);
            if (await store.FindAuditAsync(recordId, ct) is { } done && RecordedCount(done, scope.SessionId) is { } count)
                return new QueuePruneDto(scope.SessionId, scope.Hours, scope.Include, cutoff, count, null, null, [],
                    new Dictionary<string, int>(), null, done.CreatedAt, AlreadyDone: true);

            var (rows, preview) = await PreviewAsync(store, scope, now, ct, cutoff, through);
            var ids = rows.Select(r => r.Id).ToList();
            if (!string.Equals(preview.Confirm, confirm, StringComparison.OrdinalIgnoreCase)
                || await store.CancelUntypedAsync(scope.SessionId, ids, now, ct) != ids.Count)
            {
                await tx.RollbackAsync(ct);
                var fresh = (await PreviewAsync(store, scope, UtcNow(), ct)).Preview;
                throw new ConflictException("The waiting notes changed since the preview. Nothing was canceled; look at the new preview.",
                    "queue_prune_changed", new Dictionary<string, object?> { ["preview"] = fresh });
            }

            store.Add(PruneRecord(recordId, scope.SessionId, now, ids.Count, by, reason));
            await store.SaveAsync(ct);
            await tx.CommitAsync(ct);
            _logger.LogInformation("Pruned {Count} waiting notes of session {SessionId}", ids.Count, scope.SessionId);
            return preview with { Confirm = null, CanceledAt = now };
        }
    }

    private static ConflictException QueueBusy() =>
        new("The session's queue is in use. Nothing was canceled; try again.", "session_queue_busy");

    /// <summary>The number that a record of this session names, or null for any other record.</summary>
    private static int? RecordedCount(AuditRecord record, Guid sessionId)
    {
        var key = PruneRow.RecordKey(sessionId) + " ";
        return record.Summary.StartsWith(key, StringComparison.Ordinal)
            && int.TryParse(record.Summary[key.Length..].Split(' ')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count : null;
    }

    private static AuditRecord PruneRecord(Guid id, Guid sessionId, DateTime now, int count, string by, string reason) => new()
    {
        Id = id, EventType = AuditEventType.ToolInvocation, CreatedAt = now,
        Summary = $"{PruneRow.RecordKey(sessionId)} {count} waiting note(s) canceled by {by}. Reason: {reason}"
    };

    // PostgreSQL stores microseconds. The record and its messages must carry the same instant.
    private DateTime MicrosecondNow() => new(UtcNow().Ticks / 10 * 10, DateTimeKind.Utc);

    private static async Task<(List<PruneRow> Rows, QueuePruneDto Preview)> PreviewAsync(
        ISessionMessageQueueStore store, PruneScope scope, DateTime now, CancellationToken ct,
        DateTime? cutoff = null, long through = long.MaxValue)
    {
        var before = cutoff ?? now.AddHours(-scope.Hours);
        var rows = new List<PruneRow>();
        var kept = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in await store.ListPruneRowsAsync(scope.SessionId, ct))
        {
            var why = WhyKept(row, now, before, through, scope.Include);
            if (why is null) rows.Add(row);
            else kept[why] = kept.GetValueOrDefault(why) + 1;
        }

        var kinds = rows.GroupBy(r => NamedKind(r) ?? (r.Land == PruneLand.Over ? "Landing" : r.Origin.ToString())).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new QueuePruneKindDto(g.Key, g.Count(), g.Min(r => r.CreatedAt), g.Max(r => r.CreatedAt),
                g.GroupBy(r => Age(now - r.CreatedAt)).ToDictionary(a => a.Key, a => a.Count())))
            .ToList();
        return (rows, new QueuePruneDto(scope.SessionId, scope.Hours, scope.Include, before, rows.Count,
            rows.Count == 0 ? null : rows.Min(r => r.CreatedAt), rows.Count == 0 ? null : rows.Max(r => r.CreatedAt),
            kinds, kept, rows.Count == 0 ? null : Confirmation(scope, before, rows)));
    }

    /// <summary>Why a row stays, or null for a stale note of Antiphon that nobody got.</summary>
    private static string? WhyKept(PruneRow row, DateTime now, DateTime before, long through, IReadOnlyList<string> include) =>
        row.Attempted ? "attempted"
        : row.Claimed ? "claimed"
        : row.HoldUntil > now ? "held"
        : row.CreatedAt > before || row.Sequence > through ? "newer"
        : NamedKind(row) is { } kind && !include.Contains(kind) ? kind
        : null;

    /// <summary>The name under which a row stays unless asked for, or null for an ordinary note of Antiphon.</summary>
    private static string? NamedKind(PruneRow row) =>
        row.Notice ? NoticeKind
        : row.Land == PruneLand.Open ? OpenLandingKind
        : row.Land == PruneLand.Failed ? FailedLandingKind
        : row.Instructions ? InstructionsKind
        : row.OpenTask ? OpenTaskKind
        : PruneOrigins.Contains(row.Origin) ? null : row.Origin.ToString();

    private static string Age(TimeSpan age) =>
        age.TotalDays < 1 ? "under1d" : age.TotalDays < 7 ? "1to7d" : age.TotalDays < 30 ? "7to30d" : "over30d";

    private static string Confirmation(PruneScope scope, DateTime before, List<PruneRow> rows)
    {
        var through = rows[^1].Sequence;
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"{scope.SessionId:N}|{scope.Hours}|{string.Join(",", scope.Include)}|{before.Ticks}|{through}");
        foreach (var row in rows) text.Append('|').Append(row.Id.ToString("N"));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        return string.Create(CultureInfo.InvariantCulture, $"{before.Ticks}.{through}.{digest}");
    }

    /// <summary>Canceled messages of the session with their text and, where recorded, who canceled them and why.</summary>
    public async Task<CanceledNotePageDto> ListCanceledNotesAsync(
        Guid sessionId, long since, int limit, CancellationToken ct, bool unread = false)
    {
        since = Math.Max(0, since);
        limit = Math.Clamp(limit <= 0 ? PendingNotePageDefault : limit, 1, PendingNotePageMax);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        if (!await store.SessionExistsUntrackedAsync(sessionId, ct))
            throw new NotFoundException(nameof(AgentSession), sessionId);
        var rows = await store.ListCanceledNotesAsync(sessionId, since, limit + 1, unread, UtcNow(), ct);
        var page = new List<CanceledNoteDto>();
        var bytes = 0L;
        foreach (var row in rows)
        {
            bytes += Encoding.UTF8.GetByteCount(row.Body);
            if (page.Count == limit || page.Count > 0 && bytes > PendingNotePageMaxBytes) break;
            page.Add(row);
        }
        return new CanceledNotePageDto(sessionId, since, page.Count == 0 ? since : page[^1].Sequence, rows.Count > page.Count, page);
    }
}
