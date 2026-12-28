using System.Runtime.InteropServices;
using Antiphon.SessionRunner;

namespace Antiphon.PtyHost.Protocol;

/// <summary>The host executable and kernel generation. Exe on the manifest names the child.</summary>
public sealed record PtyHostProcessIdentity(string Image, string BootId, long? LinuxStartTicks, string? PidNamespace)
{
    // Stay in the launch socket directory and within the same pathname budget as an Owned socket.
    public static string StopPipe(string pipeName, Guid instance) =>
        Path.Combine(Path.GetDirectoryName(pipeName)!, instance.ToString("N"));

    public static PtyHostProcessIdentity? TryRead(int pid, string? image)
    {
        if (image is null || !Path.IsPathFullyQualified(image)) return null;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var kernel = LinuxProcessIdentity.TryRead(pid);
                var ns = new FileInfo("/proc/self/ns/pid").LinkTarget;
                return kernel is { StartTicks: > 0 } && !string.IsNullOrEmpty(ns)
                    ? new(image, kernel.BootId, kernel.StartTicks, ns) : null;
            }
            if (OperatingSystem.IsWindows())
            {
                // SYSTEM_BOOT_ENVIRONMENT_INFORMATION starts with the kernel's BootIdentifier GUID.
                // The process generation on Windows is the manifest's exact UTC creation time.
                var info = new byte[32];
                if (NtQuerySystemInformation(90, info, info.Length, out _) == 0)
                {
                    var boot = new Guid(info.AsSpan(0, 16));
                    if (boot != Guid.Empty) return new(image, boot.ToString("D"), null, null);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException) { }
        return null;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, byte[] info, int length, out int returned);
}
