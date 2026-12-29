using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

public sealed class RowRequest
{
    public SourceEvidence Source { get; init; } = new();
    public Func<bool>? SourceBoundary { get; init; }
    public string? ExpectedSourceSha { get; init; }
    public string Name { get; init; } = "";
    public string? Project { get; init; }
    /// <summary>The build's name (BuildLabel), never a path.</summary>
    public string? OutputPath { get; init; }
    /// <summary>The hold on the worktree output that every child of this row runs under (WorktreeOutputLock.Handover).</summary>
    public string? OutputLock { get; init; }
    public string? Filter { get; init; }
    public string? Command { get; init; }
    public string ResultsDirectory { get; init; } = "";
    public string WorkingDirectory { get; init; } = "";
    public bool NoBuild { get; init; }
    public string? BuildStateOverride { get; init; }
    public int MinExecuted { get; init; } = 1;
    public List<string> Expect { get; init; } = [];
    public List<KeyValuePair<string, string>> Properties { get; init; } = [];
    internal IReadOnlyList<string>? ResolvedBuildProperties { get; init; }
    internal CheckpointBuildObservation.Attempt? BuildObservation { get; init; }
    public IReadOnlyList<string> KnownFlaky { get; init; } = [];
    public int Repeat { get; init; } = 1;
    public string Commit { get; init; } = new string('0', 40);
    public string Slot { get; init; } = "unavailable";
    public string? SlotReason { get; init; }
    public int WaitedSeconds { get; init; }
    public int MaxCpuCount { get; init; } = 4;
    public TimeSpan Deadline { get; init; } = TimeSpan.FromMinutes(15);
    public string? DotnetFileName { get; init; }
    public string? GitExecutable { get; init; }
    public Func<CancellationToken, Task>? BeforeLaunch { get; init; }
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public string? TimingRoot { get; init; }
    public TimingJournal? TimingJournal { get; init; }
    public string TimingProducer { get; init; } = "tool";
    public string? TimingRunId { get; init; }
    public int TimingAttempt { get; init; } = 1;
    public string? ProducingBuildId { get; init; }
    public string? TimingDiscoveryJson { get; init; }
    public string? TimingAssemblyHash { get; init; }
    // Each child's output line as it arrives (the row verb's console); the logs are written either way.
    public Action<string>? ChildOutput { get; init; }
    // Inherited environment names with these prefixes leave every child before the row's own are set (the row verb:
    // ANTIPHON_TEST_PHASE_, so a row started inside a journaled host never writes that host's root, CARD-1748).
    public IReadOnlyList<string> ClearedEnvironmentPrefixes { get; init; } = [];
    internal Action<string>? PipeHeld { get; set; }
}

public sealed class RowRunResult
{
    internal string? EvidenceRefusal { get; set; }
    public SourceEvidence Source { get; set; } = new();
    public string Id { get; set; } = "";
    public int ExitCode { get; set; }
    public string BuildState { get; init; } = "";
    public string Line { get; set; } = "";
    public string Output { get; init; } = "";
    public int Reruns { get; init; }
    public List<string> RerunLines { get; init; } = [];
    public string? TrxPath { get; init; }
    public TrxParseResult? Trx { get; init; }
    public bool TimedOut { get; init; }
    public string State { get; set; } = "";
    public string Slot { get; set; } = "";
    public string? SlotReason { get; set; }
    public int WaitedSeconds { get; set; }
    public double Seconds { get; set; }
    public double? ExecutedSeconds { get; set; }
    public double? WallSeconds { get; set; }
    public string? TerminalReason { get; set; }
    public RepeatEvidence? Repeat { get; set; }
    public PhaseTimings? Timings { get; set; }
    public string? JournalDiagnostic { get; set; }
}

public sealed class RowRunner
{
    private readonly IDriver _driver;
    private readonly IPlatform _platform;
    private readonly TimeProvider _time;
    private readonly CheckpointCleanupContext _outputContext;

    public RowRunner(IDriver driver, IPlatform platform, TimeProvider? timeProvider = null, CheckpointCleanupContext? outputContext = null)
    {
        _driver = driver;
        _platform = platform;
        _time = timeProvider ?? TimeProvider.System;
        _outputContext = outputContext ?? CheckpointCleanupDefaults.Context;
    }

