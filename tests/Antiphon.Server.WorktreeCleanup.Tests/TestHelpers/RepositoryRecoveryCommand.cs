using System.Diagnostics;
using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Server.Infrastructure.Git;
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

    internal static string KernelIdentity(int pid, bool reused = false)
    {
        var platform = new Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo();
        var tick = platform.Process(pid).StartToken;
        return FormattableString.Invariant($"{platform.BootId}/{tick + (reused ? 1 : 0)}");
    }

    internal static RepositoryChildJournal.ChildRecord CurrentChild(string common, bool reused = false)
    {
        var pid = Environment.ProcessId;
        var ticks = StartTicks(pid);
        return new(1, common, pid, !OperatingSystem.IsLinux() && reused ? ticks + 1 : ticks,
            KernelIdentity: OperatingSystem.IsLinux() ? KernelIdentity(pid, reused) : null);
    }

    internal static async Task SimulateReuseAsync(string path)
    {
        var record = await RepositoryChildJournalReader.ReadAsync(path) ?? throw new InvalidDataException();
        var reused = OperatingSystem.IsLinux()
            ? record with { KernelIdentity = KernelIdentity(record.ProcessId!.Value, reused: true) }
            : record with { StartTicks = record.StartTicks + 1 };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(reused));
    }

    /// <summary>A process's start identity as the recovery reads it (in this process).</summary>
    internal static long StartTicks(int processId)
    {
        using var process = Process.GetProcessById(processId);
        return process.StartTime.ToUniversalTime().Ticks;
    }
}
