using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Antiphon.SessionRunner.Contracts;

public enum ProcessIdentityState { Alive, Dead, Reused, Unknown }

/// <summary>Opaque process generation for the repository's existing Int64 journals and landing rows.</summary>
public static class ProcessStartIdentity
{
    // The high nibble distinguishes this format from positive UTC ticks. Old recovery
    // commands reject negative values. A fingerprint collision can only retain a fence.
    private const long LinuxTag = long.MinValue;
    private const long Payload = 0x0fff_ffff_ffff_ffff;

    public static bool IsValid(long value) => value > 0 || (OperatingSystem.IsLinux() && IsLinuxToken(value));

    private static bool IsLinuxToken(long value) => (value & ~Payload) == LinuxTag;

    public static long Capture(Process process)
    {
        if (!OperatingSystem.IsLinux()) return process.StartTime.ToUniversalTime().Ticks;
        var identity = LinuxProcessIdentity.TryRead(process.Id)
            ?? throw new InvalidOperationException("process_identity_unavailable");
        return Encode(identity);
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
            if (OperatingSystem.IsLinux() && !IsLinuxToken(expected)) return ProcessIdentityState.Unknown;
            return Capture(process) == expected ? ProcessIdentityState.Alive : ProcessIdentityState.Reused;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return ProcessIdentityState.Unknown;
        }
    }
}