    public async Task<RowRunResult> RunAsync(RowRequest request, TextWriter output, CancellationToken cancellationToken)
    {
        // Console and report.md, as the journal diagnostic.
        var held = new List<string>();
        request.PipeHeld = text =>
        {
            held.Add($"CHECKPOINT-PIPE {request.Name} {text}");
            output.WriteLine(held[^1]);
        };
        var result = await RunRowAsync(request, output, cancellationToken).ConfigureAwait(false);
        if (held.Count > 0)
            result.JournalDiagnostic = string.Join(Environment.NewLine, held.Prepend(result.JournalDiagnostic).Where(line => !string.IsNullOrEmpty(line)));
        return result;
    }

    private async Task<RowRunResult> RunRowAsync(RowRequest request, TextWriter output, CancellationToken cancellationToken)
    {
        TimingRowRecorder? timing = null;
        TimingOutcome? timingOutcome = null;
        try
        {
        async Task EnsureTimingAsync()
        {
            if (timing is not null)
                return;
            try
            {
                timing = TimingRowRecorder.TryCreate(request);
                if (timing is not null)
                    await timing.StartedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTimingFault(ex))
            {
            }
        }

        RowRunResult WithTiming(RowRunResult result, TimingOutcome outcome)
        {
            timingOutcome = outcome;
            return result;
        }

        var buffer = new StringWriter();
        var combined = new TeeWriter(output, buffer);
        if (!string.IsNullOrWhiteSpace(request.OutputPath)
            && !System.Text.RegularExpressions.Regex.IsMatch(request.OutputPath, ManifestValidator.OutputPathPattern))
        {
            combined.WriteLine($"CHECKPOINT {request.Name} invalid input: OutputPath '{request.OutputPath}' must be bin-<name>/ with a forward slash and no trailing space (CARD-0448)");
            combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2");
            return Finish(ExitCodes.Invalid, "failed", "", buffer, 0, [], null, null, false, "invalid");
        }

        var resultsRefusal = SafeWrite.CreateDirectory(request.ResultsDirectory, SafeWrite.Under(request.ResultsDirectory, gitExecutable: request.GitExecutable));
        if (resultsRefusal is not null)
        {
            combined.WriteLine($"CHECKPOINT {request.Name} refused: {resultsRefusal}");
            combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2");
            return Finish(ExitCodes.Invalid, "failed", "", buffer, 0, [], null, null, false, "invalid");
        }
        var fileName = request.DotnetFileName ?? "dotnet";
        var project = request.Project;
        var properties = (request.ResolvedBuildProperties ?? BuildStep.PropertyArguments(
            request.Properties, request.Repeat,
            request.Repeat > 1 ? RepeatRequest.CanonicalProject(request.WorkingDirectory, request.Project!) : null)).ToList();
        if (request.SourceBoundary?.Invoke() == false)
            return SourceFailure(request, buffer, combined);
        CheckpointBuildBinding? binding = null;
        if (!string.IsNullOrWhiteSpace(request.Project) && string.IsNullOrWhiteSpace(request.Command))
        {
            binding = CheckpointBuildBinding.Expected(request.WorkingDirectory, request.Project, properties, request.Source.Start);
            if (request.NoBuild)
            {
                request.Source.BuildSource = binding.Check(_outputContext);
                if ((request.ExpectedSourceSha is not null || request.Repeat > 1) && request.Source.BuildSource != "verified")
                    return SourceFailure(request, buffer, combined, "build_source_mismatch");
            }
        }
        foreach (var property in properties)
            combined.WriteLine("MSBUILD PROPERTY " + property["--property:".Length..]);

        if (!string.IsNullOrWhiteSpace(request.Command))
        {
            if (request.BeforeLaunch is not null)
                await request.BeforeLaunch(cancellationToken).ConfigureAwait(false);
            await EnsureTimingAsync().ConfigureAwait(false);
            var shell = _platform.IsWindows ? "cmd.exe" : "/bin/sh";
            var shellArgs = _platform.IsWindows
                ? new[] { "/d", "/s", "/c", request.Command }
                : new[] { "-lc", request.Command };
            // A command row owns this one lease; its script passes the typed grant to
            // its one build. This is transport, never a second admission layer.
            var commandEnvironment = new Dictionary<string, string>(request.Environment);
            commandEnvironment["ANTIPHON_BUILD_SLOT_MAXCPUCOUNT"] = request.MaxCpuCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var ran = await RowTimeout.RunWithDeadlineAsync(
                _driver,
                Child(request, shell, shellArgs, "console.log", commandEnvironment) with { PreserveCheckpointBinding = true },
                request.Deadline,
                _time,
                cancellationToken).ConfigureAwait(false);
            var sourceOk = request.SourceBoundary?.Invoke() != false;
            if (ran.TimedOut)
                return WithTiming(TimeoutResult(request, "n/a", buffer, combined), CommandOutcome(ExitCodes.Timeout, true));
            var commandLine = CheckpointLine.Format(new CheckpointLineModel
            {
                Name = request.Name,
                Commit = request.Commit,
                Build = "n/a",
                Filter = request.Command,
                Command = true,
                ExitCode = ran.ExitCode,
                Slot = request.Slot,
                SlotReason = request.SlotReason,
                WaitedSeconds = request.WaitedSeconds,
                Source = request.Source,
            });
            combined.WriteLine(commandLine);
            var commandExit = sourceOk ? ran.ExitCode == 0 ? ExitCodes.Green : ExitCodes.FailedTests : ExitCodes.Invalid;
            combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: {commandExit}");
            return WithTiming(Finish(commandExit, "n/a", commandLine, buffer, 0, [], null, null, false,
                commandExit == 0 ? "green" : "red"), CommandOutcome(commandExit, false));
        }

        var buildState = request.BuildStateOverride ?? (request.NoBuild ? "reused" : "ok");
        if (!request.NoBuild)
        {
            // A tracked file under the standard bin/ or obj/ of the project's static reference closure is refused before
            // any build writes there (a run's start checks the same roots for every build).
            if (ProjectWriteRoots.Preflight(request.WorkingDirectory, project!, request.GitExecutable) is { } writeRefusal)
            {
                combined.WriteLine($"CHECKPOINT {request.Name} refused: {writeRefusal}");
                combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2");
                return Finish(ExitCodes.Invalid, "failed", "", buffer, 0, [], null, null, false, "build-failed");
            }
            if (binding?.Invalidate(_outputContext) is { } invalidated)
            {
                combined.WriteLine($"CHECKPOINT {request.Name} refused: {invalidated}");
                combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2");
                return Finish(ExitCodes.Invalid, "failed", "", buffer, 0, [], null, null, false, "build-failed");
            }
            if (request.BeforeLaunch is not null)
                await request.BeforeLaunch(cancellationToken).ConfigureAwait(false);

            await EnsureTimingAsync().ConfigureAwait(false);
            var buildWatch = System.Diagnostics.Stopwatch.StartNew();
            var buildArgs = BuildStep.BuildArguments(project!, properties, request.MaxCpuCount);
            if (request.BuildObservation is { } observedBuild && _driver is not ProcessDriver)
                observedBuild.LaunchedAt = _time.GetUtcNow();
            var built = await RowTimeout.RunWithDeadlineAsync(
                _driver,
                Child(request, fileName, buildArgs, "build.log", request.Environment) with
                {
                    BuildObservation = request.BuildObservation,
                    BeforeBuildStart = request.SourceBoundary is { } observe
                            ? _ => Task.FromResult<DriverResult?>(observe() ? null : new DriverResult(ExitCodes.Invalid, "", ""))
                            : null,
                },
                request.Deadline,
                _time,
                cancellationToken).ConfigureAwait(false);
            buildWatch.Stop();
            if (request.BuildObservation is { } completedBuild && _driver is not ProcessDriver)
                completedBuild.ExitedAt = built.Exited;
            var buildSeconds = buildWatch.Elapsed.TotalSeconds;
            var buildSourceOk = request.SourceBoundary?.Invoke() != false;
            if (built.TimedOut)
                return WithTiming(TimeoutResult(request, "failed", buffer, combined), BuildOutcome(ExitCodes.Timeout, buildSeconds, true));
            if (built.ExitCode != 0)
            {
                EchoGuard(combined, built.Stdout);
                EchoGuard(combined, built.Stderr);
                var buildText = built.Stdout + "\n" + built.Stderr;
                var code = built.ExitCode == ExitCodes.RestoreFailed
                    && buildText.Contains("refused: restore-failed", StringComparison.Ordinal)
                    ? ExitCodes.RestoreFailed
                    : ExitCodes.Invalid;
                combined.WriteLine($"CHECKPOINT {request.Name} build=failed project={request.Project} exit={built.ExitCode} slot={request.Slot} waited={request.WaitedSeconds}s" + (request.SlotReason is null ? "" : " slot-reason=" + request.SlotReason));
                combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: {code}");
                return WithTiming(Finish(code, "failed", "", buffer, 0, [], null, null, false, "build-failed"), BuildOutcome(code, buildSeconds, false));
            }
            if (!buildSourceOk) return WithTiming(SourceFailure(request, buffer, combined), BuildOutcome(ExitCodes.Invalid, buildSeconds, false));
            if (binding?.Write(built.Exited, _outputContext) is { } written)
            {
                combined.WriteLine($"CHECKPOINT {request.Name} refused: {written}");
                combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2");
                var refused = Finish(ExitCodes.Invalid, "failed", "", buffer, 0, [], null, null, false, "build-failed");
                return WithTiming(refused, BuildOutcome(ExitCodes.Invalid, buildSeconds, false));
            }
            request.Source.BuildSource = "verified";
        }

        var trxPath = Path.Combine(request.ResultsDirectory, "run.trx");
        if (request.BeforeLaunch is not null)
            await request.BeforeLaunch(cancellationToken).ConfigureAwait(false);
        if (request.SourceBoundary?.Invoke() == false)
        {
            var sourceFailed = SourceFailure(request, buffer, combined);
            return timing is null ? sourceFailed : WithTiming(sourceFailed, Unmeasured(sourceFailed.ExitCode, "source"));
        }
        await EnsureTimingAsync().ConfigureAwait(false);
        var runArgs = BuildStep.RunArguments(project!, properties, request.Filter!, request.ResultsDirectory, "run.trx");
        var nonce = request.Repeat > 1 ? Guid.NewGuid().ToString("N") : null;
        var runEnvironment = request.Repeat > 1
            ? request.Environment.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            : null;
        if (runEnvironment is not null)
            runEnvironment["ANTIPHON_CHECKPOINT_NONCE"] = nonce!;
        if (PhaseJournalDiagnostic.IsAntiphonTestsProject(request.Project))
        {
            runEnvironment ??= request.Environment.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            PhaseJournalDiagnostic.Enable(runEnvironment, request.ResultsDirectory, request.Name, request.TimingRunId);
        }
        var hostLaunch = _time.GetUtcNow();
        var hostStartTick = _time.GetTimestamp();
        var run = await RowTimeout.RunWithDeadlineAsync(
            _driver,
            Child(request, fileName, runArgs, "console.log", runEnvironment ?? request.Environment),
            request.Deadline,
                _time,
            cancellationToken).ConfigureAwait(false);
        var hostExit = _time.GetUtcNow();
        var hostElapsed = _time.GetElapsedTime(hostStartTick);
        var sourceStable = request.SourceBoundary?.Invoke() != false;
        if (run.TimedOut)
            return WithTiming(TimeoutResult(request, buildState, buffer, combined, JournalDiagnosticFor(request, runEnvironment ?? request.Environment)), Unmeasured(ExitCodes.Timeout, "run", timedOut: true));

        if (run.ExitCode != 0)
            combined.WriteLine($"CHECKPOINT {request.Name} {TestHostExit.Describe(run.ExitCode, run.Stdout, run.Stderr)}");

        if (!File.Exists(trxPath))
        {
            var journalDiagnostic = JournalDiagnosticFor(request, runEnvironment ?? request.Environment);
            combined.WriteLine($"CHECKPOINT {request.Name} no TRX written to {trxPath} (runner exit {run.ExitCode})");
            if (!string.IsNullOrEmpty(journalDiagnostic))
                combined.WriteLine(journalDiagnostic);
            combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2");
            var noTrx = Finish(ExitCodes.Invalid, buildState, "", buffer, 0, [], trxPath, null, false, "no-trx");
            noTrx.JournalDiagnostic = journalDiagnostic;
            return WithTiming(noTrx, Unmeasured(ExitCodes.Invalid, "no-trx"));
        }

        var parsed = TrxReport.Parse(trxPath, bindDigest: request.Source.SourceMode == SourceEvidence.StrictMode);
        var evidenceRefusal = EvidenceRefusal(request);
        if (evidenceRefusal is not null)
            combined.WriteLine("refused: " + evidenceRefusal);
        if (!parsed.Ok)
        {
            combined.WriteLine($"CHECKPOINT {request.Name} malformed TRX {trxPath}: {parsed.Error}");
            combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2");
            var malformed = Finish(ExitCodes.Invalid, buildState, "", buffer, 0, [], trxPath, parsed, false, "malformed");
            malformed.EvidenceRefusal = evidenceRefusal;
            return WithTiming(malformed, Unmeasured(ExitCodes.Invalid, "malformed"));
        }
        var timings = PhaseTimings.Reduce(hostLaunch, hostExit, hostElapsed, parsed.Results);

        // A mixed selection's floor includes the other host's cases. They stay skipped in every counter.
        var otherHost = request.Repeat == 1 && request.MinExecuted > 1 ? PlatformSkip.Count(parsed, _platform.IsWindows) : 0;
        var minimum = PlatformSkip.Minimum(request.MinExecuted, otherHost);

        var repeatCheck = request.Repeat > 1
            ? RepeatEvidenceValidator.Validate(parsed, request.Repeat, nonce!, request.MinExecuted, request.Expect)
            : null;

        var reruns = 0;
        var rerunLines = new List<string>();
        var decision = run.ExitCode != 0 || request.Repeat > 1
            ? RerunPolicy.Select([], [])
            : RerunPolicy.Select(parsed.FailureNames, request.KnownFlaky);
        var unlistedFailures = parsed.FailureNames.Where(name => !decision.Names.Contains(name)).ToList();
        var rerunPassed = false;
        if (decision.Filters.Count > 0 && sourceStable && evidenceRefusal is null)
        {
            reruns = 1;
            var passedNames = new HashSet<string>(StringComparer.Ordinal);
            var failedNames = new HashSet<string>(StringComparer.Ordinal);
            var sawOk = true;
            for (var index = 0; index < decision.Filters.Count; index++)
            {
                var rerunName = "rerun-" + (index + 1) + ".trx";
                var rerunTrx = Path.Combine(request.ResultsDirectory, rerunName);
                var rerunArgs = BuildStep.RunArguments(
                    project!, properties, decision.Filters[index], request.ResultsDirectory, rerunName);
                if (request.BeforeLaunch is not null)
                    await request.BeforeLaunch(cancellationToken).ConfigureAwait(false);
                if (request.SourceBoundary?.Invoke() == false) { sourceStable = false; break; }
                var rerunEnvironment = request.Environment;
                if (PhaseJournalDiagnostic.IsAntiphonTestsProject(request.Project))
                {
                    var copy = request.Environment.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                    PhaseJournalDiagnostic.Enable(copy, request.ResultsDirectory, request.Name, request.TimingRunId);
                    rerunEnvironment = copy;
                }
                var second = await RowTimeout.RunWithDeadlineAsync(
                    _driver,
                    Child(request, fileName, rerunArgs, "console.log", rerunEnvironment),
                    request.Deadline,
                _time,
                    cancellationToken).ConfigureAwait(false);
                if (request.SourceBoundary?.Invoke() == false) sourceStable = false;
                if (EvidenceRefusal(request) is { } rerunRefusal)
                {
                    combined.WriteLine("refused: " + rerunRefusal);
                    evidenceRefusal = rerunRefusal;
                    sawOk = false;
                    break;
                }
                if (second.ExitCode != 0)
                {
                    combined.WriteLine($"RERUN {TestHostExit.Describe(second.ExitCode, second.Stdout, second.Stderr)}");
                    sawOk = false;
                    break;
                }
                var secondParsed = File.Exists(rerunTrx) ? TrxReport.Parse(rerunTrx) : null;
                if (second.TimedOut || secondParsed is not { Ok: true })
                    sawOk = false;
                if (secondParsed is { Ok: true })
                {
                    foreach (var name in secondParsed.ExecutedNames)
                    {
                        if (secondParsed.FailureNames.Contains(name))
                            failedNames.Add(name);
                        else
                            passedNames.Add(name);
                    }
                }
            }

            foreach (var name in decision.Names)
            {
                var secondFailed = !sawOk || failedNames.Contains(name) || !passedNames.Contains(name);
                var outcome = secondFailed ? "Failed" : "Passed";
                rerunLines.Add($"RERUN {name} first=Failed second={outcome}");
            }

            rerunPassed = sawOk
                && decision.Names.All(name => passedNames.Contains(name) && !failedNames.Contains(name));
            if (rerunPassed && unlistedFailures.Count == 0)
            {
                parsed = new TrxParseResult
                {
                    Ok = true,
                    Executed = parsed.Executed,
                    Passed = parsed.Executed,
                    Failed = 0,
                    Skipped = parsed.Skipped,
                    Results = parsed.Results,
                    ExecutedNames = parsed.ExecutedNames,
                    FailureNames = [],
                    Failures = [],
                    SlowClasses = parsed.SlowClasses,
                };
            }
        }

        var misses = new List<string>();
        foreach (var token in request.Expect.Where(t => !string.IsNullOrWhiteSpace(t)))
        {
            var hit = parsed.ExecutedNames.Concat(parsed.SkippedNames)
                .Any(name => name.Contains(token, StringComparison.OrdinalIgnoreCase));
            if (!hit)
                misses.Add(token);
        }

        var exit = ExitCodes.Green;
        if (parsed.Failed > 0 || parsed.FailureNames.Count > 0)
            exit = ExitCodes.FailedTests;
        else if (parsed.Executed < minimum)
            exit = ExitCodes.RosterOrMin;
        else if (misses.Count > 0)
            exit = ExitCodes.RosterOrMin;
        if (repeatCheck is { Ok: false } && exit != ExitCodes.FailedTests)
            exit = repeatCheck.ExitCode;
        // Keep exit 2 with real failures red, and exit 8 with no executions
        // a selection miss. Neither a passing nor an empty TRX excuses a crash.
        if (run.ExitCode != 0 && !(run.ExitCode == TestHostExit.TestFailed && exit == ExitCodes.FailedTests)
            && !(run.ExitCode == TestHostExit.ZeroTests && parsed.Executed == 0 && exit == ExitCodes.RosterOrMin))
            exit = ExitCodes.Invalid;
        if (!sourceStable || evidenceRefusal is not null) exit = ExitCodes.Invalid;
        var zeroTests = exit == ExitCodes.RosterOrMin && parsed.Executed == 0
            && parsed.Failed == 0 && parsed.FailureNames.Count == 0;

        var lineModel = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = request.Name,
            Commit = request.Commit,
            Build = buildState,
            Filter = request.Filter!,
            Executed = parsed.Executed.ToString(),
            Passed = parsed.Passed.ToString(),
            Failed = parsed.Failed.ToString(),
            Skipped = parsed.Skipped.ToString(),
            Trx = Path.GetFullPath(trxPath),
            TrxSha256 = parsed.Sha256,
            Slot = request.Slot,
            SlotReason = request.SlotReason,
            WaitedSeconds = request.WaitedSeconds,
            Reruns = reruns,
            Repeat = repeatCheck?.Evidence,
            Source = request.Source,
        });
        if (zeroTests) lineModel += " reason=zero-tests-executed";
        combined.WriteLine(lineModel);
        if (repeatCheck?.Error is string repeatError)
            combined.WriteLine("REPEAT INVALID " + repeatError);
        if (request.Repeat > 1 && request.KnownFlaky.Count > 0)
            combined.WriteLine("REPEAT known-flaky subprocess rerun disabled");
        foreach (var rerunLine in rerunLines)
            combined.WriteLine(rerunLine);
        foreach (var name in parsed.FailureNames)
            combined.WriteLine("FAILED " + name);
        var shown = 0;
        foreach (var name in parsed.ExecutedNames)
        {
            if (shown >= 300)
                break;
            combined.WriteLine("EXECUTED " + name);
            shown++;
        }

