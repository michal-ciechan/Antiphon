using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// The desktop land verifier. With a build-slot gate (the DI registration, CARD-0589 S4) the build
/// and test run hold one host build slot; constructed bare (tests) it builds unbudgeted as before.
/// </summary>
public sealed class LandingVerifier(ILogger<LandingVerifier>? logger = null, IBuildSlotGate? buildSlots = null,
    LandVerificationArtifacts? artifacts = null, IOptions<LandingSettings>? settings = null,
    LandVerificationWaits? waits = null) : ILandingVerifier
{
    internal AgentTaskLandService.LandProcessRunner? RunProcess { get; init; }
    public async Task<LandingVerification> VerifyAsync(string worktree, string? filter, CancellationToken ct)
    {
        using var observer = new Observer(worktree, logger, null, null);
        var result = await AgentTaskLandService.VerifyWithObserverAsync(worktree, filter, observer, ct, buildSlots, RunProcess);
        return Reported(result);
    }

    public async Task<LandingVerification> VerifyAsync(string worktree, string? filter,
        LandingVerificationCorrelation correlation, CancellationToken ct)
    {
        using var observer = new Observer(worktree, logger, correlation, waits);
        try
        {
            var generation = correlation.CommonDirectory is { } common
                ? await (artifacts ?? new LandVerificationArtifacts()).PrepareAsync(common, worktree,
                    settings?.Value.ReuseVerificationArtifacts ?? true, observer.Line, ct, correlation.TargetRef)
                : null;
            var built = false;
            var result = await AgentTaskLandService.VerifyWithObserverAsync(worktree, filter, observer, ct,
                buildSlots, RunProcess, artifactsPath: generation?.Path ?? correlation.ArtifactsPath, buildExited: build =>
                {
                    built = true;
                    // CARD-1994: MSBuild exits 0 or 1 after writing only what compiled, so the outputs stay
                    // incrementally valid for the next land. Any other status is a kill or crash: the
                    // generation stays building and the next land sets it aside.
                    if (build.Ok || build.ExitCode == 1) generation?.Complete();
                    else if (generation is not null)
                        observer.Line($"land_artifacts unfinished exit={build.ExitCode?.ToString() ?? "unknown"} {generation.Path}");
                }, lintClient: correlation.LintClient);
            // No build child ran (a build-slot timeout): the generation is as Prepare found it.
            if (!built) generation?.Complete();
            return Reported(result);
        }
        finally
        {
            // CARD-1470/1467: the live memory state ends with the verification; the land records the rest.
            observer.MemoryWait(null);
        }
    }

    private static LandingVerification Reported(LandVerification result) =>
        new(result.Ok, result.Ok ? result.Description : result.Step + " failed", result.MemoryWait,
            result.Ok ? null : result.Step, result.Ok ? null : result.KeptOutput)
        { ExitCode = result.ExitCode, ArtifactsPath = result.ArtifactsPath };

    // Regeneration holds the repository lease throughout. Windows joins a fresh job
    // per command. Linux keeps one journal across commands for the private temp owner.
    internal sealed class IndexObserver(string repository, Guid? taskId = null,
        Func<int?, long?, CancellationToken, Task>? record = null) : ILandingChildObserver, IDisposable
    {
        private RepositoryChildJournal? _journal;
        private Process? _gate;

        internal async Task<DerivedImpactRegenProcess> RunAsync(string file, IReadOnlyList<string> args,
            Action<ProcessStartInfo>? configure, CancellationToken ct)
        {
            Process? Start(ProcessStartInfo start)
            {
                start.RedirectStandardInput = true;
                foreach (var arg in args) start.ArgumentList.Add(arg);
                configure?.Invoke(start);
                // WindowsApps execution aliases can launch a packaged helper outside
                // the job. Let the gate and SDK find only unpackaged PATH tools.
                if (OperatingSystem.IsWindows() && start.Environment["PATH"] is string path)
                    start.Environment["PATH"] = string.Join(';', path.Split(';').Where(directory =>
                        !directory.Trim().Trim('"').Split('\\', '/').Contains("WindowsApps", StringComparer.OrdinalIgnoreCase)));
                start.ArgumentList.Insert(0, IndexChild.Switch);
                start.ArgumentList.Insert(0, typeof(IndexChild).Assembly.Location);
                return _gate = _journal!.Start(start);
            }

            var result = await AgentTaskLandService.RunProcessAsync(repository, this, ct, Start, file);
            return new(result.Ok, result.StdOut);
        }

        public async Task BeforeStartAsync(CancellationToken ct) =>
            _journal ??= await RepositoryChildJournal.BeginAsync(repository,
                new(taskId, RepositoryChildJournal.IndexPurpose), ct);

        public void StartFailed(Exception error)
        {
            var journal = _journal!;
            _journal = null;
            journal.StartFailed(error);
        }

        public async Task StartedAsync(Process child, CancellationToken ct)
        {
            if (await _journal!.StartedAsync(child, ct) is not long startTicks) return;
            if (record is not null) await record(child.Id, startTicks, ct);
            ct.ThrowIfCancellationRequested();
            using var input = child.StandardInput;
            input.BaseStream.WriteByte(1);
        }

        public async Task ExitedAsync(Process child, CancellationToken ct)
        {
            if (OperatingSystem.IsWindows())
            {
                _journal!.WindowsIndexExited(); // A failed join must leave _gate set.
                _journal = null;
            }
            _gate = null;
            if (record is not null) await record(null, null, ct);
        }

        public void Dispose()
        {
            if (_gate is null) _journal?.StreamsClosed();
            else _journal?.Dispose(); // Unconfirmed join keeps its journal for recovery.
        }
    }

    private sealed class Observer(string repository, ILogger<LandingVerifier>? logger, LandingVerificationCorrelation? correlation,
        LandVerificationWaits? waits) : ILandingChildObserver, IDisposable
    {
        private RepositoryChildJournal? _journal;
        private int? _processId;
        private long? _startTicks;
        public async Task BeforeStartAsync(CancellationToken ct) => _journal = await RepositoryChildJournal.BeginAsync(repository,
            correlation?.WindowId is Guid window ? new(correlation.TaskId, "land-verifier", window) : null, ct);
        public Process Start(ProcessStartInfo start) => _journal!.Start(start);
        public void StartFailed(Exception error) => _journal!.StartFailed(error);
        public async Task StartedAsync(Process child, CancellationToken ct)
        {
            _startTicks = await _journal!.StartedAsync(child, ct);
            _processId = child.Id;
        }
        public Task ExitedAsync(Process child, CancellationToken ct)
        {
            _journal!.Exited(child);
            return Task.CompletedTask;
        }
        public void Dispose() => _journal?.Dispose();
        public void Line(string line)
        {
            try { logger?.LogInformation("Landing verifier task {TaskId} operation {OperationId} request {RequestId}: {BuildSlotLine}",
                correlation?.TaskId, correlation?.OperationId, correlation?.RequestId, line); }
            catch (Exception) { }
        }
        public void MemoryWait(BuildSlotMemoryWait? wait)
        {
            if (waits is null || correlation?.RequestId is not Guid requestId) return;
            waits.Set(requestId, wait);
        }
        public void Completed()
        {
            try { logger?.LogInformation("Landing verifier joined task {TaskId} operation {OperationId} request {RequestId} child {ProcessId} start {StartTicks}; exit and streams drained",
                correlation?.TaskId, correlation?.OperationId, correlation?.RequestId, _processId, _startTicks); }
            catch (Exception) { }
        }
    }
}
