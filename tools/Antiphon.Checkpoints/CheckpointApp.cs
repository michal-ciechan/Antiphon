using Antiphon.HostCleanup.Checkpoints;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Antiphon.Checkpoints;

public static class CheckpointApp
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public sealed class Runtime
    {
        public CheckpointCleanupContext CleanupContext { get; init; } = CheckpointCleanupDefaults.Context;
        public CancellationToken CancellationToken { get; init; }
        public string? RepoRoot { get; init; }
        public string? SourceBranch { get; init; }
        public Func<string, string?> EnvironmentLookup { get; init; } = Environment.GetEnvironmentVariable;
        internal int EvidenceEntries { get; init; } = 100_000;
        internal Func<string, long> AvailableBytes { get; init; } = path => new DriveInfo(path).AvailableFreeSpace;
        public HttpMessageHandler? OwnerHandler { get; init; }
        public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }
        public Func<TimeSpan, CancellationToken, CancellationTokenSource>? OwnerDeadline { get; init; }
        public Func<DateTimeOffset>? OwnerClock { get; init; }
        public TimeSpan? OwnerUncertaintyBudget { get; init; }
        // Replaces the HTTP owner guard (tests: a scripted guard); null builds TaskOwnerGuard from the owner settings above.
        internal Func<TaskOwnerGuardOptions, ITaskOwnerGuard>? OwnerGuard { get; init; }
        public IDriver? Driver { get; init; }
        public IBuildSlotClient? Slots { get; init; }
        public HttpMessageHandler? SlotHandler { get; init; }
        public Func<DateTimeOffset>? SlotClock { get; init; }
        public Func<TimeSpan, CancellationToken, Task>? SlotDelay { get; init; }
        public Func<Process, DateTime>? SlotStartTimeReader { get; init; }
        // The row verb's lease holders (tests: this process); null starts a hold child per lease.
        public ILeaseHolderSource? SlotHolders { get; init; }
        public IPlatform? Platform { get; init; }
        public TimeProvider? TimeProvider { get; init; }
        public Func<LaunchRequest, int>? Launch { get; init; }
        public Func<LaunchRequest, LaunchOutcome>? LaunchWithOutcome { get; init; }
        public string? ToolDirectory { get; init; }
        public Action<string, string>? CopyToolOutput { get; init; }
        public Action<string, RunOwnership>? OwnershipWrite { get; init; }
        public Action<string, ProcessIdentity>? ExecutorAckWrite { get; init; }
        public Action<string, string>? LatestWrite { get; init; }
        public ProcessIdentityProbe? ProcessProbe { get; init; }
        public IProcessControl? ProcessControl { get; init; }
        public Func<string, IExecutorLogSink>? LogSinkFactory { get; init; }
        public Func<string, Task<int>>? Wait { get; init; }
        public TextWriter? Output { get; init; }
        public string? GitExecutable { get; init; }
        public Func<string, SourceObservation>? SourceCapture { get; init; }
        // The row verb's results-directory stamp (yyyyMMdd-HHmmss-xxxx); tests pin it to reach an existing directory.
        public Func<string>? RowStamp { get; init; }
        internal Func<string>? RunStamp { get; init; }
        internal ReportHost? ReportHost { get; init; }
        internal Func<string, TimingJournal>? BuildObservationJournal { get; init; }
        internal BuildObservationPublication BuildObservationPublication { get; init; } = new();
        internal string? HostSnapshotText { get; init; }
        internal string? GitSnapshotText { get; init; }
        // Every git read of the run (source capture, git.txt, branch and HEAD, the default driver's confinement).
        // Unset, the real adapter (CheckpointGitAdapter); tests pass the in-memory fake.
        internal ICheckpointGit? Git { get; init; }
    }

    public static string ToolSource(Runtime? runtime = null) => runtime?.ToolDirectory ?? (runtime?.CleanupContext ?? CheckpointCleanupDefaults.Context).Io.ImageDirectory;

    public static string ReadLatest(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return "";
        if (lines[0].StartsWith(SafeWrite.Marker + " ", StringComparison.Ordinal))
            return lines.Length > 1 ? lines[^1] : "";
        return lines[0];
    }

    private static void WriteRunText(CheckpointCleanupContext context, string runDirectory, string name, string content)
    {
        var reason = new CheckpointWrite(context).Text(Path.Combine(runDirectory, name), content, SafeWrite.Under(runDirectory));
        if (reason is not null)
            throw new IOException("refused: " + reason);
    }

    public static async Task<int> ExecuteAsync(string runDirectory, CancellationToken cancellationToken, Runtime? runtime = null)
    {
        runtime ??= new Runtime();
        var context = runtime.CleanupContext;
        var startedAt = context.Time.GetUtcNow();
        var write = new CheckpointWrite(context);
        var refusal = write.Preflight(runDirectory, [Path.GetFullPath(runDirectory)], runtime.GitExecutable);
        if (refusal is not null)
        {
            (runtime.Output ?? Console.Error).WriteLine("refused: " + refusal);
            return ExitCodes.Invalid;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await ExecuteCoreAsync(runDirectory, cancellationToken, runtime).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex)
        {
            // The scheduler may return a timeout/owner result after joining canceled
            // drivers. Only the invoking caller token selects the interrupt outcome.
            var canceled = cancellationToken.IsCancellationRequested;
            var exit = canceled ? ExitCodes.Canceled : ex is StatePublicationException ? ExitCodes.Invalid : ExitCodes.ExecutorCrashed;
            var reason = canceled ? "caller-requested"
                : "executor.log or executor failure: " + ex.GetType().Name + ": " + ex.Message
                + (ex.InnerException is null ? "" : " <- " + ex.InnerException.ToString().Replace("\n", " | "));
            var output = runtime.Output ?? Console.Error;
            try
            {
                TerminalReceipt.Publish(runDirectory, exit, reason, runtime, startedAt);
            }
            catch (Exception persistence)
            {
                output.WriteLine("checkpoint terminal persistence failed: " + persistence.Message);
            }
            output.WriteLine(canceled ? "canceled: caller-requested" : "checkpoint executor failed: " + ex.Message);
            return exit;
        }
    }

    private static async Task<int> ExecuteCoreAsync(string runDirectory, CancellationToken cancellationToken, Runtime? runtime)
    {
        runtime ??= new Runtime();
        var context = runtime.CleanupContext;
        var write = new CheckpointWrite(context);
        // Checked entry custody precedes request, log, owner, and row I/O.
        (runtime.ExecutorAckWrite ?? ((run, identity) => ExecutorOwnershipStore.Write(run, identity, context)))(runDirectory, (runtime.ProcessProbe ?? new ProcessIdentityProbe(context)).Current());
        var request = ReceiptJson.Read<RunRequest>(context, Path.Combine(runDirectory, "request.json"), Json, cancellationToken)
            ?? throw new ManifestValidationException("request", "request.json is empty");
        var repo = request.RepoRoot;
        var manifest = ManifestLoader.LoadFile(Path.Combine(runDirectory, "manifest.resolved.yaml"), repo, context: context, cancellationToken: cancellationToken);
        var source = request.Source;
        var sourceGuard = new SourceRunGuard(repo, source, runtime.SourceCapture, runtime.Git);
        var selected = manifest.Checkpoints.Where(row => request.Rows.Count == 0 || request.Rows.Contains(row.Id)).ToList();
        var log = Path.Combine(runDirectory, "executor.log");
        await using var logWriter = new ExecutorLogWriter(runtime.LogSinkFactory?.Invoke(log) ?? new FileExecutorLogSink(log));
        void Note(string line) => logWriter.Note(line);
        using var owner = CreateOwnerGuard(runtime, new TaskOwnerGuardOptions
        {
            ExpectedTaskId = request.OwnerTaskId,
            ExpectedSessionId = request.OwnerSessionId,
            ExpectedAttempt = request.OwnerAttempt,
            AssignmentNotApplicable = request.OwnerAssignmentNotApplicable,
            Log = Note,
        });
        var entryAdmitted = await owner.EnsureLiveAsync(OwnerCheck.Entry, cancellationToken).ConfigureAwait(false);
        if (entryAdmitted)
        {
            WriteRunText(context, runDirectory, "host.txt", runtime.HostSnapshotText
                ?? HostSnapshot.Capture(BuildSlotClient.DefaultEndpoint(OperatingSystem.IsWindows())));
            WriteRunText(context, runDirectory, "git.txt", runtime.GitSnapshotText ?? (runtime.Git ?? CheckpointGitAdapter.Instance).DiagnosticSnapshot(repo, trackedOnly: source.UsesHead));
        }
        var store = new RunStateStore(context);
        var state = new RunState
        {
            RunId = Path.GetFileName(runDirectory),
            Phase = "running",
            ExecutorPid = context.Io.CurrentProcessId,
            StartedAt = context.Time.GetUtcNow(),
            Source = source,
        };
        var statePath = Path.Combine(runDirectory, "state.json");
        void Publish()
        {
            try
            {
                var refusal = store.Write(statePath, state);
                if (refusal is not null)
                    throw new IOException("refused: " + refusal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new StatePublicationException(ex); }
        }

        Publish();
        IBuildSlotClient slots = runtime.Slots ?? (request.Slots == "off"
            ? new FixedSlotClient("off")
            : new BuildSlotClient(runtime.SlotHandler ?? new HttpClientHandler(), BuildSlotClient.DefaultEndpoint(OperatingSystem.IsWindows()),
                wait: TimeSpan.FromMinutes(manifest.Build.SlotWaitMinutes), clock: runtime.SlotClock, delay: runtime.SlotDelay, log: Note,
                holders: new ProcessLeaseHolderSource(runtime.SlotStartTimeReader),
                sensitiveToken: runtime.EnvironmentLookup("ANTIPHON_TASK_TOKEN"), timeProvider: runtime.TimeProvider,
                owner: (owner.TaskId, owner.SessionId), guessedAddress: BuildSlotClient.IsGuessedAddress(OperatingSystem.IsWindows())));
        // The run's builds and test hosts use the worktree's one output. Waiting comes before the run's budget starts.
        var beforeOutput = context.Time.GetUtcNow();
        using var outputLock = entryAdmitted
            ? await WorktreeOutputLock.AcquireAsync(repo, exclusive: true, TimeSpan.FromMinutes(manifest.Build.SlotWaitMinutes),
                runtime.EnvironmentLookup, Note, cancellationToken).ConfigureAwait(false)
            : null;
        var outputBusy = entryAdmitted && outputLock is null;
        var outputWait = context.Time.GetUtcNow() - beforeOutput;
        var platform = runtime.Platform ?? new RuntimePlatform();
        var width = request.Parallel is > 0 ? request.Parallel.Value : manifest.EffectiveMaxRows(platform.IsWindows);
        if (request.Serial)
            width = 1;
        var totalMinutes = TotalMinutes(request, manifest, selected);
        state.TotalTimeoutAt = state.StartedAt.AddMinutes(totalMinutes);
        if (outputWait >= TimeSpan.FromSeconds(1))
            state.TotalTimeoutAt += outputWait;
        Note($"execute rows={selected.Count} width={width} total={totalMinutes}m");
        foreach (var line in (manifest.Redirects ?? []).SelectMany(RowRedirects.Lines))
            Note(line);
        var driver = runtime.Driver ?? new ProcessDriver();
        var executionLimit = TimeSpan.FromMinutes(totalMinutes);
        var wallLimit = request.HardWallTimeoutMinutes ?? manifest.Timeouts.HardWallMinutes;
        var admissionLimit = TimeSpan.FromMinutes(manifest.Build.SlotWaitMinutes);
        await using var budget = new RunBudgetClock(executionLimit,
            wallLimit is int wall ? TimeSpan.FromMinutes(wall) : executionLimit + admissionLimit, runtime.TimeProvider);
        state.HardWallTimeoutAt = budget.StartedAt + budget.HardWallLimit;
        var scheduler = new RunScheduler(driver, platform, runtime.TimeProvider ?? TimeProvider.System, context);
        // The owner's session GUID identifies its launch attempt on broker lease records.
        var buildObservation = request.ObserveBuilds
            ? new CheckpointBuildObservation(runDirectory, state.RunId, owner.TaskId, owner.SessionId,
                runtime.TimeProvider ?? TimeProvider.System)
            : null;
        SchedulerResult result;
        SchedulerResult OwnerRefused()
        {
            var reason = owner.Reason ?? "owner-unverified";
            var exit = ExitCodes.ForOwnerReason(reason);
            state.Rows = selected.Select(row => new RowProgress { Id = row.Id, State = reason, ExitCode = exit }).ToList();
            return new SchedulerResult
            {
                ExitCode = exit,
                Rows = selected.Select(row => new RowRunResult { Id = row.Id, State = reason, ExitCode = exit }).ToList(),
                State = state,
            };
        }
        StatePublicationException? publicationFailure = null;
        using var watchCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var workCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, owner.Settled);
        async Task BeforeLaunch(CancellationToken token)
        {
            if (!await owner.EnsureLiveAsync(OwnerCheck.Launch, token).ConfigureAwait(false))
                throw new OperationCanceledException(owner.Reason, token);
            token.ThrowIfCancellationRequested();
        }
        Task watcher = Task.CompletedTask;
        try
        {
        try
        {
            var admitted = entryAdmitted && !outputBusy && await owner.EnsureLiveAsync(OwnerCheck.Admission, cancellationToken).ConfigureAwait(false)
                && sourceGuard.Observe();
            if (admitted)
            {
                watcher = owner.WatchAsync(watchCancel.Token);
                result = await scheduler.RunAsync(new SchedulerRequest
            {
                Manifest = manifest,
                Rows = selected,
                RunDirectory = runDirectory,
                WorkingDirectory = repo,
                State = state,
                Slots = slots,
                Commit = request.Commit,
                KnownFlaky = request.KnownFlaky.Count > 0 ? request.KnownFlaky : manifest.Rerun.KnownFlaky,
                Width = width,
                SerialAll = request.Serial,
                RowTimeoutOverride = request.RowTimeoutMinutes is int row ? TimeSpan.FromMinutes(row) : null,
                TotalTimeout = TimeSpan.FromMinutes(totalMinutes),
                Budget = budget,
                Publish = Publish,
                BeforeLaunch = BeforeLaunch,
                CancellationReason = () => owner.Settled.IsCancellationRequested ? owner.Reason : null,
                AdmissionBlock = () => owner.Reason == "owner-unverified" ? owner.Reason : null,
                OwnerBound = owner.Bound,
                SourceGuard = sourceGuard,
                ExpectedSourceSha = request.ExpectedSourceSha,
                TimingRoot = Environment.GetEnvironmentVariable("ANTIPHON_TEST_TIMING_ROOT"),
                OutputLock = outputLock?.Handover,
                BuildObservation = buildObservation,
            }, workCancel.Token).ConfigureAwait(false);
            }
            else if (outputBusy)
            {
                state.Reason = "output_busy";
                state.Rows = selected.Select(row => new RowProgress { Id = row.Id, State = state.Reason, ExitCode = ExitCodes.SlotTimeout }).ToList();
                result = new SchedulerResult
                {
                    ExitCode = ExitCodes.SlotTimeout,
                    Rows = selected.Select(row => new RowRunResult { Id = row.Id, State = state.Reason, ExitCode = ExitCodes.SlotTimeout, Source = sourceGuard.Copy("unknown") }).ToList(),
                    State = state,
                };
            }
            else if (sourceGuard.Reason is not null)
            {
                state.Reason = sourceGuard.Reason;
                state.Rows = selected.Select(row => new RowProgress { Id = row.Id, State = state.Reason, ExitCode = ExitCodes.Invalid }).ToList();
                result = new SchedulerResult
                {
                    ExitCode = ExitCodes.Invalid,
                    Rows = selected.Select(row => new RowRunResult { Id = row.Id, State = state.Reason, ExitCode = ExitCodes.Invalid, Source = sourceGuard.Copy("unknown") }).ToList(),
                    State = state,
                };
            }
            else
            {
                result = OwnerRefused();
            }
        }
        catch (OperationCanceledException) when (owner.Ended.IsCancellationRequested)
        {
            result = OwnerRefused();
        }
        catch (StatePublicationException ex)
        {
            publicationFailure = ex;
            state.Reason = ex.Message;
            result = ex.PartialResult ?? new SchedulerResult { ExitCode = ExitCodes.Invalid, State = state };
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("scheduler crashed", ex);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (owner.Ended.IsCancellationRequested)
        {
            state.Reason = owner.Reason;
            result = new SchedulerResult { ExitCode = ExitCodes.ForOwnerReason(owner.Reason), Rows = result.Rows, State = state };
        }

        sourceGuard.Observe();
        if (sourceGuard.Reason is not null && !ExitCodes.IsOwnerOutcome(result.ExitCode))
        {
            state.Reason = sourceGuard.Reason;
            result = new SchedulerResult { ExitCode = ExitCodes.Invalid, Rows = result.Rows, State = state };
        }
        // A split row's Min is judged on its parts' total, which no single row can see.
        TrxParseResult? PartTrx(string id) => result.Rows.FirstOrDefault(row => row.Id == id)?.Trx;
        if (result.ExitCode == ExitCodes.Green
            && RowRedirects.Shortfall(manifest.Redirects, id => PartTrx(id)?.Executed,
                id => PartTrx(id) is { } trx ? PlatformSkip.Count(trx, platform.IsWindows) : 0) is string shortfall)
        {
            state.Reason = shortfall;
            result = new SchedulerResult { ExitCode = ExitCodes.RosterOrMin, Rows = result.Rows, State = state };
        }
        // The report heading describes the build binding shared by its rows. Command rows
        // have no build; test rows must all carry a verified binding to certify this run.
        var testRows = result.Rows.Where(row =>
            manifest.Checkpoints.FirstOrDefault(spec => spec.Id == row.Id)?.IsCommand != true).ToList();
        source.BuildSource = testRows.Count == 0 ? "notApplicable"
            : testRows.All(row => row.Source.BuildSource == "verified") ? "verified" : "unknown";
        var model = BuildReport(runDirectory, repo, request, manifest, state, result, context, cancellationToken);
        if (runtime.ReportHost is { } reportHost)
            model.Host = reportHost;
        async Task<int> RetainPublicationFailure(StatePublicationException failure)
        {
            state.ExitCode = model.ExitCode = ExitCodes.Invalid;
            state.Reason = model.Reason = failure.Message;
            model.Verdict = "RED";
            model.CleanedOutputs = false;
            model.OutputPaths = [];
            state.Budget = model.Budget = budget.Snapshot(admissionLimit);
            model.Evidence = Path.Combine(runDirectory, "report.md");
            var output = runtime.Output ?? Console.Error;
            foreach (var line in model.Rows.SelectMany(row => new[] { row.Line }.Concat(row.RerunLines))
                         .OfType<string>().Append(failure.Message))
            {
                output.WriteLine(line);
                try { Note(line); }
                catch (Exception logFailure) when (logFailure is IOException or UnauthorizedAccessException) { }
                catch (ObjectDisposedException) { } // Terminal publication follows log settlement.
            }
            try { ReportWriter.WriteFiles(context, runDirectory, model); }
            catch (Exception persistence) when (persistence is IOException or UnauthorizedAccessException)
            { output.WriteLine("checkpoint terminal persistence failed: " + persistence.Message); }
            try { await logWriter.FlushAsync().ConfigureAwait(false); }
            catch (Exception logFailure) when (logFailure is IOException or UnauthorizedAccessException)
            { output.WriteLine("checkpoint log persistence failed: " + logFailure.Message); }
            catch (ObjectDisposedException) { }
            try { await logWriter.DisposeAsync().ConfigureAwait(false); }
            catch (Exception logFailure) when (logFailure is IOException or UnauthorizedAccessException)
            { output.WriteLine("checkpoint log disposal failed: " + logFailure.Message); }
            return ExitCodes.Invalid;
        }
        if (publicationFailure is not null)
            return await RetainPublicationFailure(publicationFailure).ConfigureAwait(false);
        // Keep a nonterminal receipt until Git evidence, cleanup and owner settlement
        // determine the final exit. A failed terminal write must not expose an earlier green.
        state.Phase = "finishing";
        try { Publish(); }
        catch (StatePublicationException ex)
        { return await RetainPublicationFailure(ex).ConfigureAwait(false); }
        if (!owner.Ended.IsCancellationRequested && !string.IsNullOrWhiteSpace(request.Baseline))
        {
            var remaining = budget.RemainingExecution;
            if (remaining < TimeSpan.Zero)
                remaining = TimeSpan.Zero;
            var comparer = new BaselineComparer(driver, slots, remaining, BeforeLaunch, budget, admissionLimit);
            try
            {
                await comparer.CompareAsync(
                    repo,
                    runDirectory,
                    request.Baseline,
                    model.Rows.Where(row => row.Failures.Count > 0).ToList(),
                    manifest.Builds,
                    workCancel.Token).ConfigureAwait(false);
                model.Unlisted.AddRange(comparer.ToolRuns);
            }
            catch (Exception ex)
            {
                Note("baseline failed: " + ex.GetType().Name + ": " + ex.Message);
                model.Unlisted.Add("tool-run: baseline failed");
            }
        }

        if (owner.Bound && !owner.Ended.IsCancellationRequested)
            await owner.EnsureLiveAsync(OwnerCheck.Finishing, cancellationToken).ConfigureAwait(false);
        if (owner.Ended.IsCancellationRequested)
        {
            state.Reason = owner.Reason;
            model.ExitCode = ExitCodes.ForOwnerReason(owner.Reason);
            model.Verdict = "RED";
            model.Reason = owner.Reason;
        }

        var finalizationTime = runtime.TimeProvider ?? TimeProvider.System;
        var finalizationStarted = finalizationTime.GetTimestamp();
        var finalizationPhaseStarted = finalizationStarted;
        void FinalizationPhase(string phase)
        {
            var ended = finalizationTime.GetTimestamp();
            Note(FormattableString.Invariant($"FINALIZATION phase={phase} seconds={finalizationTime.GetElapsedTime(finalizationPhaseStarted, ended).TotalSeconds:F3}"));
            finalizationPhaseStarted = ended;
        }
        state.Budget = model.Budget = budget.Snapshot(admissionLimit);
        model.Evidence = Path.Combine(runDirectory, "report.md");
        var gitAppend = write.Append(Path.Combine(runDirectory, "git.txt"),
            $"\nsource={SourceEvidence.Token(source.Start)} sourceState={source.State} buildSource={source.BuildSource}\n",
            SafeWrite.Under(runDirectory));
        if (gitAppend is not null)
            throw new IOException("refused: " + gitAppend);
        cancellationToken.ThrowIfCancellationRequested();
        ReportWriter.WriteFiles(context, runDirectory, model);
        try
        {
            EvidenceFolder.Write(runDirectory, model, removeToolCopy: false, context: context,
                replayProperties: manifest.Build.Properties);
        }
        catch (Exception ex)
        {
            Note("evidence failed: " + ex.GetType().Name + ": " + ex.Message);
        }
        FinalizationPhase("evidence");

        // Builds use the projects' standard bin/ and obj/ (operator, 2026-12-21): the run owns no build output, so it
        // has nothing to clean and nothing to keep for a red run. --clean-outputs and --keep-outputs change nothing.
        model.OutputPaths = [];
        model.CleanedOutputs = false;
        FinalizationPhase("output-discovery");
        var cleanupStartedAt = buildObservation is null ? (DateTimeOffset?)null : finalizationTime.GetUtcNow();
        if (owner.Ended.IsCancellationRequested && model.ExitCode != ExitCodes.ForOwnerReason(owner.Reason))
        {
            state.Reason = owner.Reason;
            model.ExitCode = ExitCodes.ForOwnerReason(owner.Reason);
            model.Verdict = "RED";
            model.Reason = owner.Reason;
            ReportWriter.WriteFiles(context, runDirectory, model);
        }
        FinalizationPhase("output-cleanup");
        var cleanupEndedAt = buildObservation is null ? (DateTimeOffset?)null : finalizationTime.GetUtcNow();
        state.Budget = model.Budget = budget.Snapshot(admissionLimit);
        model.Budget.FinalizationSeconds = finalizationTime.GetElapsedTime(finalizationStarted).TotalSeconds;
        model.EndedAt = context.Time.GetUtcNow();
        model.WallSeconds = (model.EndedAt - model.StartedAt).TotalSeconds;
        if (budget.Reason is not null && model.ExitCode == ExitCodes.Green)
        {
            model.ExitCode = ExitCodes.Timeout;
            model.Verdict = "RED";
            model.Reason = budget.Reason;
        }
        try
        {
            var image = EvidenceFolder.IsExecutorImage(runDirectory, context: context)
                ? Path.Combine(runDirectory, "tool") : null;
            EvidenceContentPolicy.RequirePack(runDirectory, context.Io, runtime.EnvironmentLookup, cancellationToken, image);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var refusal = ex.Message.StartsWith("evidence_", StringComparison.Ordinal) ? ex.Message : "evidence_unreadable";
            model.CleanupRefusals.Add(refusal);
            if (model.ExitCode == ExitCodes.Green)
            {
                model.ExitCode = ExitCodes.Invalid;
                model.Verdict = "RED";
                model.Reason = refusal;
            }
        }
        ReportWriter.WriteFiles(context, runDirectory, model);
        FinalizationPhase("report-publication");
        watchCancel.Cancel();
        await watcher.ConfigureAwait(false);
        if (owner.Bound && !owner.Ended.IsCancellationRequested)
            await owner.EnsureLiveAsync(OwnerCheck.Publication, cancellationToken).ConfigureAwait(false);
        if (owner.Ended.IsCancellationRequested && model.ExitCode != ExitCodes.ForOwnerReason(owner.Reason))
        {
            state.Reason = owner.Reason;
            model.ExitCode = ExitCodes.ForOwnerReason(owner.Reason);
            model.Verdict = "RED";
            model.Reason = owner.Reason;
            ReportWriter.WriteFiles(context, runDirectory, model);
        }
        cancellationToken.ThrowIfCancellationRequested();
        Note("done exit=" + model.ExitCode);
        await logWriter.FlushAsync().ConfigureAwait(false);
        await logWriter.DisposeAsync().ConfigureAwait(false);
        state.Reason = model.Reason;
        try { Finish(state, model.ExitCode, Publish, () => { }, _ => { }, context, model.EndedAt); }
        catch (StatePublicationException ex)
        { return await RetainPublicationFailure(ex).ConfigureAwait(false); }
        // After the terminal state: a run whose own publication failed must leave no green project report behind. A missing
        // project report certifies nothing, so a refused write only costs that receipt.
        try { ProjectReports.Write(context, runDirectory, model); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { (runtime.Output ?? Console.Error).WriteLine("project reports unavailable: " + ex.Message); }
        if (buildObservation is not null)
            runtime.BuildObservationPublication.Queue(token => buildObservation.PublishAsync(
                runtime.BuildObservationJournal, Console.Error.WriteLine, cleanupStartedAt, cleanupEndedAt, model.CleanedOutputs, token),
                runtime.TimeProvider);
        return model.ExitCode;
        }
        finally
        {
            watchCancel.Cancel();
            await watcher.ConfigureAwait(false);
        }
    }

    public readonly record struct StartResult(int ExitCode, string RunDirectory);

    private static ITaskOwnerGuard CreateOwnerGuard(Runtime runtime, TaskOwnerGuardOptions options) =>
        runtime.OwnerGuard?.Invoke(options) ?? new TaskOwnerGuard(runtime.EnvironmentLookup, runtime.OwnerHandler, runtime.Delay,
            options.ExpectedTaskId, options.ExpectedSessionId, runtime.OwnerDeadline, runtime.OwnerClock,
            runtime.OwnerUncertaintyBudget, options.Log, options.ExpectedAttempt, options.AssignmentNotApplicable);

    public static string CreateRun(CheckpointManifest manifest, RunRequest request, string repo, Runtime? runtime = null)
    {
        runtime ??= new Runtime();
        var context = runtime.CleanupContext;
        var write = new CheckpointWrite(context);
        ManifestValidator.Validate(manifest, repo);
        var selected = manifest.Checkpoints.Where(row => request.Rows.Count == 0 || request.Rows.Contains(row.Id)).ToList();
        if (selected.Count == 0)
            throw new ManifestValidationException("rows", "no checkpoints selected");
        var resultsRoot = Path.GetFullPath(Path.IsPathRooted(manifest.ResultsRoot) ? manifest.ResultsRoot : Path.Combine(repo, manifest.ResultsRoot));
        var resultsOwnership = SafeWrite.Under(resultsRoot, gitExecutable: runtime.GitExecutable);
        SafeWrite.Require(write.CreateDirectory(resultsRoot, resultsOwnership));
        // Runs do not reclaim any older repository paths.
        var runId = runtime.RunStamp?.Invoke() ?? RepoPaths.RunId(context);
        var runDirectory = Path.Combine(resultsRoot, runId);
        SafeWrite.Require(write.CreateFreshDirectory(runDirectory, resultsOwnership));
        try
        {
            (runtime.OwnershipWrite ?? ((run, record) => RunOwnershipStore.Write(run, record, context)))(runDirectory, new RunOwnership
            {
                RunId = runId,
                RunDirectory = Path.GetFullPath(runDirectory),
                Starter = (runtime.ProcessProbe ?? new ProcessIdentityProbe(context)).Current(),
            });
            TestRootGuard.RegisterRun(runDirectory, context);
            WriteRunText(context, runDirectory, "manifest.resolved.yaml", ManifestLoader.ToYaml(manifest));
            request.RepoRoot = repo;
            request.Rows = selected.Select(row => row.Id).ToList();
            var capture = runtime.SourceCapture ?? SourceSnapshot.CaptureFor(runtime.Git);
            request.Source = new SourceEvidence { Start = capture(repo), SourceMode = request.Source.SourceMode };
            if (request.ExpectedSourceSha is not null)
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(request.ExpectedSourceSha, "^(?:[0-9a-f]{40}|[0-9a-f]{64})$"))
                    throw new ManifestValidationException("expected-source-sha", "expected source SHA must be a normalized full object ID");
                if (request.Source.Start.CaptureStatus != "known" || request.Source.Start.DirtyFiles != 0 ||
                    request.Source.Start.Commit != request.ExpectedSourceSha)
                    throw new ManifestValidationException("source", "source_mismatch or source_dirty");
            }
            else if (request.Source.SourceMode == SourceEvidence.StrictMode && request.Source.Start.DirtyFiles != 0)
                throw new ManifestValidationException("source", "source_dirty: --strict-source needs a clean tracked tree");
            if (string.IsNullOrWhiteSpace(request.Commit))
                request.Commit = request.Source.Start.Commit ?? (runtime.Git ?? CheckpointGitAdapter.Instance).DescribeHead(repo);
            if (string.IsNullOrWhiteSpace(request.Branch))
                request.Branch = runtime.SourceBranch ?? (runtime.Git ?? CheckpointGitAdapter.Instance).DescribeBranch(repo);
            WriteRunText(context, runDirectory, "request.json", JsonSerializer.Serialize(request, Json));
            return runDirectory;
        }
        catch
        {
            if (ContainedCleanup.SafeAncestors(runDirectory, context) && ContainedCleanup.SafeTree(runDirectory, 10000, context))
                _ = runDirectory; // retain partial run evidence
            throw;
        }
    }

    public static StartResult Start(CheckpointManifest manifest, RunRequest request, string repo, TextWriter output) =>
        StartAsync(manifest, request, repo, output).GetAwaiter().GetResult();

    public static async Task<StartResult> StartAsync(CheckpointManifest manifest, RunRequest request, string repo, TextWriter output, Runtime? runtime = null)
    {
        runtime ??= new Runtime();
        var context = runtime.CleanupContext;
        var write = new CheckpointWrite(context);
        using var owner = CreateOwnerGuard(runtime, new TaskOwnerGuardOptions());
        if (!await owner.AdmitStarterAsync(runtime.CancellationToken).ConfigureAwait(false))
        {
            var detail = owner.AssignmentFailure is null ? "" : ": " + owner.AssignmentFailure;
            output.WriteLine("CHECKPOINT owner " + owner.Reason + detail);
            return new StartResult(ExitCodes.ForOwnerReason(owner.Reason), "");
        }

        var resultsPreview = Path.GetFullPath(Path.IsPathRooted(manifest.ResultsRoot) ? manifest.ResultsRoot : Path.Combine(repo, manifest.ResultsRoot));
        if (TaskStorageAdmission.Refusal(runtime, repo, manifest.Builds.Select(b => b.Project),
                resultsPreview, owner.TaskId, baseline: request.Baseline) is { } refusal)
        {
            output.WriteLine("refused: " + refusal);
            return new StartResult(ExitCodes.Invalid, "");
        }
        var writeRoots = new List<string> { resultsPreview };
        foreach (var build in manifest.Builds)
        {
            var closure = ProjectWriteRoots.TryCollect(repo, build.Project, out var directories);
            if (closure is not null)
            {
                output.WriteLine("refused: " + closure);
                return new StartResult(ExitCodes.Invalid, "");
            }

            writeRoots.AddRange(directories);
        }

        var preflight = write.Preflight(repo, writeRoots, runtime.GitExecutable);
        if (preflight is not null)
        {
            output.WriteLine("refused: " + preflight);
            return new StartResult(ExitCodes.Invalid, "");
        }

        request.OwnerTaskId = owner.TaskId;
        request.OwnerSessionId = owner.SessionId;
        request.OwnerAttempt = owner.Attempt;
        request.OwnerAssignmentNotApplicable = owner.AssignmentNotApplicable;
        var runDirectory = CreateRun(manifest, request, repo, runtime);
        var resultsRoot = Path.GetDirectoryName(runDirectory)!;
        var runId = Path.GetFileName(runDirectory);
        var ownership = RunOwnershipStore.Read(runDirectory, context, runtime.CancellationToken)!;
        try
        {
            var stateRefusal = new RunStateStore(context).Write(Path.Combine(runDirectory, "state.json"),
                new RunState { RunId = runId, Phase = "starting", StartedAt = context.Time.GetUtcNow() });
            if (stateRefusal is not null)
                throw new InvalidOperationException("refused: " + stateRefusal);
            (runtime.CopyToolOutput ?? ((source, destination) => ShadowCopy.CopyToolOutput(source, destination, context)))(ToolSource(runtime), Path.Combine(runDirectory, "tool"));
            ownership.ToolCopy = ToolCopyAuthority.Seal(runDirectory, ownership, context);
        }
        catch
        {
            // This starter has not published launch intent; its partial run evidence remains in place.
            if (ContainedCleanup.SafeTree(runDirectory, 10000, context)) _ = runDirectory; // retain partial run evidence
            throw;
        }
        var dll = Path.Combine(runDirectory, "tool", "Antiphon.Checkpoints.dll");
        var launch = new LaunchRequest("dotnet", [dll, "execute", "--run", runDirectory], repo)
        { ErrorFile = Path.Combine(runDirectory, DetachedLauncher.ErrorFileName) };
        ownership.Phase = "launch-attempted";
        try { (runtime.OwnershipWrite ?? ((run, record) => RunOwnershipStore.Write(run, record, context)))(runDirectory, ownership); }
        catch
        {
            // Launch has not been invoked. This starter's partial run evidence remains in place.
            if (ContainedCleanup.SafeAncestors(runDirectory, context) && ContainedCleanup.SafeTree(runDirectory, 10000, context))
                _ = runDirectory; // retain partial run evidence
            throw;
        }
        LaunchOutcome outcome;
        try
        {
            outcome = runtime.LaunchWithOutcome?.Invoke(launch)
                ?? new LaunchOutcome(LaunchKind.Started,
                    runtime.Launch?.Invoke(launch) ?? new DetachedLauncher(new RuntimePlatform()).Start(launch));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            // The native API refused to create a process; no executor can use this image.
            RecordNotStarted();
            if (ContainedCleanup.SafeAncestors(runDirectory, context) && ContainedCleanup.SafeTree(runDirectory, 10000, context))
                _ = runDirectory; // retain partial run evidence
            throw;
        }
        if (outcome.Kind == LaunchKind.NotStarted)
        {
            RecordNotStarted();
            if (ContainedCleanup.SafeAncestors(runDirectory, context) && ContainedCleanup.SafeTree(runDirectory, 10000, context))
                _ = runDirectory; // retain partial run evidence
            output.WriteLine("CHECKPOINT native launch refused run=" + runId);
            return new StartResult(ExitCodes.Invalid, runDirectory);
        }
        if (outcome.Kind == LaunchKind.Unknown)
        {
            output.WriteLine("CHECKPOINT launch-outcome-unknown run=" + runId + " path=" + runDirectory);
            return new StartResult(ExitCodes.Invalid, runDirectory);
        }
        var pid = outcome.Pid;
        ProcessIdentity? launched = outcome.Identity;
        if (launched is null)
        {
            try { launched = (runtime.ProcessProbe ?? new ProcessIdentityProbe(context)).Capture(pid); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        }
        if (launched is not null)
        {
            ownership.Launched = launched;
            ownership.Phase = "launched";
            try { (runtime.OwnershipWrite ?? ((run, record) => RunOwnershipStore.Write(run, record, context)))(runDirectory, ownership); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                output.WriteLine("CHECKPOINT launch custody write failed run=" + runId + " reason=" + ex.GetType().Name);
                return new StartResult(ExitCodes.Invalid, runDirectory);
            }
        }
        // No shared latest file is written; the run id identifies fresh evidence.
        // An executor can already be running or done; the starter does not publish progress.
        output.WriteLine($"RUN {runId} started rows={request.Rows.Count} executor={pid}");
        return new StartResult(ExitCodes.Green, runDirectory);

        void RecordNotStarted()
        {
            ownership.Phase = "not-started";
            ownership.Launched = null;
            try { (runtime.OwnershipWrite ?? ((run, record) => RunOwnershipStore.Write(run, record, context)))(runDirectory, ownership); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Failed publication keeps the old ambiguous journal and therefore retains the copy.
                output.WriteLine("CHECKPOINT no-launch custody write failed run=" + runId + " reason=" + ex.GetType().Name);
            }
        }
    }

    public static void Finish(RunState state, int exitCode, Action publish, Action cleanup, Action<string> note,
        CheckpointCleanupContext? context = null, DateTimeOffset? endedAt = null)
    {
        context ??= CheckpointCleanupDefaults.Context;
        state.Phase = "done";
        state.EndedAt = endedAt ?? context.Time.GetUtcNow();
        state.ExitCode = exitCode;
        publish();
        try
        {
            cleanup();
        }
        catch (Exception ex)
        {
            note(ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// The run's execution allowance in minutes: the request's --total-timeout, else the plan's totalTimeoutMinutes
    /// directive, else the sum rule over the selected rows' estimates (RowTimeout.DeriveTotalMinutes).
    /// </summary>
    internal static int TotalMinutes(RunRequest request, CheckpointManifest manifest, IEnumerable<CheckpointSpec> selected) =>
        request.TotalTimeoutMinutes
        ?? manifest.Timeouts.ExplicitTotalMinutes
        ?? RowTimeout.DeriveTotalMinutes(selected.Select(row => row.EstimatedMinutes ?? 0), null);

    public static ReportModel BuildReport(
        string runDirectory,
        string repo,
        RunRequest request,
        CheckpointManifest manifest,
        RunState state,
        SchedulerResult result, CheckpointCleanupContext? context = null, CancellationToken cancellationToken = default)
    {
        context ??= CheckpointCleanupDefaults.Context;
        var rows = new List<ReportRow>();
        foreach (var row in result.Rows)
        {
            var spec = manifest.Checkpoints.FirstOrDefault(item => item.Id == (row.Id.Length > 0 ? row.Id : IdFromLine(row.Line)));
            rows.Add(ToReportRow(row, spec));
        }

        var chargedBuilds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.Where(item => item.Timings is not null && item.Build is not null))
        {
            var build = state.Builds.FirstOrDefault(item => item.Id == row.Build);
            var first = chargedBuilds.Add(row.Build!);
            row.Timings!.ProducingBuild = row.Build;
            row.Timings.BuildSeconds = first ? build?.Seconds : 0;
            row.Timings.BuildSlotWaitSeconds = first ? build?.WaitedSeconds : 0;
            row.Timings.RowSlotWaitSeconds = row.WaitedSeconds;
            row.Timings.SlotWaitSeconds = row.Timings.BuildSlotWaitSeconds + row.Timings.RowSlotWaitSeconds;
        }

        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(row.Line))
                continue;
            row.Line = CheckpointLine.Format(new CheckpointLineModel
            {
                Name = row.Id,
                Commit = request.Commit,
                Source = row.Source,
                Build = row.State == "build-failed" ? "failed" : "n/a",
                Filter = row.Filter ?? row.Command ?? "",
                Executed = row.Executed?.ToString(CultureInfo.InvariantCulture) ?? "n/a",
                Passed = row.Passed?.ToString(CultureInfo.InvariantCulture) ?? "n/a",
                Failed = row.Failed?.ToString(CultureInfo.InvariantCulture) ?? "n/a",
                Skipped = row.Skipped?.ToString(CultureInfo.InvariantCulture) ?? "n/a",
                Trx = "n/a",
                Slot = row.Slot ?? "skipped",
                SlotReason = row.SlotReason,
                WaitedSeconds = row.WaitedSeconds,
                Command = row.Command is not null,
                Timeout = row.State == "timeout" ? "total" : null,
            });
        }

        var ended = context.Time.GetUtcNow();
        var model = new ReportModel
        {
            SchemaVersion = rows.Any(row => row.Repeat is not null) ? 3 : 2,
            RunId = state.RunId,
            ManifestPath = Path.Combine(runDirectory, "manifest.resolved.yaml"),
            ManifestHash = Hash(ReceiptFile.ReadText(context, Path.Combine(runDirectory, "manifest.resolved.yaml"), cancellationToken)),
            Commit = request.Commit,
            Source = state.Source,
            Branch = request.Branch,
            Worktree = repo,
            Analyzers = AnalyzerPolicy.State(manifest.Build.Properties),
            Host = HostSnapshot.Report(),
            StartedAt = state.StartedAt,
            EndedAt = ended,
            WallSeconds = (ended - state.StartedAt).TotalSeconds,
            SequentialEquivalentSeconds = rows.Sum(row => row.Seconds),
            ExitCode = result.ExitCode,
            Reason = state.Reason,
            Budget = state.Budget,
            Verdict = result.ExitCode == 0 ? "GREEN" : "RED",
            Builds = state.Builds.Select(build => new ReportBuild
            {
                Id = build.Id,
                Project = manifest.Builds.FirstOrDefault(item => item.Id == build.Id)?.Project ?? "",
                Output = BuildLabel.DefaultOutput(manifest.Builds.FirstOrDefault(item => item.Id == build.Id)?.Project),
                State = build.State,
                Seconds = build.Seconds,
                Slot = build.Slot,
                SlotReason = build.SlotReason,
                WaitedSeconds = build.WaitedSeconds,
                DeadlineMinutes = build.DeadlineMinutes,
                ExecutedSeconds = build.ExecutedSeconds,
                WallSeconds = build.WallSeconds,
                TerminalReason = build.TerminalReason,
                Source = build.Source,
            }).ToList(),
            Rows = rows,
            Unlisted = [],
            Redirects = RowRedirects.WithTotals(manifest.Redirects, id => rows.FirstOrDefault(row => row.Id == id)?.Executed),
            MaxConcurrentRows = state.MaxConcurrentRows,
            MaxConcurrentBuilds = state.MaxConcurrentBuilds,
        };
        return model;
    }

    private static ReportRow ToReportRow(RowRunResult row, CheckpointSpec? spec)
    {
        // Only an admission failure carries a reason on a build-failed placeholder.
        int? countWithoutTrx = row.State is "slot-refused" or "slot-timeout"
            || (row.State == "build-failed" && row.SlotReason is not null) ? 0 : null;
        var report = new ReportRow
        {
            Id = spec?.Id ?? "",
            Group = spec?.Group,
            Filter = spec?.Filter,
            Command = spec?.Command,
            Build = spec?.Build,
            State = row.State,
            Source = row.Source,
            ExitCode = row.ExitCode,
            Slot = row.Slot.Length == 0 ? null : row.Slot,
            SlotReason = row.SlotReason,
            WaitedSeconds = row.WaitedSeconds,
            Executed = row.Trx?.Executed ?? countWithoutTrx,
            Passed = row.Trx?.Passed ?? countWithoutTrx,
            Failed = row.Trx?.Failed ?? countWithoutTrx,
            Skipped = row.Trx?.Skipped ?? countWithoutTrx,
            Reruns = row.Reruns,
            Repeat = row.Repeat,
            Timings = row.Timings,
            Trx = row.TrxPath,
            Seconds = row.Seconds,
            ExecutedSeconds = row.ExecutedSeconds,
            WallSeconds = row.WallSeconds,
            TerminalReason = row.EvidenceRefusal ?? row.TerminalReason,
            Line = row.Line,
            JournalDiagnostic = row.JournalDiagnostic,
            RerunLines = row.RerunLines,
            SlowClasses = row.Trx?.SlowClasses ?? [],
            Failures = row.Trx?.Failures.Select(failure => new ReportFailure
            {
                Name = failure.Name,
                Message = failure.Message,
                StackTrace = failure.StackTrace,
                StdOut = failure.StdOut,
                DurationSeconds = failure.DurationSeconds,
            }).ToList() ?? [],
        };
        if (report.Id.Length == 0)
            report.Id = row.Id.Length > 0 ? row.Id : IdFromLine(row.Line);
        return report;
    }

    private static string IdFromLine(string line)
    {
        if (line.StartsWith("CHECKPOINT ", StringComparison.Ordinal))
        {
            var rest = line["CHECKPOINT ".Length..];
            var space = rest.IndexOf(' ');
            return space > 0 ? rest[..space] : rest;
        }

        return "";
    }

    private static string Hash(string text)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
