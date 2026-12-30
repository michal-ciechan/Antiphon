using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// Proof that a live process descends from one mutating git child after the parent-pid walk
/// has lost it. The walk misses a reparented grandchild: a POSIX double fork, or an msys
/// <c>sleep</c> whose Windows parent was the exited fork stub. The child and everything it
/// starts inherit <see cref="Variable"/>. On Windows they also join one job object, assigned
/// as soon as the child starts. The budget kill terminates that job, which reaches a reparented
/// holder. A process that holds the redirected pipe without either proof is a stranger. It
/// does not keep the journal fence. Every "cannot tell" keeps it: an environ that cannot be read,
/// a hidden process table, and a job the child joined only after it could already spawn.
/// </summary>
internal sealed class OwnedChildMarker : IDisposable
{
    internal const string Variable = OwnedGitProcess.MarkerVariable;

    private static readonly TimeSpan LookAgainFor = TimeSpan.FromSeconds(1);

    private IntPtr _job;

    private OwnedChildMarker(string value, IntPtr job)
    {
        Value = value;
        _job = job;
    }

    public string Value { get; }

    private Func<string, byte[]>? _readEnviron;
    /// <summary>Test seam for one environ read. Production passes its cleanup token through to procfs.</summary>
    internal Func<string, byte[]> ReadEnviron
    {
        get => _readEnviron ?? (path => new LinuxProcOperations().ReadEnvironmentAsync(
            int.Parse(Path.GetFileName(Path.GetDirectoryName(path))!, CultureInfo.InvariantCulture),
            CancellationToken.None).AsTask().GetAwaiter().GetResult());
        set => _readEnviron = value;
    }

    /// <summary>Test seam: a stand-in job's active process count, read in place of the Windows job.</summary>
    internal Func<uint?>? JobProbe { get; set; }

    internal bool UsesLinuxCensus => OperatingSystem.IsLinux() && JobProbe is null;

    /// <summary>The job held the child before it could run or spawn. Only then does an empty job
    /// prove that no owned process lives. <see cref="Attach"/> runs after
    /// <see cref="Process.Start(ProcessStartInfo)"/>, so production leaves it false: a grandchild
    /// started before the assignment and then reparented is outside the job.</summary>
    internal bool AssignedBeforeSpawn { get; set; }

    /// <summary>Linux: the root's <c>/proc/&lt;pid&gt;/stat</c> start time in clock ticks since boot.
    /// No descendant can start before it.</summary>
    internal long? RootStartTime { get; private set; }

