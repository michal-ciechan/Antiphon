using System.Diagnostics;
using System.Globalization;
using Antiphon.Scripts;
using Antiphon.TestPhase;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

// CARD-2812. FileIdentity and the disk census read struct stat with its x64 layout. On arm64 Linux the mode, the
// owner and the link count are elsewhere, so a plain file was no file.
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class FileStatTests
{
    private static readonly DateTime Written = new DateTime(2026, 11, 5, 6, 7, 8, DateTimeKind.Utc).AddTicks(1234567);

    [NativeLinuxOnly("lstat and fstat are POSIX", RunsOnMacOs = true)]
    [Test]
    public void The_fields_are_those_of_the_stat_command()
    {
        using var scratch = new Scratch();
        foreach (var path in scratch.Paths)
        {
            FileIdentity.LStat(path, out var stat).ShouldBe(0);
            Text(stat).ShouldBe(StatCommand(path), path);
        }

        var fd = FileIdentity.Open(scratch.File, 0x80000 | 0x20000 | 0x800);
        try
        {
            FileIdentity.FStat(fd, out var stat).ShouldBe(0);
            Text(stat).ShouldBe(StatCommand(scratch.File));
        }
        finally { FileIdentity.Close(fd); }

        FileIdentity.LStat(scratch.File + "-missing", out _).ShouldNotBe(0);
        System.Runtime.InteropServices.Marshal.GetLastPInvokeError().ShouldBe(2);
    }

    [NativeLinuxOnly("the census reads /proc/self/mountinfo")]
    [Test]
    public void The_census_lists_an_old_clone_of_the_real_disk()
    {
        using var scratch = new Scratch();
        var uid = int.Parse(StatCommand(scratch.File).Split(' ')[4], CultureInfo.InvariantCulture);
        var io = new DiskCensusCommand.LinuxDiskCensusIo();
        scratch.Paths.Select(path => io.Stat(path).Kind).ShouldBe([DiskCensusKind.File, DiskCensusKind.Directory, DiskCensusKind.Symlink]);
        io.Stat(scratch.File + "-missing").Kind.ShouldBe(DiskCensusKind.Absent);

        // The one file of the clone is 7 bytes and as old as Written.
        string[] Census(double hours, int owner, out string report)
        {
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Written.AddHours(hours)));
            var stdout = new StringWriter();
            var text = new StringWriter();
            DiskCensusCommand.Execute(io, clock, _ => new() { PathExisted = true, ExitCode = 0, Stdout = "" }, owner,
                DiskCensusLimits.Production, scratch.Work, scratch.Temp, [scratch.Clone], stdout, text).ShouldBe(0, text.ToString());
            report = text.ToString();
            return stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        Census(49, uid, out var old).ShouldBe([scratch.Clone]);
        old.ShouldContain($"population={scratch.Temp} bytes=7 ");
        Census(47, uid, out var young).ShouldBeEmpty();
        young.ShouldContain("refused:too_young " + scratch.Clone);
        Census(49, uid + 1, out var other).ShouldBeEmpty();
        other.ShouldContain("refused:wrong_uid " + scratch.Clone);
    }

    private static string Text(LinuxStat stat) => string.Create(CultureInfo.InvariantCulture,
        $"{stat.Dev} {stat.Ino} {stat.Nlink} {stat.Mode:x} {stat.Uid} {stat.Size} {stat.MtimeSeconds}.{stat.MtimeNanoseconds:000000000}");

    private static string StatCommand(string path)
    {
        var start = new ProcessStartInfo("stat") { RedirectStandardOutput = true };
        foreach (var argument in OperatingSystem.IsMacOS() ? new[] { "-f", "%d %i %l %Xp %u %z %Fm", path } : ["-c", "%d %i %h %f %u %s %.9Y", path])
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        process.ExitCode.ShouldBe(0);
        return text;
    }

    private sealed class Scratch : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("antiphon-stat-").FullName;

        public Scratch()
        {
            Directory.CreateDirectory(Work);
            Directory.CreateDirectory(Clone);
            System.IO.File.WriteAllText(File, "seven b");
            System.IO.File.SetLastWriteTimeUtc(File, Written);
            System.IO.File.CreateSymbolicLink(Link, File);
        }

        public string Work => Path.Combine(_root, "work");
        public string Temp => Path.Combine(_root, "tmp");
        public string Clone => Path.Combine(Temp, "antiphon-0123abcd-master");
        public string File => Path.Combine(Clone, "payload");
        public string[] Paths => [File, Clone, Link];
        private string Link => Path.Combine(_root, "link");

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
