using Antiphon.Nightly;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Scripts.Nightly;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The recover-repository-children command (Antiphon.Nightly.RepositoryChildRecovery, which replaced
/// scripts/recover-repository-children.ps1 in unit 23 of the 2026-11-22 plan) run in this process as the CLI runs it: real git,
/// the real file system and the process identity read now. A test may replace git. Nothing launches a script.
/// </summary>
internal static class RepositoryRecoveryCommand
{
    internal static (int Exit, string Output, string Error) Run(string repository, params string[] options) =>
        RunWithGit(repository, NightlyNativeGit.Run, options);

    internal static (int Exit, string Output, string Error) RunWithGit(string repository, NightlyGit git, params string[] options)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var host = new NightlyHost
        {
            Clock = TimeProvider.System,
            Git = git,
            Launcher = new RecordingLauncher(),
            Processes = new NightlyProcessTable(),
            Probe = new NightlyHostProbe(),
            Out = output,
            Error = error,
            Trace = TextWriter.Null,
        };
        var exit = RepositoryChildRecovery.Run(RepositoryChildRecoveryOptions.Parse(["--repository", repository, .. options]), host,
            new System.IO.Abstractions.FileSystem(), RepositoryChildRecovery.Identify);
        (int Exit, string Output, string Error) result = (exit, output.ToString(), error.ToString());
        Console.WriteLine($"C452_RECOVERY exit={result.Exit} stdout={result.Output} stderr={result.Error}");
        return result;
    }

    internal static string KernelIdentity(int pid, string? pidNamespace = null)
    {
        var platform = new Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo();
        return FormattableString.Invariant($"{pidNamespace ?? platform.PidNamespace}/{platform.BootId}/{platform.Process(pid).StartToken}");
    }

    internal static ProcessStartIdentity StartIdentity(System.Diagnostics.Process child, bool reused)
    {
        var ticks = child.StartTime.ToUniversalTime().Ticks;
        var offset = reused ? 1 : 0;
        if (!OperatingSystem.IsLinux()) return new(ticks + offset);
        var platform = new Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo();
        return new(ticks, new(platform.BootId, platform.Process(child.Id).StartToken + offset), platform.PidNamespace);
    }

    internal static RepositoryChildJournal.ChildRecord CurrentChild(string common, bool reused = false)
    {
        using var child = System.Diagnostics.Process.GetCurrentProcess();
        var start = StartIdentity(child, reused);
        return new(1, common, child.Id, start.UtcTicks, KernelIdentity: start.KernelIdentity);
    }

    /// <summary>Read the landing row's token independently of the journal writer.</summary>
    internal static long StartTicks(int processId)
    {
        using var process = System.Diagnostics.Process.GetProcessById(processId);
        return StartIdentity(process, reused: false).Token;
    }
}
