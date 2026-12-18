using Antiphon.GitInProcess;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// The adapter starts Git for Windows' real git.exe beside the cmd\git.exe launcher Windows would start for "git", and
// "git" on any doubt (GitExecutable). Pure resolution over a made-up file set: no process, no disk.
[Category("Unit")]
public sealed class CheckpointGitExecutableTests
{
    private const string Install = @"C:\Program Files\Git";
    private static readonly string Launcher = Install + @"\cmd\git.exe";
    private static readonly string Mingw = Install + @"\mingw64\bin\git.exe";
    private static readonly string[] Before = [@"C:\Program Files\dotnet", @"C:\work", @"C:\Windows\system32", @"C:\Windows\System", @"C:\Windows"];

    // The launcher layout and CreateProcess's search are Windows' (these rows use Windows paths). Off Windows the class
    // runs too (its impact row is not Windows-only): there the adapter must always start plain "git", checked instead.
    private static bool OffWindowsStartsPlainGit()
    {
        if (OperatingSystem.IsWindows()) return false;
        GitExecutable.Current().ShouldBe("git");
        return true;
    }

    private static string Resolve(string? path, IEnumerable<string> files, IReadOnlyList<string>? before = null)
    {
        var set = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        return GitExecutable.Resolve(path, before ?? Before, set.Contains);
    }

    [Test]
    public void launcher_first_on_path_resolves_to_the_git_beside_it()
    {
        if (OffWindowsStartsPlainGit()) return;
        Resolve(@"C:\Windows\system32;C:\tools;" + Install + @"\cmd", [Launcher, Mingw]).ShouldBe(Mingw);
        Resolve(Install + @"\cmd\", [Launcher, Mingw]).ShouldBe(Mingw, "a trailing separator names the same folder");
        var ucrt = Install + @"\ucrt64\bin\git.exe";
        Resolve(Install + @"\cmd", [Launcher, ucrt]).ShouldBe(ucrt);
        var arm = Install + @"\clangarm64\bin\git.exe";
        Resolve(Install + @"\cmd", [Launcher, arm]).ShouldBe(arm);
        Resolve(Install + @"\cmd;D:\Git\cmd", [Launcher, Mingw, @"D:\Git\cmd\git.exe", @"D:\Git\ucrt64\bin\git.exe"])
            .ShouldBe(Mingw, "the first installation wins");
    }

    [Test]
    public void any_doubt_keeps_git()
    {
        if (OffWindowsStartsPlainGit()) return;
        Resolve(null, [Launcher, Mingw]).ShouldBe("git", "no PATH");
        Resolve(Install + @"\cmd", [Mingw]).ShouldBe("git", "no launcher");
        Resolve(Install + @"\cmd", [Launcher]).ShouldBe("git", "no inner git.exe");
        Resolve(Install + @"\cmd", [Launcher, Mingw, Install + @"\ucrt64\bin\git.exe"]).ShouldBe("git", "two inner git.exe");
        Resolve(@"C:\other;" + Install + @"\cmd", [@"C:\other\git.exe", Launcher, Mingw]).ShouldBe("git", "the first git on PATH is not the launcher");
        Resolve(Install + @"\bin", [Install + @"\bin\git.exe", Mingw]).ShouldBe("git", "Git\\bin is another launcher, not cmd");
        Resolve(@"relative;" + Install + @"\cmd", [Launcher, Mingw]).ShouldBe("git", "a relative entry ahead is CreateProcess's to resolve");
        Resolve("\"" + Install + "\\cmd\"", [Launcher, Mingw]).ShouldBe("git", "a quoted entry");
        Resolve(" " + Install + @"\cmd", [Launcher, Mingw]).ShouldBe("git", "a padded entry");
    }

    [Test]
    public void a_git_exe_windows_finds_before_path_keeps_git()
    {
        if (OffWindowsStartsPlainGit()) return;
        foreach (var folder in Before)
            Resolve(Install + @"\cmd", [Launcher, Mingw, folder + @"\git.exe"]).ShouldBe("git", folder);
        Resolve(Install + @"\cmd", [Launcher, Mingw], [""]).ShouldBe("git", "an unknown folder before PATH");
    }

    [Test]
    public void empty_path_entries_are_skipped()
    {
        if (OffWindowsStartsPlainGit()) return;
        Resolve(";;" + Install + @"\cmd;", [Launcher, Mingw]).ShouldBe(Mingw);
    }

    [Test]
    public void this_host_resolves_to_git_or_an_existing_git_exe()
    {
        var program = GitExecutable.Current();
        if (!OperatingSystem.IsWindows()) program.ShouldBe("git");
        if (program == "git") return;
        Path.IsPathFullyQualified(program).ShouldBeTrue(program);
        Path.GetFileName(program).ShouldBe("git.exe");
        File.Exists(program).ShouldBeTrue(program);
    }
}
