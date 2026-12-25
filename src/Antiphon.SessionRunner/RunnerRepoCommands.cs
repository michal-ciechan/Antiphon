using System.Collections.Concurrent;
using Antiphon.RepoCommands;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;

namespace Antiphon.SessionRunner;

/// <summary>
/// GitHub #257: the runner's side of Command schedules (<see cref="PhoneHomeOperation.RunRepoCommand"/> and
/// <see cref="PhoneHomeOperation.RepoCommandStatus"/>). A start names a repo, a commit and a command; this runner runs it only when its
/// operator opted in (<c>SessionRunner:ScheduledCommands:Enabled</c>) and listed the repo with a checkout. The definition is read from
/// that checkout at the commit by <see cref="RepoCommandExecutor"/>, never taken from the server. The run belongs to the process, not the
/// connection: a reconnect does not stop it, and the result is kept for <see cref="RunnerScheduledCommandSettings.KeepResultsHours"/>.
/// </summary>
public sealed class RunnerRepoCommands
{
    /// <summary>A started run; its result carries when it finished, so expiry needs no continuation.</summary>
    private sealed record Entry(Task<(RepoCommandRun Run, DateTimeOffset FinishedAt)> Result);

    private readonly ConcurrentDictionary<Guid, Entry> _runs = new();
    private readonly RunnerScheduledCommandSettings _settings;
    private readonly string _runnerId;
    private readonly Func<IReadOnlyList<string>> _tags;
    private readonly Func<RepoCommandJob, CancellationToken, Task<RepoCommandRun>> _execute;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly CancellationToken _stopping;
    private readonly object _gate = new();

    /// <param name="tags">What this runner advertises (its capability features and session backends); a command's <c>needs</c> must be among them.</param>
    /// <param name="execute">Runs one job; <see cref="RepoCommandExecutor.RunAsync"/> in production, a fake in tests.</param>
    /// <param name="stopping">The process's stopping token: a run ends with the process, not with a connection.</param>
    public RunnerRepoCommands(RunnerScheduledCommandSettings settings, string runnerId, Func<IReadOnlyList<string>> tags,
        ILogger logger, TimeProvider? time = null, Func<RepoCommandJob, CancellationToken, Task<RepoCommandRun>>? execute = null,
        CancellationToken stopping = default)
    {
        _settings = settings;
        _runnerId = runnerId;
        _tags = tags;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _execute = execute ?? RepoCommandExecutor.RunAsync;
        _stopping = stopping;
    }

