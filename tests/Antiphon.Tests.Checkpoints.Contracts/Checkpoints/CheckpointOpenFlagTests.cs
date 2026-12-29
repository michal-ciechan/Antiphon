using Antiphon.Tests.TestHelpers;
using System.Runtime.InteropServices;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// CARD-2804. arm64 Linux gives O_DIRECTORY and O_NOFOLLOW other values than x64. With the x64 values a directory
// could not be opened there, and a link was opened as the file behind it.
[Category("Unit")]
public sealed class CheckpointOpenFlagTests
{
    [NativeLinuxOnly("open(2) flags are POSIX; Windows opens the link itself", RunsOnMacOs = true)]
    [Test]
    public void A_link_is_not_read_as_the_file_behind_it()
    {
        using var folder = new Folder();
        var file = folder.File("file", "seven b");
        var link = Path.Combine(folder.Path, "link");
        File.CreateSymbolicLink(link, file);
        var io = new CheckpointNativeIo();

        // The requests of CheckpointFileReader and of SafeWrite.
        foreach (var flags in new[] { 0x80000 | 0x20000 | 0x800, 0x20000 })
        {
            using (var plain = io.OpenRead(file, new(flags, 0)))
                plain.Inspect().Size.ShouldBe(7ul);
            Should.Throw<IOException>(() => io.OpenRead(link, new(flags, 0)).Dispose());
        }
    }

    [NativeLinuxOnly("open(2) flags are POSIX; Windows opens the link itself", RunsOnMacOs = true)]
    [Test]
    public void The_anchored_operations_work_in_a_directory_and_refuse_a_link_to_it()
    {
        using var folder = new Folder();
        var directory = Directory.CreateDirectory(Path.Combine(folder.Path, "directory")).FullName;
        var kept = folder.File("directory/kept", "seven b");
        folder.File("directory/deleted", "");
        var linked = Path.Combine(folder.Path, "linked");
        Directory.CreateSymbolicLink(linked, directory);
        File.CreateSymbolicLink(Path.Combine(directory, "link"), kept);
        var io = new CheckpointNativeIo();

        Should.Throw<IOException>(() => io.ListAnchored(linked));
        Should.Throw<IOException>(() => io.TruncateAnchored(linked, "kept", 0));
        Should.Throw<IOException>(() => io.TruncateAnchored(directory, "link", 0));
        Should.Throw<IOException>(() => io.UnlinkAnchored(linked, "kept", directoryEntry: false));
        File.ReadAllText(kept).ShouldBe("seven b");

        io.ListAnchored(directory).Select(child => child.Name + " " + child.Kind).Order(StringComparer.Ordinal)
            .ShouldBe(["deleted file", "kept file", "link symlink"]);
        io.UnlinkAnchored(directory, "deleted", directoryEntry: false);
        io.TruncateAnchored(directory, "kept", 0);
        File.Exists(Path.Combine(directory, "deleted")).ShouldBeFalse();
        new FileInfo(kept).Length.ShouldBe(0);
    }

    [Test]
    public void The_flags_are_those_of_the_architecture()
    {
        const int directory = 0x10000 | 0x20000 | 0x80000, file = 1 | 0x20000 | 0x800 | 0x80000;
        X64OpenFlags.For(Architecture.X64, directory).ShouldBe(directory);
        X64OpenFlags.For(Architecture.X64, file).ShouldBe(file);
        X64OpenFlags.For(Architecture.Arm64, directory).ShouldBe(0x4000 | 0x8000 | 0x80000);
        X64OpenFlags.For(Architecture.Arm64, file).ShouldBe(1 | 0x8000 | 0x800 | 0x80000);
        Should.Throw<IOException>(() => X64OpenFlags.For(Architecture.LoongArch64, file));
    }

    private sealed class Folder : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("c2804-").FullName;

        internal string File(string name, string text)
        {
            var path = System.IO.Path.Combine(Path, name);
            System.IO.File.WriteAllText(path, text);
            return path;
        }

        public void Dispose() => ReadOnlyDirectory.Delete(Path);
    }
}
