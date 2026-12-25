using System.Globalization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0271: keeps the latest finished CI push run on master and projects one <see cref="AttentionKind.MasterCiFailed"/>
/// row while it is red. A newer green run, or a green rerun of the same run, clears it. No conclusive run in the
/// window (cancelled, still running) and an older run's late result change nothing. A failed or signed-out read is
/// neither green nor red: the last state stays and the log says so once per unreadable streak. Detection only: in
/// memory, so a restart shows nothing until the next read; nothing is rerun, dispatched or written to GitHub.
/// </summary>
public sealed class MasterCiSweep(IMasterCiRunReader reader, IOptions<MasterCiSweepSettings> settings, TimeProvider clock,
    ILogger<MasterCiSweep> logger)
{
    private readonly object _gate = new();
    private MasterCiRun? _latest;
    private DateTimeOffset? _redSince;
    private DateTimeOffset? _lastReadAt;
    private MasterCiReadOutcome? _unreadable;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!settings.Value.IsConfigured())
            return;

        var result = await reader.ReadAsync(cancellationToken);
        lock (_gate)
        {
            if (result.Outcome is not (MasterCiReadOutcome.Observed or MasterCiReadOutcome.NoConclusiveRun))
            {
                if (_unreadable is null)
                    logger.LogWarning("Master CI could not be read ({Outcome}); the master CI attention row keeps its last known state until a read succeeds",
                        result.Outcome);
                _unreadable = result.Outcome;
                return;
            }

            _unreadable = null;
            _lastReadAt = clock.GetUtcNow();
            if (result.Run is not { } run ||
                _latest is { } prior && (run.RunNumber, run.Attempt).CompareTo((prior.RunNumber, prior.Attempt)) < 0)
                return;

            _redSince = run.Conclusion == MasterCiConclusion.Success ? null : _redSince ?? run.UpdatedAt;
            _latest = run;
        }
    }

    public IReadOnlyList<AttentionItemDto> Attention()
    {
        var options = settings.Value;
        MasterCiRun? run;
        DateTimeOffset? since, readAt;
        MasterCiReadOutcome? unreadable;
        lock (_gate)
            (run, since, readAt, unreadable) = (_latest, _redSince, _lastReadAt, _unreadable);
        if (!options.IsConfigured() || run is null || since is null)
            return [];

        var conclusion = run.Conclusion switch
        {
            MasterCiConclusion.TimedOut => "timed_out",
            MasterCiConclusion.StartupFailure => "startup_failure",
            _ => "failure",
        };
        var number = run.RunNumber.ToString(CultureInfo.InvariantCulture);
        var attempt = run.Attempt.ToString(CultureInfo.InvariantCulture);
        var headline = $"CI run #{number} (attempt {attempt}) on master commit {run.HeadSha[..12]} ended {conclusion} at "
            + $"{run.UpdatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)}. "
            + $"The failed jobs are on the run page: {run.RunUrl}. A later green run clears this row.";
        if (unreadable is { } outcome)
            headline += $" GitHub could not be read since then ({outcome}); last read "
                + $"{readAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)}.";

        return
        [
            new AttentionItemDto(
                AttentionKind.MasterCiFailed, AlertSeverity.Error,
                null, null, null, null,
                $"Master CI red: run #{number}",
                headline,
                FormattableString.Invariant(
                    $"repository={options.Repository}; workflowId={options.WorkflowId}; runId={run.RunId}; runNumber={run.RunNumber}; ")
                    + FormattableString.Invariant($"attempt={run.Attempt}; sha={run.HeadSha}; conclusion={conclusion}; updatedAt={run.UpdatedAt:O}; ")
                    + FormattableString.Invariant($"lastReadAt={readAt:O}; read={unreadable?.ToString() ?? "ok"}; url={run.RunUrl}"),
                since.Value.UtcDateTime, null, [],
                ConditionKey: FormattableString.Invariant($"master-ci:{options.Repository}:{options.WorkflowId}:master")),
        ];
    }
}
