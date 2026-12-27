using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.SessionRunner.Contracts;

public enum ProcessIdentityState { Alive, Dead, Reused, Unknown }

/// <summary>One capture supplies both the rollback-compatible JSON and the landing row's Int64.</summary>
public readonly record struct ProcessStartIdentity(long UtcTicks, LinuxProcessIdentity? Linux = null, string? PidNamespace = null)
{
    // The high nibble distinguishes the database token from UTC ticks. A collision can only retain a fence.
    private const long LinuxTag = long.MinValue;
    private const long Payload = 0x0fff_ffff_ffff_ffff;

    public long Token => Linux is null ? UtcTicks : Encode(Linux);
    public string? KernelIdentity => Linux is null ? null
        : FormattableString.Invariant($"{PidNamespace}/{Linux.BootId}/{Linux.StartTicks}");

    private static bool IsValid(long value) => value > 0 || (OperatingSystem.IsLinux() && IsLinuxToken(value));
    private static bool IsLinuxToken(long value) => (value & ~Payload) == LinuxTag;

    public static ProcessStartIdentity Capture(Process process)
    {
        var utcTicks = process.StartTime.ToUniversalTime().Ticks;
        if (!OperatingSystem.IsLinux()) return new(utcTicks);
        var identity = LinuxProcessIdentity.TryRead(process.Id)
            ?? throw new InvalidOperationException("process_identity_unavailable");
        return new(utcTicks, identity, ReadPidNamespace());
    }

    private static string ReadPidNamespace()
    {
        try { return LinuxProcStat.PidNamespace(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unknown"; }
    }

    /// <summary>Resolve JSON before any PID lookup. Absence in a different namespace proves nothing.</summary>
    public static long? Resolve(long startTicks, string? kernelIdentity)
    {
        if (startTicks <= 0) return null;
        if (kernelIdentity is null) return startTicks;
        if (!OperatingSystem.IsLinux()
            || kernelIdentity.Split('/') is not [var ns, var boot, var start]
            || ns is "" or "unknown" || ns != ReadPidNamespace()
            || !Guid.TryParseExact(boot, "D", out _)
            || !long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
            return null;
        return Encode(new(boot, ticks));
    }

    internal static long Encode(LinuxProcessIdentity identity)
    {
        Span<byte> bytes = stackalloc byte[24];
        Guid.Parse(identity.BootId).TryWriteBytes(bytes);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[16..], identity.StartTicks);
        return LinuxTag | (BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(bytes)) & Payload);
    }

    public static ProcessIdentityState Observe(int pid, long expected)
    {
        if (pid <= 0 || !IsValid(expected)) return ProcessIdentityState.Unknown;
        try
        {
            Process found;
            try { found = Process.GetProcessById(pid); }
            catch (ArgumentException) { return ProcessIdentityState.Dead; }
            using var process = found;
            if (process.HasExited) return ProcessIdentityState.Dead;
            // UTC ticks in an old Linux record cannot distinguish drift from PID reuse.
            if (!OperatingSystem.IsLinux())
                return process.StartTime.ToUniversalTime().Ticks == expected ? ProcessIdentityState.Alive : ProcessIdentityState.Reused;
            if (!IsLinuxToken(expected) || LinuxProcessIdentity.TryRead(pid) is not { } actual)
                return ProcessIdentityState.Unknown;
            return Encode(actual) == expected ? ProcessIdentityState.Alive : ProcessIdentityState.Reused;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return ProcessIdentityState.Unknown;
        }
    }
}
