using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Build;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// One land-worktree regeneration of <c>tests/derived-impact-index.json</c>.
/// The production path builds the repo's own driver under one build-slot hold, then runs it
/// (<c>dotnet run --project &lt;driver&gt; --no-build</c>) once. No PowerShell.
/// </summary>
internal interface IDerivedImpactIndexRegenerator
{
    Task<DerivedImpactRegenResult> RegenerateAsync(string landWorktree, LandingVerifier.IndexObserver observer, CancellationToken ct);
}

/// <summary><paramref name="Reason"/> is a short unprefixed reason.</summary>
internal sealed record DerivedImpactRegenResult(bool Succeeded, bool Changed, string? Reason,
    long Milliseconds, bool ToolchainUnavailable = false);

internal static class DerivedImpactIndexRegen
{
    internal const string RelativePath = "tests/derived-impact-index.json";
    internal const string CommitMessage = "chore(land): regenerate the derived impact index";
    internal const string FailurePrefix = "index-regen-failed:";
    internal const string UnavailablePrefix = "index-regen-unavailable:";
    internal const string ProjectRelative = "scripts/regenerate-derived-impact-index/Antiphon.DerivedImpactIndex.csproj";
    internal const int BudgetSeconds = 180;

    /// <summary>The driver build, in the land worktree: the checkout's SDK, no apphost, the slot's CPU grant when it has one.</summary>
    internal static IReadOnlyList<string> BuildArguments(int maxCpuCount)
    {
        var args = new List<string> { "build", ProjectRelative, "-p:UseAppHost=false", "--nologo" };
        if (maxCpuCount > 0)
            args.Add("-maxcpucount:" + maxCpuCount);
        return args;
    }

    /// <summary>
    /// One driver run over the land worktree, as <c>scripts/antiphon regenerate-derived-impact-index --no-build</c> runs it:
    /// <c>dotnet run</c> rather than <c>dotnet exec</c> of a fixed dll path, so the worktree's own project decides the output
    /// path (its target framework and configuration can differ from the ones this server was built with).
    /// </summary>
    internal static IReadOnlyList<string> RunArguments(string landWorktree) =>
        ["run", "--project", ProjectRelative, "--no-build", "-p:UseAppHost=false", "--", Path.GetFullPath(landWorktree)];

    /// <summary>
    /// CARD-2706: whether a landed change (<c>git diff --name-status --no-renames</c> rows) can move the index. The builder
    /// (DerivedImpactIndexBuilder.Build) reads only the tracked path set, the C# sources under src/, server/ and tests/,
    /// tests/impacted-classes.json and the OS-gated override list. So an added, deleted or retyped path, or a modified
    /// input (or the index itself, whose rebased bytes are a textual merge), makes it stale; any other edit cannot.
    /// </summary>
    internal static bool MakesStale(IReadOnlyList<(string Status, string Path)> changes) =>
        changes.Any(change => change.Status != "M" || IsInput(change.Path));

    /// <summary>
    /// The builder's inputs, plus (CARD-2723 A-3) the driver's own: its project folder, the sources its csproj links
    /// from outside src/, server/ and tests/, the root Directory.Build.* files and global.json.
    /// </summary>
    internal static bool IsInput(string path)
    {
        path = path.Replace('\\', '/');
        return path is RelativePath or "tests/impacted-classes.json" or "tests/derived-impact-index-known-os-gated.txt"
                or "global.json" or "tools/Antiphon.LandGraphAudit/ReleaseCompilerInputs.cs"
            || path.StartsWith("scripts/regenerate-derived-impact-index/", StringComparison.Ordinal)
            || path.StartsWith("Directory.Build.", StringComparison.Ordinal)
            || path.EndsWith(".cs", StringComparison.Ordinal)
                && (path.StartsWith("src/", StringComparison.Ordinal)
                    || path.StartsWith("server/", StringComparison.Ordinal)
                    || path.StartsWith("tests/", StringComparison.Ordinal));
    }

