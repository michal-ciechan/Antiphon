using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

public sealed class RowRequest
{
    public SourceEvidence Source { get; init; } = new();
    public Func<bool>? SourceBoundary { get; init; }
    public string? ExpectedSourceSha { get; init; }
    public string Name { get; init; } = "";
    public string? Project { get; init; }
    public string? OutputPath { get; init; }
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
    internal CleanProjectBuild? CleanProject { get; init; }
    internal CheckpointIntermediateCache? IntermediateCache { get; init; }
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
    internal string? OutputCustodyRefusal { get; set; }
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
        var project = request.CleanProject?.Entry ?? request.Project;
        var clean = request.CleanProject;
        var properties = (request.ResolvedBuildProperties ?? BuildStep.PropertyArguments(
            request.Properties, _platform.IsWindows, request.Repeat,
            request.Repeat > 1 ? RepeatRequest.CanonicalProject(request.WorkingDirectory, request.Project!) : null)).ToList();
        var originalProperties = properties.ToList();
        CheckpointIntermediateCache.Entry? partition = null;
        if (!request.NoBuild && request.IntermediateCache is not null && string.IsNullOrWhiteSpace(request.Command)
            && !string.IsNullOrWhiteSpace(request.Project) && !string.IsNullOrWhiteSpace(request.OutputPath))
            partition = request.IntermediateCache.Prepare(request.Project, originalProperties, cancellationToken: cancellationToken);
        var runOutput = request.OutputPath ?? "";
        List<string>? coldProperties = null;
        if (!string.IsNullOrWhiteSpace(request.Project) && !string.IsNullOrWhiteSpace(request.OutputPath))
        {
            coldProperties = originalProperties.ToList();
            var coldLayout = BuildStep.AppendSharedLayout(coldProperties, request.WorkingDirectory, request.Project, request.OutputPath);
            if (partition is null)
            {
                properties = coldProperties;
                runOutput = coldLayout.Owned;
            }
            else
            {
                properties = originalProperties.ToList();
                runOutput = BuildStep.AppendSharedLayout(properties, request.WorkingDirectory, request.Project, request.OutputPath, partition.Path).Owned;
            }
        }
        if (request.SourceBoundary?.Invoke() == false)
            return SourceFailure(request, buffer, combined);
        CheckpointBuildBinding? binding = null;
        var outputLedger = new CheckpointOutputLedger(_outputContext);
        if (!string.IsNullOrWhiteSpace(request.Project) && !string.IsNullOrWhiteSpace(request.OutputPath))
        {
            var managedLayout = CheckpointIntermediateCache.UsesManagedRoot(properties);
            if (managedLayout && request.IntermediateCache?.HoldsGate != true)
                return SourceFailure(request, buffer, combined, "build_cache_unavailable");
            binding = CheckpointBuildBinding.Expected(request.WorkingDirectory, request.Project,
                request.OutputPath, properties, request.Source.Start);
            if (request.NoBuild)
            {
                request.Source.BuildSource = binding.Check(_outputContext);
                if ((managedLayout || request.ExpectedSourceSha is not null || request.Repeat > 1)
                    && request.Source.BuildSource != "verified")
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
                Child(request, shell, shellArgs, "console.log", commandEnvironment),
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
            if (!string.IsNullOrWhiteSpace(request.Project) && !string.IsNullOrWhiteSpace(request.OutputPath))
            {
                var writeRefusal = ProjectWriteRoots.Preflight(request.WorkingDirectory, request.Project, request.OutputPath, request.GitExecutable);
                if (writeRefusal is not null)
                {
                    combined.WriteLine($"CHECKPOINT {request.Name} refused: {writeRefusal}");
                    combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2");
                    return Finish(ExitCodes.Invalid, "failed", "", buffer, 0, [], null, null, false, "build-failed");
                }
            }
            if (binding is not null)
            {
                var write = new CheckpointWrite(_outputContext);
                var invalidated = binding.Invalidate(_outputContext) ?? write.CreateFreshDirectory(binding.OutputPath, write.Under(binding.OutputPath));
                if (invalidated is not null)
                {
                    combined.WriteLine($"CHECKPOINT {request.Name} refused: {invalidated}");
                    combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2");
                    return Finish(ExitCodes.Invalid, "failed", "", buffer, 0, [], null, null, false, "build-failed");
                }
                if (partition is not null && !partition.Invalidate(cancellationToken))
                {
                    properties = coldProperties!.ToList();
                    binding = CheckpointBuildBinding.Expected(request.WorkingDirectory, request.Project!,
                        request.OutputPath!, properties, request.Source.Start);
                    partition = null;
                }
            }
            if (request.BeforeLaunch is not null)
                await request.BeforeLaunch(cancellationToken).ConfigureAwait(false);

            if (clean is not null)
            {
                try
                {
                    clean.BeforeRestore(combined, cancellationToken);
                    var restore = await RowTimeout.RunWithDeadlineAsync(_driver,
                        Child(request, fileName, clean.RestoreArguments(request.MaxCpuCount), "restore.log", request.Environment),
                        request.Deadline, _time, cancellationToken).ConfigureAwait(false);
                    if (restore.TimedOut)
                        return TimeoutResult(request, "failed", buffer, combined);
                    if (restore.ExitCode != 0)
                        return CleanRefusal("clean_source_restore_failed", "restore exited " + restore.ExitCode);
                    var inputs = clean.AfterRestore(combined, cancellationToken);
                    request.Source.ExternalInputs = inputs;
                    binding!.ExternalInputs = inputs;
                }
                catch (OutsideCleanProject ex) { return CleanRefusal("clean_source_project_outside", ex.Message); }
                catch (ForbiddenCleanProject ex) { return CleanRefusal("clean_source_forbidden_construct", ex.Message); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                { return CleanRefusal("clean_source_project_invalid", "SDK import preflight timed out"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException
                    or ArgumentException or System.ComponentModel.Win32Exception)
                { return CleanRefusal("clean_source_project_invalid", ex.Message); }
                if (request.SourceBoundary?.Invoke() == false)
                    return SourceFailure(request, buffer, combined);
            }

            await EnsureTimingAsync().ConfigureAwait(false);
            var buildWatch = System.Diagnostics.Stopwatch.StartNew();
            var buildArgs = BuildStep.BuildArguments(project!, request.OutputPath!, properties, request.MaxCpuCount);
            if (clean is not null)
                buildArgs.AddRange(["--no-restore", "-noAutoResponse"]);
            if (request.BuildObservation is { } observedBuild && _driver is not ProcessDriver)
                observedBuild.LaunchedAt = _time.GetUtcNow();
            var built = await RowTimeout.RunWithDeadlineAsync(
                _driver,
                Child(request, fileName, buildArgs, "build.log", request.Environment) with
                {
                    BuildObservation = request.BuildObservation,
                    BeforeBuildStart = clean is not null ? token => Task.FromResult<DriverResult?>(
                        request.Source.ExternalInputs?.MatchesDisk(token) == true ? null : new DriverResult(
                            ExitCodes.Invalid, "", "refused: clean_source_external_inputs_changed"))
                        : request.Source.UsesHead && request.SourceBoundary is { } observe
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
                combined.WriteLine($"CHECKPOINT {request.Name} build=failed project={request.Project} outputPath={request.OutputPath} exit={built.ExitCode} slot={request.Slot} waited={request.WaitedSeconds}s" + (request.SlotReason is null ? "" : " slot-reason=" + request.SlotReason));
                combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: {code}");
                return WithTiming(Finish(code, "failed", "", buffer, 0, [], null, null, false, "build-failed"), BuildOutcome(code, buildSeconds, false));
            }
            if (!buildSourceOk) return WithTiming(SourceFailure(request, buffer, combined), BuildOutcome(ExitCodes.Invalid, buildSeconds, false));
            if (clean is not null && request.Source.ExternalInputs?.MatchesDisk(cancellationToken) != true)
                return WithTiming(CleanRefusal("clean_source_external_inputs_changed", "after build"),
                    BuildOutcome(ExitCodes.Invalid, buildSeconds, false));
            if (binding is not null)
            {
                var written = binding.Write(built.Exited, _outputContext) ?? outputLedger.CheckForReceipt(binding.OutputPath);
                if (written is not null)
                {
                    combined.WriteLine($"CHECKPOINT {request.Name} refused: {written}");
                    combined.WriteLine($"CHECKPOINT {request.Name} EXIT CODE: 2");
                    var refused = Finish(ExitCodes.Invalid, "failed", "", buffer, 0, [], null, null, false, "build-failed");
                    refused.OutputCustodyRefusal = written;
                    return WithTiming(refused, BuildOutcome(ExitCodes.Invalid, buildSeconds, false));
                }
                partition?.Publish(cancellationToken);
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
        var runArgs = BuildStep.RunArguments(project!, runOutput, properties, request.Filter!, request.ResultsDirectory, "run.trx");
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
        if (binding is not null && !run.TimedOut) outputLedger.Adopt(binding.OutputPath, run.Exited);
        if (binding is not null && binding.Check(_outputContext) != "verified")
        {
            combined.WriteLine("refused: checkpoint-build-source.json receipt-missing-or-mismatching");
            request.Source.BuildSource = "mismatch";
            return WithTiming(Finish(ExitCodes.Invalid, buildState, "", buffer, 0, [], trxPath, null, false, "build-source-mismatch"), Unmeasured(ExitCodes.Invalid, "build-source"));
        }
        if (run.TimedOut)
            return WithTiming(TimeoutResult(request, buildState, buffer, combined, JournalDiagnosticFor(request, runEnvironment ?? request.Environment)), Unmeasured(ExitCodes.Timeout, "run", timedOut: true));

        if (binding is not null && outputLedger.CheckForReceipt(binding.OutputPath) is { } initialCustody)
            return OutputRefused(initialCustody);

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

        var parsed = TrxReport.Parse(trxPath);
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

        var repeatCheck = request.Repeat > 1
            ? RepeatEvidenceValidator.Validate(parsed, request.Repeat, nonce!, request.MinExecuted, request.Expect)
            : null;

        var reruns = 0;
        var rerunLines = new List<string>();
        var decision = request.Repeat > 1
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
                    project!, runOutput, properties, decision.Filters[index], request.ResultsDirectory, rerunName);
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
                if (binding is not null && !second.TimedOut) outputLedger.Adopt(binding.OutputPath, second.Exited);
                if (EvidenceRefusal(request) is { } rerunRefusal)
                {
                    combined.WriteLine("refused: " + rerunRefusal);
                    evidenceRefusal = rerunRefusal;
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
                    ExecutedNames = parsed.ExecutedNames,
                    FailureNames = [],
                    Failures = [],
                    SlowClasses = parsed.SlowClasses,
                };
            }
        }

        if (reruns > 0 && binding is not null && outputLedger.CheckForReceipt(binding.OutputPath) is { } finalCustody)
            return OutputRefused(finalCustody);

        if (clean is not null && request.Source.ExternalInputs?.MatchesDisk(cancellationToken) != true)
            return WithTiming(CleanRefusal("clean_source_external_inputs_changed", "after test host"),
                Unmeasured(ExitCodes.Invalid, "build-source"));

        RowRunResult CleanRefusal(string reason, string detail)
        {
            combined.WriteLine("refused: " + reason + ": " + detail);
            request.Source.BuildSource = "mismatch";
            return Finish(ExitCodes.Invalid, "failed", "", buffer, 0, [], null, null, false, reason);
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
        else if (parsed.Executed < request.MinExecuted)
            exit = ExitCodes.RosterOrMin;
        else if (misses.Count > 0)
            exit = ExitCodes.RosterOrMin;
        if (repeatCheck is { Ok: false } && exit != ExitCodes.FailedTests)
            exit = repeatCheck.ExitCode;
        if (!sourceStable || evidenceRefusal is not null) exit = ExitCodes.Invalid;
        var zeroTests = exit == ExitCodes.RosterOrMin && parsed.Executed == 0
            && parsed.Failed == 0 && parsed.FailureNames.Count == 0
            && (request.MinExecuted > 0 || misses.Count > 0);

        RowRunResult OutputRefused(string detail)
        {
            combined.WriteLine("refused: " + detail);
            request.Source.BuildSource = "mismatch";
            var refused = Finish(ExitCodes.Invalid, buildState, "", buffer, 0, [], trxPath, null, false,
                "output_custody_unverified");
            refused.OutputCustodyRefusal = detail;
            return WithTiming(refused, Unmeasured(ExitCodes.Invalid, "output-custody"));
        }

        var lineModel = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = request.Name,
            Commit = request.Commit,
            Build = buildState,
            Cache = request.NoBuild ? null : (CheckpointIntermediateCache.UsesManagedRoot(properties) ? "attached" : "cold"),
            Filter = request.Filter!,
            Executed = parsed.Executed.ToString(),
            Passed = parsed.Passed.ToString(),
            Failed = parsed.Failed.ToString(),
            Skipped = parsed.Skipped.ToString(),
            Trx = Path.GetFullPath(trxPath),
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
        if (exit == ExitCodes.RosterOrMin && parsed.Executed < request.MinExecuted)
            combined.WriteLine($"MIN EXECUTED expected at least={request.MinExecuted} actual={parsed.Executed}");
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
        IReadOnlyDictionary<string, string>? environment) =>
        new(fileName, arguments, request.WorkingDirectory, Path.Combine(request.ResultsDirectory, log), request.ChildOutput, environment)
        {
            ClearedEnvironmentPrefixes = request.ClearedEnvironmentPrefixes,
            CleanProject = request.CleanProject,
            HeadSource = request.Source.UsesHead,
            OutputContext = _outputContext,
        };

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
