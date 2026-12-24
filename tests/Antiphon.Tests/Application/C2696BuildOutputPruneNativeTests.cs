using System.Diagnostics;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2696, Windows only: a process that holds a build-output folder keeps the whole folder, and a junction is never
/// followed. Every child is killed in finally.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)]
public sealed class C2696BuildOutputPruneNativeTests
{
    /// <summary>N-1.</summary>
    [Test]
    [Arguments("open_handle")]
    [Arguments("cwd")]
    public async Task C2696_held_folder_is_skipped_intact(string holder)
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("Windows sharing semantics: a Linux rename succeeds under an open handle");
        await using var w = await BuildOutputPruneWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 30);
        string[] kept = ["obj/a.dll", "obj/deep/held.dll", "obj/z.dll"];
        w.Seed(a, kept);
        w.Seed(a, "bin/a.dll");
        var deep = Path.Combine(a.Path, "obj", "deep");
        var script = holder == "cwd" ? "'ready'; Start-Sleep -Seconds 120"
            : $"$f=[IO.File]::Open('{Path.Combine(deep, "held.dll")}','Open','Read','Read'); 'ready'; Start-Sleep -Seconds 120";
        using var child = StartHolder(script, holder == "cwd" ? deep : w.Fixture.Root);
        try
        {
            await w.TickAsync();

            await w.AssertPrunedAsync(a, "bin");
            foreach (var path in kept)
                w.Has(a, path).ShouldBeTrue(path + " is kept");
            (await w.PruneCursorAsync(a)).ShouldBe("held|folder_held");
        }
        finally
        {
            Kill(child);
        }

        w.Clock.Advance(TimeSpan.FromMinutes(61));
        await w.TickAsync();
        await w.AssertPrunedAsync(a, "obj");
        (await w.PruneCursorAsync(a)).ShouldBe("settled|pruned");
    }

    /// <summary>N-2. The eligible obj/ also holds a path past MAX_PATH, which the delete must be able to open.</summary>
    [Test]
    public async Task C2696_junction_inside_folder_is_never_followed()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("Windows junctions and MAX_PATH");
        await using var w = await BuildOutputPruneWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 30);
        var file = "obj";
        while (Path.Combine(a.Path, file).Length < 300) file = Path.Combine(file, "segment-" + new string('d', 24));
        w.Seed(a, Path.Combine(file, "build.dll"));
        w.Seed(a, "node_modules/p/index.js");
        var outside = Directory.CreateDirectory(Path.Combine(w.Fixture.Root, "outside")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "sentinel.txt"), "outside\n");
        var junction = Path.Combine(a.Path, "node_modules", "linked");
        DirectoryLink.TryCreate(junction, outside).ShouldNotBeNull("the junction is made");
        w.Age(a, "node_modules");
        try
        {
            await w.TickAsync();

            await w.AssertPrunedAsync(a, "obj");
            w.Has(a, "node_modules/p/index.js").ShouldBeTrue();
            Directory.Exists(junction).ShouldBeTrue("the junction itself is kept");
            File.Exists(Path.Combine(outside, "sentinel.txt")).ShouldBeTrue("the target is intact");
            (await w.PruneCursorAsync(a)).ShouldBe("settled|folder_link");
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction);
        }
    }

    private static Process StartHolder(string script, string cwd)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, WorkingDirectory = cwd,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) start.ArgumentList.Add(arg);
        var child = Process.Start(start) ?? throw new InvalidOperationException("holder did not start");
        var ready = child.StandardOutput.ReadLineAsync();
        if (ready.Wait(TimeSpan.FromSeconds(20)) && ready.Result == "ready") return child;
        Kill(child);
        throw new TimeoutException("holder did not report ready");
    }

    private static void Kill(Process child)
    {
        try { if (!child.HasExited) child.Kill(entireProcessTree: true); child.WaitForExit(10_000); }
        catch (InvalidOperationException) { }
    }
}