    /// <summary>CARD-2723 A-4: a regeneration that ran out of time; a Merge helper's regenerated index cannot help it.</summary>
    internal static bool IsTimeout(string? reason) => reason is "timeout" or "slot-timeout" or "toolchain-check-timeout";

    /// <summary>Exactly one conflict, and it is the derived-impact index. Any other shape stays a rebase conflict.</summary>
    internal static bool IsOnlyIndex(IReadOnlyList<string> paths)
    {
        if (paths.Count != 1) return false;
        var path = paths[0].Replace('\\', '/');
        return string.Equals(path, RelativePath, StringComparison.Ordinal);
    }
}

/// <summary>What one child did: whether it exited 0, and its standard output.</summary>
internal readonly record struct DerivedImpactRegenProcess(bool Ok, string StdOut);

/// <summary>
/// Runs the checkout's generator in the land worktree. A missing slot refuses; this path never builds unleased.
/// One hold covers the driver build and one <c>--no-build</c> driver run. No second solution build. CARD-2706: one run,
/// because the builder never reads the index it writes; a confirming second run cost about 40 s on every regenerating land.
/// <paramref name="run"/> starts one child (null: a real process); a test records the argv instead.
/// </summary>
internal sealed class DerivedImpactIndexRegenerator(IBuildSlotGate? slots, DerivedImpactIndexRegenerator.ChildRunner? run = null)
    : IDerivedImpactIndexRegenerator
{
    /// <summary>Starts <paramref name="file"/> with <paramref name="args"/> in <paramref name="cwd"/> and waits for it.</summary>
    internal delegate Task<DerivedImpactRegenProcess> ChildRunner(string cwd, string file, IReadOnlyList<string> args, CancellationToken ct);

    // A fixture may substitute the SDK payload while retaining the production process boundary.
    internal Action<ProcessStartInfo>? ConfigureChild { get; init; }
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    internal async Task<DerivedImpactRegenResult> RegenerateAsync(string landWorktree, CancellationToken ct)
    {
        using var observer = new LandingVerifier.IndexObserver(landWorktree);
        return await RegenerateAsync(landWorktree, observer, ct);
    }

    public async Task<DerivedImpactRegenResult> RegenerateAsync(string landWorktree,
        LandingVerifier.IndexObserver observer, CancellationToken ct)
    {
        if (run is not null) return await RegenerateCoreAsync(landWorktree, run, ct);
        using var temp = LeaseTempDirectory.TryCreate();
        var previous = LeaseTempDirectory.Ambient.Value;
        LeaseTempDirectory.Ambient.Value = temp?.DirectoryPath;
        try
        {
            return await RegenerateCoreAsync(landWorktree, (cwd, file, args, token) =>
                observer.RunAsync(file, args, ConfigureChild, token), ct);
        }
        finally
        {
            LeaseTempDirectory.Ambient.Value = previous;
        }
    }

    private async Task<DerivedImpactRegenResult> RegenerateCoreAsync(string landWorktree, ChildRunner runChild, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        long Elapsed() => Environment.TickCount64 - started;

        var project = Path.Combine(landWorktree, DerivedImpactIndexRegen.ProjectRelative);
        if (!File.Exists(project))
            return new(false, false, "missing-generator", Elapsed());

        // CARD-2723 D-1: `dotnet --list-sdks` ignores global.json. Only an answered, empty list (the runtime-only image,
        // whose dotnet host is on PATH) means no SDK; a non-zero exit or a dotnet missing from PATH refuses as a failure,
        // and a global.json the host cannot satisfy goes on to fail the driver build.
        using (var probeBudget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            probeBudget.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var sdks = await ListSdksAsync(landWorktree, runChild, probeBudget.Token);
                if (sdks is null)
                    return new(false, false, "toolchain-check-failed", Elapsed());
                if (string.IsNullOrWhiteSpace(sdks))
                    return new(false, false, "dotnet-sdk", Elapsed(), ToolchainUnavailable: true);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // CARD-2723: a probe that did not answer does not prove the SDK absent; it refuses as a failure.
                return new(false, false, "toolchain-check-timeout", Elapsed());
            }
        }
        var probeMilliseconds = Elapsed();
        if (slots is null)
            return new(false, false, "slot-missing", Elapsed());

        var name = Path.GetFileName(landWorktree.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) name = "land";
        BuildSlotHold? slot = null;
        try
        {
            slot = await slots.AcquireAsync("land-index-regen " + name, static _ => { }, ct);
            if (slot.Outcome == BuildSlotHoldOutcome.Timeout)
                return new(false, false, "slot-timeout", Elapsed());
            if (slot.Outcome == BuildSlotHoldOutcome.Unleased)
                return new(false, false, "slot-unleased", Elapsed());
            if (slot.Outcome is not (BuildSlotHoldOutcome.Granted or BuildSlotHoldOutcome.Unlimited))
                return new(false, false, "slot-missing", Elapsed());

            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(0,
                DerivedImpactIndexRegen.BudgetSeconds * 1000 - probeMilliseconds)), Clock);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            try
            {
                var build = await runChild(landWorktree, "dotnet", DerivedImpactIndexRegen.BuildArguments(slot.MaxCpuCount), budget.Token);
                if (budget.IsCancellationRequested && !ct.IsCancellationRequested)
                    return new(false, false, "timeout", Elapsed());
                if (!build.Ok)
                    return new(false, false, "build-failed", Elapsed());

                var result = await runChild(landWorktree, "dotnet", DerivedImpactIndexRegen.RunArguments(landWorktree), budget.Token);
                if (budget.IsCancellationRequested && !ct.IsCancellationRequested)
                    return new(false, false, "timeout", Elapsed());
                if (!result.Ok)
                    return new(false, false, "nonzero", Elapsed());
                if (result.StdOut.Contains("derived-impact-index unchanged", StringComparison.Ordinal))
                    return new(true, false, null, Elapsed());
                if (result.StdOut.Contains("derived-impact-index changed", StringComparison.Ordinal))
                    return new(true, true, null, Elapsed());
                return new(false, false, "unexpected-output", Elapsed());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new(false, false, "timeout", Elapsed());
            }
            catch (Exception)
            {
                return new(false, false, "nonzero", Elapsed());
            }
        }
        finally
        {
            if (slot is not null)
                await slots.ReleaseAsync(slot, static _ => { }, CancellationToken.None);
        }
    }

    /// <summary>The `dotnet --list-sdks` output, or null when dotnet did not answer (non-zero exit, not on PATH).</summary>
    private static async Task<string?> ListSdksAsync(string cwd, ChildRunner runChild, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var outcome = await runChild(cwd, "dotnet", ["--list-sdks"], ct);
            ct.ThrowIfCancellationRequested();
            return outcome.Ok ? outcome.StdOut : null;
        }
        catch (Win32Exception)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}