    /// <summary>
    /// GitHub #256: what a command's <c>needs</c> are matched against: the runner's capability features and session backends, plus
    /// <c>herdr</c> while this runner's herdr is on (<c>SessionRunner:Herdr:Enabled</c>, the switch the direct capabilities route
    /// advertises herdr from). The phone-home surface lists pty-host only, so without it a herdr command was refused on the runner even
    /// after the server's check passed.
    /// </summary>
    public static IReadOnlyList<string> CommandTags(RunnerCapabilitiesDto capabilities, bool herdrEnabled) =>
        (capabilities.Features ?? []).Concat(capabilities.SessionBackends ?? [])
            .Concat(herdrEnabled ? [SessionBackends.Herdr] : [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Whether this runner runs commands at all: switched on, with at least one repo.</summary>
    public bool Enabled => _settings.Enabled && Repos.Count > 0;

    /// <summary>The repos this runner runs commands for (advertised in its capabilities).</summary>
    public IReadOnlyList<string> Repos =>
        _settings.Repos.Where(r => !string.IsNullOrWhiteSpace(r.Repo) && !string.IsNullOrWhiteSpace(r.Checkout))
            .Select(r => r.Repo.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public PhoneHomeRepoCommandStatus Start(PhoneHomeRunRepoCommandRequest request)
    {
        Prune();
        if (_runs.TryGetValue(request.RunId, out var existing))
            return StatusOf(request.RunId, existing);
        if (Refusal(request) is { } why)
        {
            _logger.LogInformation("Refused repo command {Name} of {Repo} at {Sha}: {Why}", request.Name, request.Repo, Short(request.Sha), why);
            return Done(request.RunId, RepoCommandRun.NotRun(request.Repo, request.Sha, request.Name, _runnerId, why));
        }

        var checkout = _settings.Repos.First(r => string.Equals(r.Repo.Trim(), request.Repo, StringComparison.OrdinalIgnoreCase)).Checkout;
        var scratch = string.IsNullOrWhiteSpace(_settings.ScratchRoot) ? Path.Combine(Path.GetTempPath(), "antiphon-commands") : _settings.ScratchRoot!;
        var job = new RepoCommandJob(request.Repo, request.Sha, request.Name, _runnerId, checkout, scratch, _tags());
        lock (_gate)
        {
            if (_runs.TryGetValue(request.RunId, out existing))
                return StatusOf(request.RunId, existing);
            var running = _runs.Values.Count(e => !e.Result.IsCompleted);
            if (running >= Math.Max(1, _settings.MaxConcurrent))
            {
                return Done(request.RunId, RepoCommandRun.NotRun(request.Repo, request.Sha, request.Name, _runnerId,
                    $"This runner already runs {running} command(s), its SessionRunner:ScheduledCommands:MaxConcurrent. Nothing ran."));
            }

            _logger.LogInformation("Starting repo command {Name} of {Repo} at {Sha} (run {RunId})", request.Name, request.Repo, Short(request.Sha), request.RunId);
            var entry = new Entry(Task.Run(() => RunAsync(job), CancellationToken.None));
            _runs[request.RunId] = entry;
            return StatusOf(request.RunId, entry);
        }
    }

    public PhoneHomeRepoCommandStatus Status(Guid runId)
    {
        Prune();
        return _runs.TryGetValue(runId, out var entry) ? StatusOf(runId, entry) : new PhoneHomeRepoCommandStatus(runId, PhoneHomeRepoCommandStatus.Unknown);
    }

    private string? Refusal(PhoneHomeRunRepoCommandRequest request)
    {
        if (!_settings.Enabled)
            return "This runner does not run Command schedules' commands (SessionRunner:ScheduledCommands:Enabled is off).";
        if (request.Version != 1)
            return $"Unsupported request version {request.Version}.";
        if (!Repos.Contains(request.Repo, StringComparer.OrdinalIgnoreCase))
            return $"This runner does not run commands of {request.Repo} (SessionRunner:ScheduledCommands:Repos).";
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 64 || request.Name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')))
            return $"'{request.Name}' is not a command name.";
        if (request.Sha.Length is < 7 or > 64 || !request.Sha.All(Uri.IsHexDigit))
            return $"'{request.Sha}' is not a commit SHA.";
        return null;
    }

    private async Task<(RepoCommandRun Run, DateTimeOffset FinishedAt)> RunAsync(RepoCommandJob job)
    {
        var run = await RunCoreAsync(job);
        return (run, _time.GetUtcNow());
    }

    private async Task<RepoCommandRun> RunCoreAsync(RepoCommandJob job)
    {
        try
        {
            var run = await _execute(job, _stopping);
            _logger.LogInformation("Repo command {Name} of {Repo}: {Outcome}", job.Name, job.Repo, run.Describe());
            return run;
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return RepoCommandRun.NotRun(job.Repo, job.Sha, job.Name, job.Where, "The runner stopped while the command ran.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Repo command {Name} of {Repo} failed", job.Name, job.Repo);
            return RepoCommandRun.NotRun(job.Repo, job.Sha, job.Name, job.Where, $"The run failed: {ex.Message}");
        }
    }

    private void Prune()
    {
        var keep = TimeSpan.FromHours(Math.Max(1, _settings.KeepResultsHours));
        var now = _time.GetUtcNow();
        foreach (var (id, entry) in _runs)
        {
            if (entry.Result.IsCompletedSuccessfully && now - entry.Result.Result.FinishedAt > keep)
                _runs.TryRemove(id, out _);
        }
    }

    private static PhoneHomeRepoCommandStatus StatusOf(Guid runId, Entry entry) =>
        entry.Result.IsCompletedSuccessfully ? Done(runId, entry.Result.Result.Run) : new PhoneHomeRepoCommandStatus(runId, PhoneHomeRepoCommandStatus.Running);

    private static PhoneHomeRepoCommandStatus Done(Guid runId, RepoCommandRun run) =>
        new(runId, PhoneHomeRepoCommandStatus.Done, run.ExitCode, run.TimedOut, run.Error, run.DurationMs, run.LogTail, run.LastLine, run.Display);

    private static string Short(string sha) => sha.Length > 10 ? sha[..10] : sha;
}