        if (parsed.ExecutedNames.Count > shown)
            combined.WriteLine($"EXECUTED ... +{parsed.ExecutedNames.Count - shown} more");
        foreach (var token in misses)
            combined.WriteLine("ROSTER MISS " + token);
        if (exit == ExitCodes.RosterOrMin && parsed.Executed < minimum)
            combined.WriteLine($"MIN EXECUTED expected at least={minimum} actual={parsed.Executed}");
        combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: {exit}");
        var state = exit switch
        {
            ExitCodes.Green => "green",
            ExitCodes.FailedTests => "red",
            ExitCodes.RosterOrMin => zeroTests ? "zero-tests-executed" : "roster-miss",
            _ => evidenceRefusal is null ? "red" : "evidence_content",
        };
        var completed = Finish(exit, buildState, lineModel, buffer, reruns, rerunLines, Path.GetFullPath(trxPath), parsed, false, state);
        completed.EvidenceRefusal = evidenceRefusal;
        completed.Repeat = repeatCheck?.Evidence;
        completed.Timings = timings;
        timingOutcome = MeasuredOutcome(exit, parsed, timings, state);
        return completed;
        }
        finally
        {
            await CompleteTimingAsync(timing, timingOutcome).ConfigureAwait(false);
        }
    }

    // The row process has exited and its TRX exists: the pack scan (bounded by its entry
    // budget) is settlement, not new work. A run draining this row after a sibling's failure
    // has canceled its token, and a canceled scan would drop the finished row from the receipt.
    private static string? EvidenceRefusal(RowRequest request)
    {
        try
        {
            EvidenceContentPolicy.RequirePack(request.ResultsDirectory, CheckpointCleanupDefaults.Context.Io,
                name => request.Environment.GetValueOrDefault(name) ?? Environment.GetEnvironmentVariable(name), CancellationToken.None);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message.StartsWith("evidence_", StringComparison.Ordinal) ? ex.Message : "evidence_unreadable";
        }
    }

    private DriverRequest Child(RowRequest request, string fileName, IReadOnlyList<string> arguments, string log,
        IReadOnlyDictionary<string, string>? environment)
    {
        // A row that this child starts in the same worktree runs under this row's hold of the output.
        if (request.OutputLock is not null)
        {
            var held = environment?.ToDictionary(pair => pair.Key, pair => pair.Value) ?? [];
            held[WorktreeOutputLock.Variable] = request.OutputLock;
            environment = held;
        }
        // The child runs under this row's slot, so a build inside it takes no second one (BuildSlotBroker.LeaseVariable).
        if (request.Slot is not ("" or "skipped"))
        {
            var leased = environment?.ToDictionary(pair => pair.Key, pair => pair.Value) ?? [];
            leased["ANTIPHON_BUILD_SLOT_LEASE"] = request.Slot;
            environment = leased;
        }
        return new(fileName, arguments, request.WorkingDirectory, Path.Combine(request.ResultsDirectory, log), request.ChildOutput, environment)
        {
            ClearedEnvironmentPrefixes = request.ClearedEnvironmentPrefixes,
            OnPipeHeld = request.PipeHeld,
        };
    }

    private static string? JournalDiagnosticFor(RowRequest request, IReadOnlyDictionary<string, string>? environment)
    {
        if (!PhaseJournalDiagnostic.IsAntiphonTestsProject(request.Project) || environment is null)
            return null;
        return PhaseJournalDiagnostic.FormatFromEnvironment(environment, request.Name);
    }

    private RowRunResult TimeoutResult(RowRequest request, string buildState, StringWriter buffer, TextWriter output, string? journalDiagnostic = null)
    {
        var minutes = Math.Max(1, (int)Math.Round(request.Deadline.TotalMinutes));
        var line = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = request.Name,
            Commit = request.Commit,
            Build = buildState,
            Filter = request.Filter ?? request.Command ?? "",
            Timeout = minutes + "m",
            Slot = request.Slot,
            SlotReason = request.SlotReason,
            WaitedSeconds = request.WaitedSeconds,
            Command = request.Command is not null,
            Source = request.Source,
        });
        output.WriteLine(line);
        if (!string.IsNullOrEmpty(journalDiagnostic))
            output.WriteLine(journalDiagnostic);
        output.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 5");
        var result = Finish(ExitCodes.Timeout, buildState, line, buffer, 0, [], null, null, true, "timeout");
        result.JournalDiagnostic = journalDiagnostic;
        return result;
    }

    private static RowRunResult Finish(
        int exitCode,
        string buildState,
        string line,
        StringWriter buffer,
        int reruns,
        List<string> rerunLines,
        string? trx,
        TrxParseResult? parsed,
        bool timedOut,
        string state) =>
        new()
        {
            ExitCode = exitCode,
            BuildState = buildState,
            Line = line,
            Output = buffer.ToString(),
            Reruns = reruns,
            RerunLines = rerunLines,
            TrxPath = trx,
            Trx = parsed,
            TimedOut = timedOut,
            State = state,
        };

    private static bool IsTimingFault(Exception ex) =>
        ex is TimingPersistenceException or IOException or TimingIntegrityException or TimingRootException or UnauthorizedAccessException;

    private static async Task CompleteTimingAsync(TimingRowRecorder? timing, TimingOutcome? outcome)
    {
        if (timing is null || outcome is null)
            return;
        try
        {
            await timing.CompletedAsync(outcome, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTimingFault(ex))
        {
        }
    }

    private static TimingOutcome CommandOutcome(int exitCode, bool timedOut) => new()
    {
        Outcome = timedOut ? "timeout" : exitCode == ExitCodes.Green ? "passed" : "failed",
        ExitCode = exitCode,
        TimedOut = timedOut,
        FailurePhase = timedOut || exitCode != ExitCodes.Green ? "command" : null,
        SetKind = "command",
        Category = "unavailable",
        CountsUnknown = true,
    };

    private static TimingOutcome BuildOutcome(int exitCode, double? buildSeconds, bool timedOut) => new()
    {
        Outcome = timedOut ? "timeout" : "failed",
        ExitCode = exitCode,
        TimedOut = timedOut,
        FailurePhase = "build",
        CountsUnknown = true,
        BuildSeconds = buildSeconds,
        SetKind = "checkpoint-row",
        Measurement = buildSeconds is double seconds
            ? new TimingMeasurement { HostWallSeconds = seconds, MeasurementKind = "host-wall" }
            : null,
    };

    private static TimingOutcome Unmeasured(int exitCode, string phase, bool timedOut = false) => new()
    {
        Outcome = timedOut ? "timeout" : "failed",
        ExitCode = exitCode,
        TimedOut = timedOut,
        FailurePhase = phase,
        CountsUnknown = true,
        SetKind = "checkpoint-row",
    };

    private static TimingOutcome MeasuredOutcome(int exit, TrxParseResult parsed, PhaseTimings timings, string state) => new()
    {
        Outcome = exit == ExitCodes.Green ? "passed" : "failed",
        ExitCode = exit,
        FailurePhase = exit == ExitCodes.Green ? null : state,
        SetKind = "checkpoint-row",
        Trx = parsed,
        Measurement = timings.UnavailableReason is null
            ? new TimingMeasurement
            {
                HostWallSeconds = timings.TestHostWallSeconds,
                CaseWindowSeconds = timings.CaseWindowSeconds,
                CaseDurationSumSeconds = timings.CaseDurationSumSeconds,
                StartupSeconds = timings.StartupSeconds,
                TeardownSeconds = timings.TeardownSeconds,
                MeasurementKind = "inclusive-case-window",
            }
            : new TimingMeasurement { UnavailableReason = timings.UnavailableReason, MeasurementKind = "unknown" },
    };

    private static void EchoGuard(TextWriter writer, string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("refused:", StringComparison.Ordinal)
                || line.StartsWith("UNREADABLE ", StringComparison.Ordinal)
                || line.StartsWith("SOURCE SKIPPED ", StringComparison.Ordinal)
                || line.StartsWith("remedy: ", StringComparison.Ordinal)
                || line.StartsWith("TAMPERED ", StringComparison.Ordinal)
                || line.StartsWith("DIRTY ", StringComparison.Ordinal)
                || line.StartsWith("manual command:", StringComparison.Ordinal)
                || line.StartsWith("manual restore required", StringComparison.Ordinal)
                || line.StartsWith("CONFLICT ", StringComparison.Ordinal)
                || line.StartsWith("worktree bytes changed", StringComparison.Ordinal)
                || line.StartsWith("manual restore:", StringComparison.Ordinal))
                writer.WriteLine(line);
        }
    }

    private static RowRunResult SourceFailure(RowRequest request, StringWriter buffer, TextWriter output,
        string reason = "source_changed")
    {
        var line = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = request.Name, Commit = request.Commit, Build = request.NoBuild ? "reused" : "failed",
            Filter = request.Filter ?? request.Command ?? "", Slot = request.Slot,
            SlotReason = request.SlotReason, WaitedSeconds = request.WaitedSeconds,
            Command = request.Command is not null, Source = request.Source,
        }) + " reason=" + reason;
        output.WriteLine(line);
        output.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2 reason={reason}");
        return new RowRunResult { ExitCode = ExitCodes.Invalid, BuildState = request.NoBuild ? "reused" : "failed",
            Line = line, Output = buffer.ToString(), State = reason, Source = request.Source };
    }

    private sealed class TeeWriter : TextWriter
    {
        private readonly TextWriter _a;
        private readonly TextWriter _b;
        public TeeWriter(TextWriter a, TextWriter b) { _a = a; _b = b; }
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void WriteLine(string? value)
        {
            _a.WriteLine(value);
            _b.WriteLine(value);
        }
    }
}
