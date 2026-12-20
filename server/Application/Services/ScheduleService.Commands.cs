using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.RepoCommands;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #257: the Command kind. A fire reads the command from the repo's <c>.antiphon/commands.yaml</c> at the default branch head,
/// picks where it runs (the server, a named runner, or any runner that matches its <c>os</c> and <c>needs</c>), records the SHA and hands
/// the run to <see cref="ScheduleCommandQueue"/>; the schedule fire worker never waits on a command. The run's end is recorded on the
/// fire row (exit code, duration, log tail, the JSON last line) and a changed or failed run is a Needs me item until someone marks it
/// seen. Never retried, as with every schedule kind.
/// </summary>
public sealed partial class ScheduleService
{
    /// <summary>A running command fire older than this (the longest timeout plus margin) no longer blocks the next one.</summary>
    internal static readonly TimeSpan CommandStaleAfter = RepoCommandsFile.MaxTimeout + TimeSpan.FromMinutes(30);

    /// <summary>The slack a runner gets past a command's own timeout before the server stops waiting.</summary>
    internal static readonly TimeSpan CommandFollowSlack = TimeSpan.FromMinutes(15);

    private static readonly Regex RepoPattern = new("^[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}$", RegexOptions.CultureInvariant);
    private static readonly Regex CommandNamePattern = new("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);

    /// <summary>GitHub #257: a Command schedule runs code, so only an admin person, or a BYOA key acting for one, may make, change or fire it.</summary>
    private static void RequireMayRunCommands(SchedulePrincipal principal)
    {
        if (principal.IsAdmin && principal.Kind != ScheduleCreatorKind.Task)
            return;
        throw new ForbiddenException(
            $"A Command schedule runs code: only an admin (or a BYOA key acting for one) may make, change or fire one; {principal.Describe()} may not.",
            "schedule_command_forbidden");
    }

    internal static ScheduledCommandRequest? CommandRequestOf(Schedule schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule.CommandRequestJson))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ScheduledCommandRequest>(schedule.CommandRequestJson, ScheduledDelegates.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ScheduleCommandRunDto? CommandRunDtoOf(string? json) =>
        RepoCommandRun.FromJson(json) is { } run
            ? new ScheduleCommandRunDto(run.Where, run.Verdict, run.ExitCode, run.TimedOut, run.Error, run.DurationMs, run.Display, run.LogTail, run.LastLine,
                run.Report?.Status, run.Report?.Summary, run.Report?.Links ?? [])
            : null;

    /// <summary>
    /// GitHub #257: a Command schedule's request. The repo, the command's name and the runner are checked here; when it is saved
    /// (<paramref name="persist"/>) the command must be declared at the default branch head, and a named runner that is connected must
    /// have opted in, allow the repo and match the command's <c>os</c> and <c>needs</c>. A preview reports the same as warnings.
    /// </summary>
    private async Task ApplyCommandFieldsAsync(Schedule row, ScheduledCommandRequest? request, bool persist, List<string>? warnings, CancellationToken ct)
    {
        const string field = nameof(CreateScheduleRequest.Command);
        if (request is null)
            throw new ValidationException(field, "A Command schedule needs command: { repo, command, runner }.");
        var repo = request.Repo?.Trim() ?? "";
        var name = request.Command?.Trim() ?? "";
        var runner = string.IsNullOrWhiteSpace(request.Runner) ? ScheduledCommandRequest.Server : request.Runner.Trim();
        // GitHub #256: the direct desktop runner is listed as "local"; "desktop" (its catalogue row) names the same runner.
        if (RunnerRequestIntent.IsDesktopAlias(runner))
            runner = PhoneHomeProtocol.LocalRunnerId;
        if (!RepoPattern.IsMatch(repo))
            throw new ValidationException(field, $"command.repo must be owner/name; '{request.Repo}' is not.");
        if (!CommandNamePattern.IsMatch(name))
            throw new ValidationException(field, $"command.command names an entry of {RepoCommandsFile.FilePath} (lower-case letters, digits, '.', '_', '-'); '{request.Command}' is not one. The API never takes command text.");
        if (_commandCatalog is null || _commandHosts is null)
            throw new ValidationException(field, "This server does not run Command schedules.");

        if (runner == ScheduledCommandRequest.Server)
        {
            var server = await _commandHosts.DescribeAsync(runner, ct);
            if (server is not { OptedIn: true })
                throw new ValidationException(field, "This server does not run commands itself (Schedules:CommandsOnServer is off): name a runner, or any.");
        }
        else if (runner != ScheduledCommandRequest.AnyRunner && !_commandHosts.KnownRunnerIds.Contains(runner, StringComparer.Ordinal))
        {
            throw new ValidationException(field,
                $"command.runner is server, any, or a runner id; no runner is called '{runner}' (known: {string.Join(", ", _commandHosts.KnownRunnerIds.DefaultIfEmpty("none"))}).");
        }

        var normalized = request with { Repo = repo, Command = name, Runner = runner };
        if (persist || warnings is not null)
        {
            var problems = new List<string>();
            var head = await _commandCatalog.AtHeadAsync(normalized.Host, repo, ct);
            if (head.Sha is null)
            {
                problems.Add($"The command cannot be checked: {head.Error}.");
            }
            else if (head.File.Find(name, out var why) is not { } definition)
            {
                problems.Add($"At {head.Branch} {RepoCommandRun.Short(head.Sha)}: {why}");
            }
            else if (runner is not (ScheduledCommandRequest.Server or ScheduledCommandRequest.AnyRunner)
                     && await _commandHosts.DescribeAsync(runner, ct) is { Connected: true } target
                     && TargetRefusal(target, repo, definition) is { } refusal)
            {
                problems.Add(refusal);
            }
            else if (runner == ScheduledCommandRequest.Server && await _commandHosts.DescribeAsync(runner, ct) is { } server
                     && RepoCommandExecutor.Refusal(definition, server.Os, server.Tags) is { } serverRefusal)
            {
                problems.Add($"On the server: {serverRefusal}");
            }

            if (problems.Count > 0)
            {
                if (persist)
                    throw new ValidationException(field, string.Join(" ", problems));
                warnings!.AddRange(problems);
            }
        }

        row.CommandRequestJson = JsonSerializer.Serialize(normalized, ScheduledDelegates.Json);
        row.SkipIfPreviousOpen = !normalized.AllowOverlap;
    }

    /// <summary>Why <paramref name="target"/> may not run <paramref name="definition"/> of <paramref name="repo"/>; null when it may.</summary>
    internal static string? TargetRefusal(RepoCommandTarget target, string repo, RepoCommandDefinition definition)
    {
        if (!target.OptedIn)
        {
            return target.IsServer
                ? "This server does not run commands itself (Schedules:CommandsOnServer is off)."
                : RunnerRequestIntent.IsDesktopAlias(target.Where)
                    ? $"Runner '{target.Where}' has not opted in to Command schedules (SessionRunner:ScheduledCommands:Enabled with a repo, and, as the direct desktop runner, a readable SessionRunner:WorkspaceSlotSecretPath)."
                    : $"Runner '{target.Where}' has not opted in to Command schedules (SessionRunner:ScheduledCommands:Enabled).";
        }

        if (!target.Allows(repo))
            return $"Runner '{target.Where}' does not run commands of {repo} (its SessionRunner:ScheduledCommands:Repos).";
        return RepoCommandExecutor.Refusal(definition, target.Os, target.Tags) is { } refusal ? $"On {target.Where}: {refusal}" : null;
    }

    private async Task<(string Effect, string Spend)> DescribeCommandPreviewAsync(Schedule schedule, List<string> warnings, CancellationToken ct)
    {
        var request = CommandRequestOf(schedule);
        if (request is null)
            return ("no command request", "none");
        var where = request.Runner switch
        {
            ScheduledCommandRequest.Server => "on the server",
            ScheduledCommandRequest.AnyRunner => "on any connected runner that has opted in, allows the repo and matches its os and needs",
            var id => $"on runner '{id}'",
        };
        string what;
        if (_commandCatalog is null)
        {
            what = $"'{request.Command}'";
        }
        else
        {
            var head = await _commandCatalog.AtHeadAsync(request.Host, request.Repo, ct);
            if (head.Sha is null)
            {
                warnings.Add($"The command cannot be checked now: {head.Error}.");
                what = $"'{request.Command}'";
            }
            else if (head.File.Find(request.Command, out var why) is not { } definition)
            {
                warnings.Add($"At {head.Branch} {RepoCommandRun.Short(head.Sha)}: {why} A fire will be refused.");
                what = $"'{request.Command}'";
            }
            else
            {
                what = $"'{request.Command}' ({definition.Display}; {definition.Os}"
                    + (definition.Needs.Count > 0 ? $", needs {string.Join(", ", definition.Needs)}" : "")
                    + $", timeout {RepoCommandRun.FormatDuration((long)definition.Timeout.TotalMilliseconds)}) from {RepoCommandsFile.FilePath} at {head.Branch} {RepoCommandRun.Short(head.Sha)}";
                if (request.Runner is not (ScheduledCommandRequest.Server or ScheduledCommandRequest.AnyRunner) && _commandHosts is not null)
                {
                    var target = await _commandHosts.DescribeAsync(request.Runner, ct);
                    if (target is null)
                        warnings.Add($"No runner is called '{request.Runner}'.");
                    else if (!target.Connected)
                        warnings.Add($"Runner '{request.Runner}' is not connected now; a fire then is refused.");
                    else if (TargetRefusal(target, request.Repo, definition) is { } refusal)
                        warnings.Add(refusal);
                }
            }
        }

        warnings.Add("Each fire reads the command at the default branch head then, records that SHA, and runs it in a scratch worktree at it.");
        if (schedule.SkipIfPreviousOpen)
            warnings.Add("A fire is skipped while the previous fire's command is still running.");
        return ($"will run {what} of {request.Repo} {where} each fire; a changed or failed run raises a Needs me item; spend: none (no model calls)", "none");
    }

    /// <summary>
    /// GitHub #257: resolve the command at the default branch head, choose where it runs, record the SHA, and hand it to the command
    /// worker. A refusal (undeclared, no machine may run it) is recorded as Refused before anything runs.
    /// </summary>
    private async Task FireCommandAsync(Schedule schedule, FireClaim claim, CancellationToken ct)
    {
        if (_commandCatalog is null || _commandHosts is null || _commandQueue is null || CommandRequestOf(schedule) is not { } request)
        {
            await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.Failed,
                _commandCatalog is null ? "this server does not run Command schedules" : "the schedule has no command request", null, null, ct);
            return;
        }

        if (schedule.SkipIfPreviousOpen
            && await _store.FindPreviousFireAsync(schedule.Id, claim.FireNumber, ct) is { Outcome: ScheduleFireOutcome.CommandRunning } previous
            && UtcNow() - previous.ClaimedAt < CommandStaleAfter)
        {
            await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.SkippedPreviousOpen,
                $"the command from fire #{previous.FireNumber} is still running", null, null, ct);
            return;
        }