    internal static OwnedChildMarker Create(Action<string> log)
    {
        var job = IntPtr.Zero;
        if (OperatingSystem.IsWindows())
        {
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                log("repository_child_job unavailable reason=create_win32_" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture));
        }
        return new OwnedChildMarker(Guid.NewGuid().ToString("N"), job);
    }

    internal void Apply(ProcessStartInfo start) => start.Environment[Variable] = Value;

    /// <summary>Windows: put the started child in the job. A child it started before this
    /// call is outside the job; the parent-pid walk still sees it while its parent lives.</summary>
    internal void Attach(Process child, Action<string> log)
    {
        if (OperatingSystem.IsLinux()) RootStartTime = StartTime("/proc/" + child.Id.ToString(CultureInfo.InvariantCulture));
        if (_job == IntPtr.Zero) return;
        try
        {
            if (AssignProcessToJobObject(_job, child.Handle)) return;
            log("repository_child_job unavailable reason=assign_win32_" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log("repository_child_job unavailable reason=" + ex.GetType().Name);
        }
        CloseJob();
    }

    /// <summary>Windows: terminate every job member, including a reparented holder the tree
    /// walk could not see. Members are all descendants of the owned child.</summary>
    internal void TerminateMembers(int rootPid, Action<string> log)
    {
        if (_job == IntPtr.Zero) return;
        var active = ActiveJobProcesses();
        var terminated = TerminateJobObject(_job, 1);
        var assigned = AssignedBeforeSpawn ? "before_spawn" : "after_start";
        log($"repository_child_job_terminate root={rootPid} active={Format(active)} terminated={terminated} assigned={assigned}");
    }

    /// <summary>Stop the live tree through the original handle before any marker census.
    /// Killing just the root first would reparent ssh and unmarked hook children.
    /// Only the subsequent orphan sweep can spare shared helpers.</summary>
    internal async Task<OwnedGitMembers> TerminateLinuxMembersAsync(Process process, Action<string> log)
    {
        var treeFailed = false;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            treeFailed = true;
            log(OwnedProcessTree.KillFailed(process.Id, ex.GetType().Name));
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                log(OwnedProcessTree.KillFailed(process.Id, error.GetType().Name));
            }
        }

        // Give other pending cancellations the handle before any expensive procfs I/O.
        await Task.Yield();
        var result = await SweepLinuxOrphansAsync(process.Id, log).ConfigureAwait(false);
        if (!process.HasExited)
        {
            using var grace = new CancellationTokenSource(LandingGit.KillDrainGrace);
            try { await process.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (grace.IsCancellationRequested) { }
        }
        // Even a complete marker scan cannot account for an unmarked tree member
        // when the handle kill failed. Keep the record for inherited-lock recovery.
        return treeFailed || !process.HasExited ? new(OwnedGitMembershipState.Unknown, result.Survivors) : result;
    }

    internal async Task<OwnedGitMembers> SweepLinuxOrphansAsync(int rootPid, Action<string> log)
    {
        using var members = new LinuxOwnedGitMembers(new LinuxProcOperations(_readEnviron), markerOnly: true);
        members.SetMarker(Value);
        var root = new OwnedGitRoot(rootPid, null, RootStartTime);
        var deadline = new OwnedGitDeadline(TimeProvider.System, LandingGit.KillDrainGrace);
        using var cleanup = new CancellationTokenSource(LandingGit.KillDrainGrace);
        var result = new OwnedGitMembers(OwnedGitMembershipState.Unknown);
        var signals = 0;
        try
        {
            while (deadline.Remaining > TimeSpan.Zero)
            {
                var sweep = await members.SweepAsync(root, deadline, cleanup.Token).ConfigureAwait(false);
                signals += sweep.Attempts;
                // A pass which saw a member cannot prove its own signal succeeded.
                // An already empty pass needs no second walk of the same host.
                result = sweep.Observed;
                if (result.State == OwnedGitMembershipState.Empty) break;
                await Task.Delay(25, cleanup.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cleanup.IsCancellationRequested) { }
        log($"repository_child_linux_terminate root={rootPid} signals={signals} state={result.State} survivors={result.Survivors}");
        return result;
    }

    /// <summary>True when a live process carries this marker, false when none does, null when
    /// that cannot be established. Windows reads the job; Linux reads every readable environ.</summary>
    internal bool? AnyAlive()
    {
        if (JobProbe is not null) return JobVerdict(AssignedBeforeSpawn, JobProbe());
        if (OperatingSystem.IsWindows())
            return _job == IntPtr.Zero ? null : JobVerdict(AssignedBeforeSpawn, ActiveJobProcesses());
        if (OperatingSystem.IsLinux()) return AnyEnvironCarries(Value, RootStartTime, new LinuxProcOperations(_readEnviron));
        return null;
    }

    /// <summary>A live member is ours. An empty job proves nothing unless the child was inside it
    /// before it could spawn (review bd90f6b5 D-2).</summary>
    internal static bool? JobVerdict(bool assignedBeforeSpawn, uint? active) =>
        active is not uint count ? null
        : count > 0 ? true
        : assignedBeforeSpawn ? false
        : null;

    /// <summary>Linux: a live process whose initial environment carries the marker. A zombie has
    /// an empty environ and is not a writer. An environ that cannot be read (another uid, an
    /// undumpable or setuid descendant) is "cannot tell" unless that process started before the
    /// root, which no descendant can (review bd90f6b5 D-1). A process that is gone by the read is skipped.</summary>
    internal static bool? AnyEnvironCarries(string value, long? rootStartTime, ILinuxProcOperations proc)
    {
        using var members = new LinuxOwnedGitMembers(proc);
        members.SetMarker(value);
        // A process that is exiting has no readable environ (ESRCH), so on a busy host one look often meets one.
        // Look again for a short time. Only a complete later census answers "none"; the time limit never does.
        var again = new OwnedGitDeadline(TimeProvider.System, LookAgainFor);
        while (true)
        {
            var result = members.ProbeAsync(new OwnedGitRoot(0, null, rootStartTime),
                new OwnedGitDeadline(TimeProvider.System, TimeSpan.FromSeconds(6)), CancellationToken.None)
                .AsTask().GetAwaiter().GetResult();
            if (result.Survivors > 0) return true;
            if (result.State == OwnedGitMembershipState.Empty) return false;
            if (again.Remaining == TimeSpan.Zero) return null;
            Thread.Sleep(25);
        }
    }

    private static long? StartTime(string entry)
    {
        try { return LinuxProcOperations.ReadIdentityFile(int.Parse(Path.GetFileName(entry), CultureInfo.InvariantCulture))?.StartTicks; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private uint? ActiveJobProcesses()
    {
        var info = new JobBasicAccounting();
        return QueryInformationJobObject(_job, JobObjectBasicAccountingInformation, ref info,
            (uint)Marshal.SizeOf<JobBasicAccounting>(), IntPtr.Zero)
            ? info.ActiveProcesses
            : null;
    }

    private static string Format(uint? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    private void CloseJob()
    {
        if (_job == IntPtr.Zero) return;
        _ = CloseHandle(_job);
        _job = IntPtr.Zero;
    }

    /// <summary>No KILL_ON_JOB_CLOSE: closing the handle leaves the members running, so a
    /// server death still leaves the journal and its live child for recovery.</summary>
    public void Dispose() => CloseJob();

    private const int JobObjectBasicAccountingInformation = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicAccounting
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, ref JobBasicAccounting info,
        uint length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
