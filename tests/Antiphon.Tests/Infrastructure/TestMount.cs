using System.Diagnostics;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// A real mount at <paramref name="target"/>, below the test's own folder <paramref name="scratch"/>: a small disk image on
/// macOS, tmpfs or a bind mount on Linux.
/// </summary>
internal sealed class TestMount(string scratch, string kind, string target, string kept) : IDisposable
{
    private bool _attached;

    public string Target => target;
    public string Kept => kind == "file" ? target : Path.Combine(target, kept);

    /// <summary><c>volume</c>, or on Linux <c>folder</c> or <c>file</c>: another one of the same file system. Skips where
    /// the host has no such mount or gives no right to it; tests/expected-platform-skips.json names each test and the reason.
    /// A mount that the host should make and does not is a failure.</summary>
    public static TestMount AttachOrSkip(string scratch, string kind, string target, string kept = "kept.txt")
    {
        var mount = new TestMount(scratch, kind, target, kept);
        if (!CanMount(kind)) Skip.Test("CARD-2838: this host cannot make this mount");
        mount.Attach();
        return mount;
    }

    // Root in a container has no right to mount unless it is given CAP_SYS_ADMIN (bit 21).
    private static bool CanMount(string kind) => OperatingSystem.IsMacOS() ? kind == "volume"
        : OperatingSystem.IsLinux() && (Convert.ToUInt64(File.ReadLines("/proc/self/status")
            .First(line => line.StartsWith("CapEff:", StringComparison.Ordinal))[7..].Trim(), 16) >> 21 & 1) == 1;

    private void Attach()
    {
        var source = Directory.CreateDirectory(Path.Combine(scratch, "source-" + Guid.NewGuid().ToString("N"))).FullName;
        var file = Path.Combine(source, kept);
        File.WriteAllText(file, "same");
        Directory.CreateDirectory(kind == "file" ? Path.GetDirectoryName(target)! : target);
        if (kind == "file") File.WriteAllText(target, "");
        if (OperatingSystem.IsMacOS())
        {
            // "hdiutil create" mounts the new image by itself, and that now and then never ends.
            var image = source + ".img";
            using (var bytes = File.Create(image)) bytes.SetLength(4 << 20);
            Require("/sbin/newfs_apfs", "-v", "c2838", image);
            Require("hdiutil", "attach", "-nobrowse", "-imagekey", "diskimage-class=CRawDiskImage", "-mountpoint", target, image);
        }
        else if (kind == "volume") Require("mount", "-t", "tmpfs", "c2838", target);
        else Require("mount", "--bind", kind == "file" ? file : source, target);
        _attached = true;
        if (kind == "volume") File.WriteAllText(Kept, "same");
    }

    public void Detach()
    {
        for (var attempt = 0; _attached && attempt < 10; attempt++)
        {
            // The system looks into a new volume for a moment.
            if (attempt > 0) Thread.Sleep(500);
            _attached = (OperatingSystem.IsMacOS() ? Run("hdiutil", "detach", target) : Run("umount", target)) is not null;
        }
        if (_attached) throw new IOException("still mounted: " + target);
    }

    public void Dispose() => Detach();

    private static void Require(string command, params string[] arguments)
    {
        if (Run(command, arguments) is { } error)
            throw new InvalidOperationException($"{command} {string.Join(' ', arguments)}: {error}");
    }

    /// <summary>Null when the command succeeded, else what it said.</summary>
    private static string? Run(string command, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(command, arguments)
            { RedirectStandardOutput = true, RedirectStandardError = true })!;
        if (process.WaitForExit(TimeSpan.FromSeconds(30)))
            return process.ExitCode == 0 ? null : $"exit {process.ExitCode}: {process.StandardError.ReadToEnd().Trim()}";
        process.Kill();
        return "no end within 30 s";
    }
}
