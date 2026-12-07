using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

public sealed partial class ChannelBridgeService
{
    private const int WithheldIncidentPageSize = 64;
    private const int WithheldScanFailureThreshold = 3;
    private DateTime? _withheldCursorAt;
    private Guid _withheldCursorId;
    private int _withheldScanFailures;
    private Guid? _withheldFailureIncidentId;
    private bool _withheldFailureReported;

    // The withheld-incident scan SQL (the queue page, its cursor clause and end, and the candidate statement) moved
    // unchanged to ChannelBridgeStore (CARD-1729 Phase 9).

    /// <summary>Independent of the wake worker and the session queue semaphore; never flushes.</summary>
    internal async Task RunWithheldIncidentLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ScanWithheldChannelIncidentsAsync(ct);
                _withheldScanFailures = 0;
                _withheldFailureIncidentId = null;
                _withheldFailureReported = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Withheld channel incident scan failed; retrying");
                _withheldScanFailures = Math.Min(WithheldScanFailureThreshold, _withheldScanFailures + 1);
                if (_withheldScanFailures >= WithheldScanFailureThreshold && !_withheldFailureReported)
                {
                    try
                    {
                        await ReportWithheldScanFailureAsync(ct);
                        _withheldFailureReported = true;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception reportError)
                    {
                        _logger.LogWarning(reportError, "Withheld channel scan failure incident could not be saved; retrying");
                    }
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), _timeProvider, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task ReportWithheldScanFailureAsync(CancellationToken ct)
    {
        // The failed scan transaction has unwound. A small independent write can succeed even
        // when the indexed scan exceeds its deadline. If the database is unavailable too, the
        // loop retains this identity and retries; an uncertain commit cannot duplicate it.
        var id = _withheldFailureIncidentId ??= Guid.NewGuid();
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(TimeSpan.FromSeconds(5));
        var token = bound.Token;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IChannelBridgeStore>();
        await using var tx = await store.Work.BeginAsync(token);
        await store.SetWithheldScanTimeoutsAsync(token);
        var kind = (int)AgentIncidentKind.ChannelReplyLost;
        var severity = (int)AlertSeverity.Critical;
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var message = $"Channel bridge withheld-incident scan failed {WithheldScanFailureThreshold} consecutive passes. "
            + "Withheld input monitoring is degraded; inspect database load and channel bridge logs.";
        await store.InsertWithheldScanFailureIncidentAsync(id, kind, severity, message, now, token);
        await tx.CommitAsync(token);
        _logger.LogWarning("Raised channel withheld scan failure incident after {Count} consecutive failed passes",
            WithheldScanFailureThreshold);
    }

    internal async Task ScanWithheldChannelIncidentsAsync(CancellationToken ct)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(TimeSpan.FromSeconds(5));
        var token = bound.Token;
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var agedAt = now - TimeSpan.FromMinutes(Math.Max(0, _settings.AgedHoldIncidentMinutes));
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IChannelBridgeStore>();
        await using var tx = await store.Work.BeginAsync(token);
        // SKIP LOCKED handles row contention; these also bound relation locks and query work.
        await store.SetWithheldScanTimeoutsAsync(token);
        var page = await store.ListWithheldQueuePageAsync(agedAt, WithheldIncidentPageSize, _withheldCursorAt,
            _withheldCursorId, token);
        if (page.Count == 0)
        {
            _withheldCursorAt = null;
            return; // Wrap on the next tick, retaining a strict one-page work budget.
        }
        _withheldCursorAt = page[^1].FirstWithheldAt;
        _withheldCursorId = page[^1].Id;
        var candidates = await store.ListWithheldCandidatesAsync(agedAt, WithheldIncidentPageSize,
            page.Select(q => q.Id).ToArray(), token);
        var working = await store.IsWorkingBatchAsync(
            candidates.Select(c => c.SessionId).Distinct().ToArray(), WorkingReadCaller(), token);
        var eligible = candidates.Where(c => !working[c.SessionId]).ToList();
        if (eligible.Count == 0)
            return;

        foreach (var row in eligible)
        {
            store.AddIncident(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = row.AgentId,
                SessionId = row.SessionId,
                Kind = AgentIncidentKind.ChannelReplyLost,
                Severity = AlertSeverity.Critical,
                FailureReason = "ChannelInputWithheld",
                CreatedAt = now,
                Message = ColumnText.Clip(
                    $"Inbound message {row.Provider}:{row.ConversationId}/{row.NativeMessageId} is withheld: {row.LastWithholdReason}",
                    AgentIncident.MessageMaxLength),
            });
        }
        var inboundIds = eligible.Select(c => c.InboundId).ToArray();
        await store.StampInputWithheldIncidentAsync(inboundIds, now, token);
        await store.Work.SaveAsync(token);
        await tx.CommitAsync(token);
        _logger.LogInformation("Raised {Count} withheld channel incidents", eligible.Count);
    }

    /// <summary>
    /// CARD-1729 Phase 9: the tag-safe <c>file.member</c> caller the static
    /// <c>SessionMessageQueueService.IsWorkingBatchAsync</c> took from this file's <c>ScanWithheldChannelIncidentsAsync</c>.
    /// </summary>
    internal static string WorkingReadCaller(
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        SessionMessageQueueService.FallbackCaller(callerFile, callerMember);
}
