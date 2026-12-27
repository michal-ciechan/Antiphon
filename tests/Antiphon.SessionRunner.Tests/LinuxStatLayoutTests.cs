using System.Diagnostics;
using System.Globalization;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

// The guarded removal reads struct stat by offset and passes open(2) flags by number. Both differ between x64 and
// arm64, so the values are compared with what this machine's own stat command says.
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LinuxStatLayoutTests
{
    [NativeLinuxOnly("struct stat and the open flags are read natively on Linux only")]
    [Test]
    public async Task The_facts_of_an_entry_are_those_of_the_stat_command()
    {
        using var folder = new Folder();
        var file = Path.Combine(folder.Path, "file");
        await File.WriteAllTextAsync(file, "seven b");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        await RunAsync("ln", file, Path.Combine(folder.Path, "second-name"));
        Directory.CreateDirectory(Path.Combine(folder.Path, "directory"));
        File.CreateSymbolicLink(Path.Combine(folder.Path, "link"), "/proc");

        using var held = File.OpenHandle("/dev/null");
        // A device has a number right behind its owner, so a shifted owner shows even where user and group are 0.
        foreach (var (name, kind, links) in new[]
            { ("file", 0x8000, 2), ("directory", 0x4000, 0), ("link", 0xa000, 1), ("/dev/null", 0x2000, 1) })
        {
            var path = Path.Combine(folder.Path, name);
            var said = (await RunAsync("stat", "-c", "%i %f %h %u %g %Y", path)).Split(' ');
            var read = RunnerWorkspaceNoFollowDelete.LinuxMetadata(held.DangerousGetHandle().ToInt32(), path);

            read.Kind.ShouldBe(kind, name);
            read.Identity.ShouldEndWith(":" + long.Parse(said[0], CultureInfo.InvariantCulture).ToString("x"), Case.Sensitive, name);
            read.Links.ShouldBe(long.Parse(said[2], CultureInfo.InvariantCulture), name);
            if (links != 0) read.Links.ShouldBe(links, name);
            read.Attributes.ShouldBe($"{said[1]}:{int.Parse(said[3]):x}:{int.Parse(said[4]):x}", name);
            new DateTimeOffset(read.ModifiedUtc!.Value).ToUnixTimeSeconds().ShouldBe(long.Parse(said[5]), name);
        }
    }

    [NativeLinuxOnly("struct stat and the open flags are read natively on Linux only")]
    [Test]
    public void The_mount_of_a_link_is_not_the_mount_of_its_target()
    {
        using var folder = new Folder();
        File.CreateSymbolicLink(Path.Combine(folder.Path, "link"), "/proc");
        File.WriteAllText(Path.Combine(folder.Path, "file"), "");
        const int currentDirectory = -100;

        var own = TempSweepNative.DescriptorMountId(currentDirectory, Path.Combine(folder.Path, "file")).ShouldNotBeNull();
        TempSweepNative.DescriptorMountId(currentDirectory, "/proc").ShouldNotBe(own);
        TempSweepNative.DescriptorMountId(currentDirectory, Path.Combine(folder.Path, "link")).ShouldBe(own);
    }

    [NativeLinuxOnly("struct stat and the open flags are read natively on Linux only")]
    [Test]
    public void A_link_in_the_path_is_refused()
    {
        using var folder = new Folder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "real", "inner"));
        File.CreateSymbolicLink(Path.Combine(folder.Path, "link"), Path.Combine(folder.Path, "real"));

        RunnerWorkspaceNoFollowDelete.Identity(Path.Combine(folder.Path, "real", "inner")).ShouldNotBeEmpty();
        Should.Throw<IOException>(() => RunnerWorkspaceNoFollowDelete.Identity(Path.Combine(folder.Path, "link", "inner")));
    }

    [NativeLinuxOnly("struct stat and the open flags are read natively on Linux only")]
    [Test]
    public async Task A_recorded_removal_is_read_back_and_reported_once(CancellationToken ct)
    {
        using var folder = new Folder();
        var entry = Path.Combine(folder.Path, "entry");
        await File.WriteAllTextAsync(entry, "x", ct);
        var root = Path.Combine(folder.Path, "dispositions");
        var reported = new List<TempSweepDisposition>();
        var journal = new RunnerTempSweepDispositionJournal(root, (record, _) => { reported.Add(record); return Task.CompletedTask; });
        var request = new PhoneHomeTempSweepRequest(TempSweepModes.Execute, Guid.NewGuid(), 1, 1, 1,
            Execution: new(Guid.NewGuid(), new Dictionary<Guid, Guid>()));

        await journal.RemoveAsync(request, entry, "family", RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(entry), 1,
            () => { File.Delete(entry); return Task.CompletedTask; }, ct);
        await journal.ReconcileAsync(ct);
        await journal.ReconcileAsync(ct);

        var record = reported.ShouldHaveSingleItem();
        record.Path.ShouldBe(entry);
        record.Outcome.ShouldBe(TempSweepCodes.Removed);
        Directory.EnumerateFileSystemEntries(root).ShouldBeEmpty();
    }

    private static async Task<string> RunAsync(string command, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(command, arguments) { RedirectStandardOutput = true })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.ShouldBe(0, command);
        return output.Trim();
    }

    private sealed class Folder : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("stat-layout-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
