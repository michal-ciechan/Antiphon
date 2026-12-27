using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.SessionRunner;

/// <summary>Kernel process generation, stable across observers and distinct across boots.</summary>
public sealed record LinuxProcessIdentity(string BootId, long StartTicks)
{
    public static LinuxProcessIdentity? TryRead(int pid)
    {
        if (!OperatingSystem.IsLinux() || pid <= 0) return null;
        try
        {
            var boot = LinuxProcStat.BootId();
            return Guid.TryParse(boot, out _)
                ? new(boot, LinuxProcStat.Read(pid, File.ReadAllText).Token) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool TryParseStartTicks(string stat, out long ticks)
        => LinuxProcStat.TryParse(stat, out ticks, out _);
}
