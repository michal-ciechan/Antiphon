using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class RunnerWorktreeRetentionService
{
    public const string LaneDebugCensus = "RunnerDebugCensus";
    private const int MaxDebugPageRows = 200;

    public sealed record DebugCensusRow(string Name, string Verdict, string? Reason, Guid? TaskId,
        long? LogicalBytes, DateTime? NewestWriteUtc, double? AgeHours);

    public sealed record DebugCensusPage(string RunnerId, Guid RunId, string Root, DateTime ObservedAtUtc,
        bool Incomplete, string? Reason, string? Continuation, IReadOnlyList<DebugCensusRow> Candidates);

    public async Task<DebugCensusPage> RunDebugCensusAsync(string runnerId, string? continuation, CancellationToken ct)
    {
        if (runnerId.Length is < 1 or > 64 || WorkspaceRetentionNames.HasControlCharacter(runnerId))
            throw new ValidationException(nameof(runnerId), "Invalid runner id.");
        if (continuation is { Length: 0 or > DebugEvidenceRetentionRequest.MaxContinuationLength })
            throw new ValidationException(nameof(continuation), "Invalid Debug evidence census continuation.");
        var settings = _settings.CurrentValue;
        var started = Now();
        var requestId = Guid.NewGuid();
        var temp = settings.TempSweep;
        var rowLimit = Math.Min(temp.MaxEntriesPerTick, MaxDebugPageRows);
        var byteLimit = temp.MaxBytesPerTick;
        const string root = DebugEvidenceRetentionRequest.ProductionRoot;
        string? reason;
        PhoneHomeTempSweepResponse? response = null;
        if (!DebugCensusEnabled(settings, runnerId))
            reason = "debug_census_disabled";
        else
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromMinutes(6));
            try
            {
                var descriptor = await _runners.DescribeAsync(runnerId, budget.Token);
                if (descriptor?.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.DebugEvidenceCensusV1, StringComparer.Ordinal) != true)
                    reason = "debug_census_runner_unavailable";
                else
                {
                    var runner = (IPhoneHomeRunnerClient)_runners.Resolve(runnerId);
                    var request = new PhoneHomeTempSweepRequest(TempSweepModes.DryRun, requestId, temp.MinAgeHours,
                        rowLimit, byteLimit, Evidence: new([], temp.ReceiptAgeHours, temp.ExemptPaths.ToArray(),
                            Debug: new(temp.DebugEvidenceAgeDays, continuation)));
                    var reply = await runner.TempSweepAsync(request, budget.Token);
                    if (ValidDebugCensusResponse(reply, rowLimit, byteLimit))
                    {
                        response = reply;
                        reason = reply.Complete ? null : reply.Reason ?? "debug_census_incomplete";
                    }
                    else
                        reason = "debug_census_response_invalid";
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("Debug evidence census failed on {RunnerId} ({FailureType})", runnerId, ex.GetType().Name);
                reason = "debug_census_runner_unavailable";
            }
        }

        var observed = Now();
        var rows = response?.Candidates.Select(row => new DebugCensusRow(row.Name, row.Verdict, row.Reason, row.TaskId,
            row.NewestWriteUtc is null ? null : row.Bytes, row.NewestWriteUtc,
            row.NewestWriteUtc is { } newest ? (observed - newest).TotalHours : null)).ToArray() ?? [];
        var eligible = rows.Count(row => row.Verdict == TempSweepCodes.WouldRemove);
        var run = NewRun(requestId, runnerId, settings, execute: false);
        run.StartedAt = started;
        run.FinishedAt = observed;
        run.ActionBudget = 0;
        run.Candidates = rows.Length;
        run.Held = rows.Length - eligible;
        run.Scope = "debug-evidence-census:" + runnerId;
        _store.AddRun(run);
        Row(run, LaneDebugCensus, reason is null ? WorktreeResidueCandidateOutcome.Preview : WorktreeResidueCandidateOutcome.Deferred,
            reason ?? "debug_census_complete", null, root,
            FormattableString.Invariant($"incomplete={(reason is null ? "false" : "true")};rows={rows.Length};eligible={eligible};logicalBytes={rows.Where(row => row.Verdict == TempSweepCodes.WouldRemove).Sum(row => row.LogicalBytes ?? 0)}"),
            runnerId).OperationId = requestId;
        await _unitOfWork.SaveAsync(ct);
        return new(runnerId, run.Id, root, observed, reason is not null, reason, response?.Continuation, rows);
    }

    private static bool ValidDebugCensusResponse(PhoneHomeTempSweepResponse? reply, int rowLimit, long byteLimit)
    {
        if (reply is not { Mode: TempSweepModes.DryRun, Root: DebugEvidenceRetentionRequest.ProductionRoot,
                Removed: 0, RemovedBytes: 0, Unregistered.Count: 0 } || reply.Candidates is not { } candidates
            || candidates.Count > rowLimit || reply.Reason is { Length: > 80 }
            || reply.Continuation is { Length: 0 or > DebugEvidenceRetentionRequest.MaxContinuationLength }
            || reply.Complete && (reply.Continuation is not null || reply.Reason is not null)
            || reply.Truncated != (reply.Continuation is not null))
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in candidates)
        {
            if (row is null || row.Family != DebugEvidenceRetentionRequest.Family || row.Root != reply.Root
                || row.Name is not { Length: > 0 and <= 765 } || row.Name.Contains('/')
                || WorkspaceRetentionNames.HasControlCharacter(row.Name) || !names.Add(row.Name)
                || row.Bytes < 0 || row.Reason is { Length: > 80 })
                return false;
            if (row.Verdict == TempSweepCodes.Kept && !string.IsNullOrWhiteSpace(row.Reason))
                continue;
            if (row.Verdict != TempSweepCodes.WouldRemove || row.Reason is not null || row.NewestWriteUtc is null
                || row.TaskId is not { } owner || owner == Guid.Empty || row.Name != "task-" + owner.ToString("N")[..8]
                || row.Bytes > byteLimit)
                return false;
            byteLimit -= row.Bytes;
        }
        return true;
    }

    private static bool DebugCensusEnabled(RunnerWorktreeRetentionSettings settings, string runnerId) =>
        settings.Enabled && settings.TempSweep.Enabled && settings.TempSweep.EvidenceEnabled
        && settings.Runners.Contains(runnerId, StringComparer.Ordinal);
}
