using System.Globalization;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.SessionRunner;

public enum LinuxChildState { Unknown, Alive, Dead, Reused }

/// <summary>Kernel process generation, stable across observers and distinct across boots.</summary>
public sealed record LinuxProcessIdentity(string BootId, long StartTicks)
{
    public static LinuxProcessIdentity? TryRead(int pid)
    {
        if (!OperatingSystem.IsLinux() || pid <= 0) return null;
        try
        {
            var boot = LinuxProcStat.BootId(File.ReadAllText);
            return Guid.TryParse(boot, out _)
                ? new(boot, LinuxProcStat.Read(pid, File.ReadAllText).Token) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool TryParseStartTicks(string stat, out long ticks)
        => LinuxProcStat.TryParse(stat, out ticks, out _);

    public string ToJournalIdentity() => FormattableString.Invariant($"{BootId}/{StartTicks}");

    public static LinuxChildState ObserveJournal(int pid, string? kernelIdentity)
        => ObserveJournal(pid, kernelIdentity, File.ReadAllText);

    internal static LinuxChildState ObserveJournal(int pid, string? kernelIdentity, Func<string, string> read)
    {
        if (pid <= 0) return LinuxChildState.Unknown;
        try
        {
            if (!Guid.TryParseExact(LinuxProcStat.BootId(read), "D", out var boot))
                return LinuxChildState.Unknown;
            long expected = 0;
            if (kernelIdentity is not null)
            {
                if (kernelIdentity.Split('/') is not [var id, var tick]
                    || !Guid.TryParseExact(id, "D", out var recordedBoot)
                    || !long.TryParse(tick, NumberStyles.None, CultureInfo.InvariantCulture, out expected))
                    return LinuxChildState.Unknown;
                if (recordedBoot != boot) return LinuxChildState.Dead;
            }

            // As on master, an absent PID means dead even when the reader is in another PID namespace.
            (long Token, char State) process;
            try { process = LinuxProcStat.Read(pid, read); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            { return LinuxChildState.Dead; }
            if (process.State is 'Z' or 'X') return LinuxChildState.Dead;
            // UTC ticks alone cannot distinguish reader drift from PID reuse.
            if (kernelIdentity is null) return LinuxChildState.Unknown;
            return process.Token == expected ? LinuxChildState.Alive : LinuxChildState.Reused;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return LinuxChildState.Unknown; }
    }
}
