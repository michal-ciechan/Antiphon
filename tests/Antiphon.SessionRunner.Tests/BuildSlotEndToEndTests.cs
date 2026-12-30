using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-0589 V-9 (S2+S3): the cross-process proof. Two real <c>scripts/build-slot.ps1</c> wrappers
/// share one broker (<see cref="BuildSlotTestHost"/>, budget 1, pointed at by
/// <c>ANTIPHON_BUILD_SLOTS_URL</c>): the second prints <c>BUILD SLOT waiting</c> and runs only after
/// the first released, and a wrapper killed mid-hold has its lease reaped by pid death so the waiter
/// is granted. Nothing here reaches a production runner. Since unit 34 of the 2026-11-22 plan the
/// wrapper is a thin launcher of the build-slot command (it names its own process as the holder), so
/// the class first lets the launcher build that command once, outside the timed cases.
/// </summary>
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class BuildSlotEndToEndTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(90);

    // The launcher builds antiphon-scripts on first use (a no-op once built). With no command the CLI answers its usage
    // error (exit 2) and nothing else runs; 9 would mean the CLI could not be built or started.
    [Before(Class)]
    public static async Task BuildTheLauncherCliOnce()
    {
        var info = new ProcessStartInfo("pwsh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = RepoRoot };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-File", Path.Combine(RepoRoot, "scripts", "build-slot.ps1"), "-Label", "warm" })
            info.ArgumentList.Add(arg);
        info.Environment["ANTIPHON_BUILD_SLOTS_URL"] = "http://127.0.0.1:1/build-slots";
        using var process = Process.Start(info) ?? throw new InvalidOperationException("pwsh did not start");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        await process.WaitForExitAsync(timeout.Token);
        process.ExitCode.ShouldBe(2, await stdout + await stderr);
    }

    [Test]
    public async Task V5_Real_wrapper_identity_survives_ttl_and_is_reaped_at_absolute_bound()
    {
        var time = new FakeTimeProvider();
        var received = new TaskCompletionSource<BuildSlotRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await BuildSlotTestHost.StartAsync(new()
        {
            ["SessionRunner:BuildSlots:MaxConcurrent"] = "1",
            ["SessionRunner:BuildSlots:MinAvailableMemoryMb"] = "0",
        }, time: time, observeRequest: request => { received.TrySetResult(request); });
        host.Liveness.ShouldBeOfType<SystemProcessLivenessProbe>();
        using var dir = new TempDir();
        var marks = Path.Combine(dir.Path, "marks.txt");
        await using var wrapper = Wrapper.Start(host, dir, "max-hold-real", marks, holdSeconds: 120);
        await WaitForMarkAsync(marks, "max-hold-real start", wrapper);
        var lease = host.Broker.List().Leases.Single();
        lease.Pid.ShouldBe(wrapper.Pid);
        lease.HolderAlive.ShouldBeTrue();
        host.Liveness.TryGetStartTimeUtc(wrapper.Pid).ShouldBe(wrapper.ProcessStartUtc);

        var transported = await received.Task.WaitAsync(Deadline);
        transported.Pid.ShouldBe(wrapper.Pid);
        transported.Label.ShouldBe("max-hold-real");
        transported.ProcessStartUtc.ShouldNotBeNull();
        (transported.ProcessStartUtc.Value - wrapper.ProcessStartUtc).Duration()
            .ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(1));

        // Replay the actual JSON identity, not another process's boot-time conversion. On Linux
        // independent runtimes can report slightly different UTC values for the same process.
        using var response = await host.Http.PostAsJsonAsync("build-slots",
            transported with { Label = "identity-check" });
        response.EnsureSuccessStatusCode();
        var repeated = await response.Content.ReadFromJsonAsync<BuildSlotGrant>();
        repeated!.LeaseId.ShouldBe(lease.LeaseId);

        time.Advance(TimeSpan.FromHours(48) - TimeSpan.FromTicks(1));
        host.Broker.Sweep().ShouldBe(0);
        host.Broker.List().Leases.Single().LeaseId.ShouldBe(lease.LeaseId);
        wrapper.HasExited.ShouldBeFalse();
        time.Advance(TimeSpan.FromTicks(1));
        host.Broker.Sweep(); // The hosted sweeper may already have consumed the fake timer.
        host.Broker.List().Leases.ShouldBeEmpty();
        wrapper.HasExited.ShouldBeFalse("expiry releases the slot without killing the real holder");
        wrapper.Kill();
    }

    [Test]
    public async Task Two_wrappers_on_a_budget_of_one_run_one_after_the_other()
    {
        await using var host = await StartHostAsync();
        using var dir = new TempDir();
        var marks = Path.Combine(dir.Path, "marks.txt");

        await using var a = Wrapper.Start(host, dir, "a", marks, holdSeconds: 5);
        await WaitUntilAsync(() => host.Broker.List().Leases.Any(l => l.Label == "a"), "a holds the only slot", a);
        await using var b = Wrapper.Start(host, dir, "build:private-project", marks, holdSeconds: 1);

        (await a.ExitAsync()).ShouldBe(0, a.Output);
        (await b.ExitAsync()).ShouldBe(0, b.Output);

        a.Output.ShouldContain("BUILD SLOT granted");
        a.Output.ShouldContain("BUILD SLOT released");
        b.Output.ShouldNotContain("private-project");
        b.Output.ShouldContain("BUILD SLOT waiting label=build position=1 occupied=1/1");
        b.Output.ShouldContain("BUILD SLOT granted");
        var text = await LiveFixtureText.ReadAsync(marks);
        var m = Marks(text);
        m.Keys.ShouldBe(["a start", "a end", "build:private-project start", "build:private-project end"], ignoreOrder: true);
        m["a end"].ShouldBeLessThanOrEqualTo(m["build:private-project start"], "the two holds must not overlap:\n" + text);
        host.Broker.List().Occupied.ShouldBe(0);
    }

    [Test]
    public async Task Invalid_holder_is_refused_once_without_running_the_command()
    {
        await using var host = await BuildSlotTestHost.StartAsync(new()
        {
            ["SessionRunner:BuildSlotsOnly"] = "true",
            ["SessionRunner:BuildSlots:HistoryEnabled"] = "true",
        });
        using var dir = new TempDir();
        var marks = Path.Combine(dir.Path, "marks.txt");
        await using var wrapper = Wrapper.Start(host, dir, "invalid-private", marks, 0, invalidHolder: true);
        var exit = await wrapper.ExitAsync();
        var history = await host.Http.GetFromJsonAsync<BuildSlotHistoryPage>("build-slots/history");
        history!.Events.Select(e => e.Kind).ShouldBe(["invalid"]);
        exit.ShouldBe(2, wrapper.Output);
        wrapper.Output.ShouldContain("HTTP 400");
        wrapper.Output.ShouldNotContain("invalid-private");
        wrapper.Output.ShouldNotContain("BUILD SLOT unleased");
        File.Exists(marks).ShouldBeFalse("an invalid request cannot start the child");
    }

    [Test]
    public async Task A_wrapper_killed_mid_hold_is_reaped_and_the_waiter_is_granted()
    {
        await using var host = await StartHostAsync();
        using var dir = new TempDir();
        var marks = Path.Combine(dir.Path, "marks.txt");

        await using var a = Wrapper.Start(host, dir, "a", marks, holdSeconds: 120);
        await WaitForMarkAsync(marks, "a start", a);
        await using var b = Wrapper.Start(host, dir, "b", marks, holdSeconds: 1);
        await WaitUntilAsync(() => host.Broker.List().Waiters.Any(w => w.Label == "b"), "b is queued behind a", b);

        a.Kill();

        (await b.ExitAsync()).ShouldBe(0, b.Output);
        b.Output.ShouldContain("BUILD SLOT waiting");
        b.Output.ShouldContain("BUILD SLOT granted");
        var m = Marks(await LiveFixtureText.ReadAsync(marks));
        m.ShouldContainKey("b end");
        m.ShouldNotContainKey("a end");
        host.Broker.List().Leases.ShouldNotContain(l => l.Label == "a");
    }

    private static Task<BuildSlotTestHost> StartHostAsync() => BuildSlotTestHost.StartAsync(new()
    {
        ["SessionRunner:BuildSlots:MaxConcurrent"] = "1",
        ["SessionRunner:BuildSlots:MaxCpuCount"] = "2",
        ["SessionRunner:BuildSlots:MinAvailableMemoryMb"] = "0",
        ["SessionRunner:BuildSlots:RetryAfterMs"] = "250",
        ["SessionRunner:BuildSlots:SweepIntervalMs"] = "1000",
    });

    private static Dictionary<string, long> Marks(string text)
    {
        var marks = new Dictionary<string, long>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split(' ');
            marks.Add(parts[0] + " " + parts[1], long.Parse(parts[2]));
        }
        return marks;
    }

    private static async Task WaitForMarkAsync(string path, string mark, Wrapper owner)
    {
        try
        {
            await LiveFixtureText.WaitForTextAsync(path,
                text => text.EndsWith('\n') && text.Contains(mark + " ", StringComparison.Ordinal),
                Deadline, TimeSpan.FromMilliseconds(100));
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException($"Timed out waiting for '{mark}' in {path}\n{owner.Output}", error);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, Wrapper owner)
    {
        var until = DateTime.UtcNow + Deadline;
        while (!condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"timed out waiting until {what}\n{owner.Output}");
            await Task.Delay(100);
        }
    }

    private sealed class Wrapper : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _output = new();

        private Wrapper(Process process) => _process = process;

        public string Output { get { lock (_output) return _output.ToString(); } }
        public int Pid => _process.Id;
        public DateTime ProcessStartUtc => _process.StartTime.ToUniversalTime();
        public bool HasExited => _process.HasExited;

        public static Wrapper Start(BuildSlotTestHost host, TempDir dir, string label, string marks, int holdSeconds, bool invalidHolder = false)
        {
            var hold = Path.Combine(dir.Path, "hold.ps1");
            if (!File.Exists(hold))
                File.WriteAllText(hold, """
                    param([string]$Name, [string]$File, [int]$Seconds)
                    Add-Content -LiteralPath $File -Value ('{0} start {1}' -f $Name, [DateTime]::UtcNow.Ticks)
                    Start-Sleep -Seconds $Seconds
                    Add-Content -LiteralPath $File -Value ('{0} end {1}' -f $Name, [DateTime]::UtcNow.Ticks)
                    """);
            var info = new ProcessStartInfo("pwsh")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = RepoRoot,
            };
            // build-slot.ps1 always supplies its own live PID. Use the CLI entry to name a missing holder.
            if (invalidHolder)
            {
                info.FileName = OperatingSystem.IsWindows() ? "cmd.exe" : Path.Combine(RepoRoot, "scripts", "antiphon");
                if (OperatingSystem.IsWindows())
                    foreach (var arg in new[] { "/d", "/c", @"scripts\antiphon.cmd" })
                        info.ArgumentList.Add(arg);
                foreach (var arg in new[] { "build-slot", "--label", label, "--holder-pid", "2100000000" })
                    info.ArgumentList.Add(arg);
            }
            else
            {
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-File", Path.Combine(RepoRoot, "scripts", "build-slot.ps1"),
                             "-Label", label, "-SlotWaitMinutes", "2" })
                    info.ArgumentList.Add(arg);
            }
            foreach (var arg in new[] { "--", hold, "-Seconds", holdSeconds.ToString(), "-File", marks, "-Name", label })
                info.ArgumentList.Add(arg);
            info.Environment["ANTIPHON_BUILD_SLOTS_URL"] = host.SlotsUrl;
            foreach (var seam in new[] { "C589_SLOT_SHIM", "C589_SLOT_SCRIPT", "C589_SLOT_WAIT_SECONDS", "C589_SLOT_RETRY_MS", "C589_SLOT_GRACE_SECONDS", "C589_COMMAND_SHIM" })
                info.Environment.Remove(seam);

            if (invalidHolder)
                info.Environment["C589_SLOT_GRACE_SECONDS"] = "0.2";

            var process = new Process { StartInfo = info };
            var wrapper = new Wrapper(process);
            process.OutputDataReceived += (_, e) => wrapper.Append(e.Data);
            process.ErrorDataReceived += (_, e) => wrapper.Append(e.Data);
            process.Start().ShouldBeTrue();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return wrapper;
        }

        private void Append(string? line)
        {
            if (line is null) return;
            lock (_output) _output.AppendLine(line);
        }

        public async Task<int> ExitAsync()
        {
            using var timeout = new CancellationTokenSource(Deadline);
            try
            {
                await _process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("wrapper did not exit\n" + Output);
            }
            _process.WaitForExit(); // drain the async output readers
            return _process.ExitCode;
        }

        public void Kill()
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit(15_000).ShouldBeTrue("killed wrapper did not exit");
        }

        public ValueTask DisposeAsync()
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            _process.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "c589-e2e-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
