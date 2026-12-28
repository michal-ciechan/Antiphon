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
    /// the host has no such mount or gives no right to it; tests/expected-platform-skips.json names each test and the reason.</summary>
    public static TestMount AttachOrSkip(string scratch, string kind, string target, string kept = "kept.txt")
    {
        var mount = new TestMount(scratch, kind, target, kept);
        if (!mount.Attach()) Skip.Test("CARD-2838: this host cannot make this mount");
        return mount;
    }

    private bool Attach()
    {
        var source = Directory.CreateDirectory(Path.Combine(scratch, "source-" + Guid.NewGuid().ToString("N"))).FullName;
        var file = Path.Combine(source, kept);
        File.WriteAllText(file, "same");
        Directory.CreateDirectory(kind == "file" ? Path.GetDirectoryName(target)! : target);
        if (kind == "file") File.WriteAllText(target, "");
        if (OperatingSystem.IsMacOS())
            _attached = kind == "volume"
                && Run("hdiutil", "create", "-quiet", "-size", "2m", "-fs", "HFS+", "-volname", "c2838", source + ".dmg")
                && Run("hdiutil", "attach", "-quiet", "-nobrowse", "-mountpoint", target, source + ".dmg");
        else if (OperatingSystem.IsLinux())
            _attached = kind == "volume" ? Run("mount", "-t", "tmpfs", "c2838", target)
                : Run("mount", "--bind", kind == "file" ? file : source, target);
        if (_attached && kind == "volume") File.WriteAllText(Kept, "same");
        return _attached;
    }

    public void Detach()
    {
        for (var attempt = 0; _attached && attempt < 10; attempt++)
        {
            // The system looks into a new volume for a moment.
            if (attempt > 0) Thread.Sleep(500);
            _attached = !(OperatingSystem.IsMacOS() ? Run("hdiutil", "detach", "-quiet", target) : Run("umount", target));
        }
        if (_attached) throw new IOException("still mounted: " + target);
    }

    public void Dispose() => Detach();

    private static bool Run(string command, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(command, arguments)
            { RedirectStandardOutput = true, RedirectStandardError = true })!;
        if (process.WaitForExit(TimeSpan.FromSeconds(30))) return process.ExitCode == 0;
        process.Kill();
        return false;
    }
}