// The server binary doubles as a small, shell-free start barrier. EOF before approval means
// the server died before recording us. Keep the recorded root alive for the whole SDK command.
internal static class IndexChild
{
    internal const string Switch = "--land-index-child";

    internal static async Task<int> RunAsync(string[] arguments)
    {
        if (Console.OpenStandardInput().ReadByte() != 1) return 1;
        if (OperatingSystem.IsWindows()) OwnWindowsTree();
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("runner-start");
        await child.WaitForExitAsync();
        return child.ExitCode;
    }

    // Only this single-command gate owns the non-inheritable handle. The SDK and
    // all its descendants inherit membership, even if recovery misses a late spawn
    // or is interrupted after stopping the gate. Never start an uncontained SDK.
    private static void OwnWindowsTree()
    {
        using var job = CreateJobObjectW(0, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        const int extendedLimitInformation = 9;
        const uint killOnJobClose = 0x2000;
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = killOnJobClose } };
        using var gate = Process.GetCurrentProcess();
        if (!SetInformationJobObject(job, extendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>())
            || !AssignProcessToJobObject(job, gate.SafeHandle))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        // Closing here would kill the gate itself and lose the SDK exit code.
        // Leave this one handle to Windows to close on normal or forced process exit.
        job.SetHandleAsInvalid();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits limits, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