        var head = await _commandCatalog.AtHeadAsync(request.Host, request.Repo, ct);
        if (head.Sha is null)
        {
            await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.Refused, $"{request.Command}: {head.Error}; nothing ran", null, null, ct);
            return;
        }

        if (head.File.Find(request.Command, out var why) is not { } definition)
        {
            await CompleteCommandRefusalAsync(schedule.Id, claim.FireNumber, head.Sha, $"at {head.Branch} {RepoCommandRun.Short(head.Sha)}: {why} Nothing ran.", ct);
            return;
        }

        var (target, refusal) = await ChooseCommandTargetAsync(request, definition, ct);
        if (target is null)
        {
            await CompleteCommandRefusalAsync(schedule.Id, claim.FireNumber, head.Sha, refusal!, ct);
            return;
        }

        var fire = await _store.FindFireAsync(schedule.Id, claim.FireNumber, ct);
        var detail = $"running {request.Command} ({definition.Display}) at {head.Branch} {RepoCommandRun.Short(head.Sha)} on {target.Where}";
        if (fire is not null)
        {
            fire.Outcome = ScheduleFireOutcome.CommandRunning;
            fire.CommandSha = head.Sha;
            fire.Detail = detail;
        }

        schedule.LastOutcome = ScheduleFireOutcome.CommandRunning;
        schedule.LastOutcomeDetail = detail;
        schedule.UpdatedAt = UtcNow();
        await _unitOfWork.SaveAsync(ct);
        await PublishChangedAsync(schedule, ct);

        var job = new ScheduleCommandJob(schedule.Id, claim.FireNumber, Guid.NewGuid(), request.Repo, head.Sha, request.Command, target.Where, UtcNow(),
            definition.Timeout + CommandFollowSlack);
        if (!_commandQueue.TryEnqueue(job))
            await CompleteCommandAsync(job, RepoCommandRun.NotRun(job.Repo, job.Sha, job.Name, job.Where, "the command worker is not running"), ct);
    }

    /// <summary>The machine that runs the command: the server, the named runner, or the first connected runner that may; else why none may.</summary>
    private async Task<(RepoCommandTarget? Target, string? Refusal)> ChooseCommandTargetAsync(
        ScheduledCommandRequest request, RepoCommandDefinition definition, CancellationToken ct)
    {
        if (request.Runner != ScheduledCommandRequest.AnyRunner)
        {
            var target = await _commandHosts!.DescribeAsync(request.Runner, ct);
            if (target is null)
                return (null, $"no runner is called '{request.Runner}'. Nothing ran.");
            if (!target.Connected)
                return (null, $"runner '{request.Runner}' is not connected. Nothing ran.");
            return TargetRefusal(target, request.Repo, definition) is { } refusal ? (null, refusal) : (target, null);
        }

        var reasons = new List<string>();
        foreach (var id in _commandHosts!.KnownRunnerIds.Order(StringComparer.Ordinal))
        {
            if (await _commandHosts.DescribeAsync(id, ct) is not { Connected: true } target)
                continue;
            if (TargetRefusal(target, request.Repo, definition) is { } refusal)
                reasons.Add(refusal);
            else
                return (target, null);
        }

        return (null, reasons.Count == 0
            ? "no runner is connected. Nothing ran."
            : $"no connected runner may run it: {string.Join(" ", reasons)}");
    }

    private Task CompleteCommandRefusalAsync(Guid scheduleId, int fireNumber, string sha, string why, CancellationToken ct) =>
        CompleteCommandFireAsync(scheduleId, fireNumber, ScheduleFireOutcome.Refused, $"{why}", sha, null, ct);

    /// <summary>GitHub #257: records how a command run ended: CommandOk, CommandChanged or CommandFailed, with the run on the fire row.</summary>
    public Task CompleteCommandAsync(ScheduleCommandJob job, RepoCommandRun run, CancellationToken ct)
    {
        var outcome = run.Verdict switch
        {
            RepoCommandReport.Ok => ScheduleFireOutcome.CommandOk,
            RepoCommandReport.Changed => ScheduleFireOutcome.CommandChanged,
            _ => ScheduleFireOutcome.CommandFailed,
        };
        if (outcome != ScheduleFireOutcome.CommandOk)
            _logger.LogInformation("Command schedule {ScheduleId} #{FireNumber}: {Detail}", job.ScheduleId, job.FireNumber, run.Describe());
        return CompleteCommandFireAsync(job.ScheduleId, job.FireNumber, outcome, run.Describe(), job.Sha, run.ToJson(), ct);
    }

    private async Task CompleteCommandFireAsync(Guid scheduleId, int fireNumber, ScheduleFireOutcome outcome, string detail, string sha, string? runJson,
        CancellationToken ct)
    {
        // The fire row is tracked: CompleteFireAsync finds the same instance and saves these with the outcome.
        if (await _store.FindFireAsync(scheduleId, fireNumber, ct) is { } fire)
        {
            fire.CommandSha = sha;
            fire.CommandRunJson = runJson;
        }

        await CompleteFireAsync(scheduleId, fireNumber, outcome, detail, null, null, ct);
    }

    /// <summary>
    /// GitHub #257: the command worker holds runs in memory, so a fire still marked running when it starts was interrupted by a restart:
    /// it is recorded as failed (and so seen in Needs me), never run again.
    /// </summary>
    public Task<int> FailInterruptedCommandsAsync(CancellationToken ct) =>
        _store.FailRunningCommandsAsync(UtcNow(), "interrupted: the server restarted while the command ran; it is not run again", ct);

    /// <summary>GitHub #257: "Got it" on a changed or failed command run: its Needs me item clears.</summary>
    public async Task MarkFireSeenAsync(Guid scheduleId, int fireNumber, CancellationToken ct, SchedulePrincipal? principal = null)
    {
        var row = await _store.FindDetachedAsync(scheduleId, ct) ?? throw new NotFoundException(nameof(Schedule), scheduleId);
        if (principal is { IsAdmin: false } && !ScheduleAccess.IsCreator(principal, row))
            throw new ForbiddenException("Only the schedule's creator or an admin can mark its runs seen.", "schedule_target_forbidden");
        var fire = await _store.FindFireAsync(scheduleId, fireNumber, ct) ?? throw new NotFoundException(nameof(ScheduleFire), fireNumber);
        if (fire.SeenAt is not null)
            return;
        fire.SeenAt = UtcNow();
        fire.SeenBy = TrimTo((principal ?? SchedulePrincipal.Operator).CreatedByText(), MaxCreatedByLength);
        await _unitOfWork.SaveAsync(ct);
        if (await _store.FindTrackedAsync(scheduleId, ct) is { } schedule)
            await PublishChangedAsync(schedule, ct);
    }

    /// <summary>
    /// GitHub #257: the changed or failed command runs nobody has marked seen, for Needs me: the schedule's creator gets them ("me"); a
    /// schedule without a creator login goes to operators ("unowned").
    /// </summary>
    public async Task<List<NeedsMeItemDto>> CommandNeedsMeAsync(string? login, bool isOperator, CancellationToken ct)
    {
        var items = new List<NeedsMeItemDto>();
        if (string.IsNullOrWhiteSpace(login) && !isOperator)
            return items;
        var since = UtcNow() - TimeSpan.FromDays(Math.Max(1, _settings.CommandNoticeDays));
        foreach (var notice in await _store.ListCommandNoticesAsync(since, ct))
        {
            var mine = notice.CreatorLogin is { } creator && string.Equals(creator, login, StringComparison.OrdinalIgnoreCase);
            if (!mine && !(isOperator && notice.CreatorLogin is null))
                continue;
            var run = RepoCommandRun.FromJson(notice.CommandRunJson);
            var request = notice.CommandRequestJson is null ? null : JsonSerializer.Deserialize<ScheduledCommandRequest>(notice.CommandRequestJson, ScheduledDelegates.Json);
            var changed = notice.Outcome == ScheduleFireOutcome.CommandChanged;
            var link = $"/schedules?schedule={notice.ScheduleId:D}";
            var seen = new NeedsMeActionDto("schedule-fire-seen", "Got it", "POST", $"/api/schedules/{notice.ScheduleId:D}/fires/{notice.FireNumber}/seen",
                Body: new Dictionary<string, object?>());
            var open = new NeedsMeActionDto("open", "Open schedule", null, link);
            var actions = new List<NeedsMeActionDto> { seen, open };
            foreach (var url in (run?.Report?.Links ?? []).Take(3))
                actions.Add(new NeedsMeActionDto("open-link", url.Length > 60 ? url[..57] + "..." : url, null, url));
            var title = changed
                ? $"{notice.ScheduleName}: {run?.Report?.Summary ?? "the command reported a change"}"
                : $"{notice.ScheduleName} failed";
            var detail = run?.Describe() ?? notice.Detail;
            items.Add(new NeedsMeItemDto($"schedule-fire:{notice.ScheduleId:D}:{notice.FireNumber}", "Schedules",
                changed ? NeedsMeKind.JobReport : NeedsMeKind.JobFailed, Cap(title, 300), detail is null ? null : Cap(detail, 1000), link,
                notice.CompletedAt, changed ? null : "overdue", request?.Repo, null, notice.CreatorLogin, mine ? "me" : "unowned", seen, actions));
        }

        return items;
    }

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..(max - 3)] + "...";
}
