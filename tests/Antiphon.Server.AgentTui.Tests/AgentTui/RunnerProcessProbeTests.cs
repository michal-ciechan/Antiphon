using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.Tui;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.AgentTui;

[NotInParallel("RunnerProcessProbe")]
[ParallelLimiter<ProcessSpawnLimit>]
[Category("Integration")]
[Category("Slow")]
public sealed class RunnerProcessProbeTests
{
    [Test]
    public async Task Probe_excludes_undeclared_host_environment_and_keeps_declared_values()
    {
        const string hostCanaryName = "ANTIPHON_PROBE_HOST_CANARY";
        var previous = Environment.GetEnvironmentVariable(hostCanaryName);
        var scratch = CreateScratch();
        try
        {
            Environment.SetEnvironmentVariable(hostCanaryName, "synthetic-host-only-value");
            var script = WriteHelper(scratch);
            var result = await CreateProbe().RunAsync(
                Request(script, ["environment", hostCanaryName, "PROBE_ORDINARY"]),
                CancellationToken.None);

            result.ExitCode.ShouldBe(0);
            result.StandardOutput.ReplaceLineEndings("\n").TrimEnd('\n')
                .ShouldBe("host=False\ndeclared=True");
        }
        finally
        {
            Environment.SetEnvironmentVariable(hostCanaryName, previous);
            DeleteScratchBestEffort(scratch);
        }
    }

    /// <summary>
    /// CARD-1414: a developer Windows host inherits a user PATH past the 4000-character value
    /// ceiling (4645 on the qualification desktop), which refused every probe on that host with
    /// "The bounded child environment is unavailable." The inherited PATH is bounded on an entry
    /// boundary instead: empty, duplicate and missing entries go first, then the list is cut to
    /// the ceiling at a whole entry in the original order, and the probe still runs. The long
    /// PATH reaches the probe through its inherited-environment seam, so the test never changes
    /// the PATH every other test in this process reads.
    /// </summary>
    [Test]
    public async Task Inherited_path_over_the_ceiling_is_bounded_on_an_entry_boundary_and_the_probe_runs()
    {
        const int ceiling = 4000;
        var scratch = CreateScratch();
        try
        {
            var comparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
            var inherited = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => OperatingSystem.IsWindows() ? entry.Trim().Trim('"') : entry)
                .Where(entry => entry.Length > 0)
                .Distinct(comparer)
                .ToList();
            var existing = inherited
                .Where(entry => Path.IsPathFullyQualified(entry) && Directory.Exists(entry))
                .ToList();
            var keep = new List<string>();
            for (var index = 0; index < 40; index++)
            {
                var directory = Path.Combine(scratch, $"keep-{index:D2}-" + new string('k', 120));
                Directory.CreateDirectory(directory);
                keep.Add(directory);
            }
            var missing = Enumerable.Range(0, 10)
                .Select(index => Path.Combine(scratch, $"missing-{index:D2}-" + new string('m', 120)))
                .ToList();
            // Real entries first so the child still resolves its own tools through this PATH.
            var composed = new List<string>(inherited);
            for (var index = 0; index < keep.Count; index++)
            {
                composed.Add(keep[index]);
                composed.Add(string.Empty);
                composed.Add(keep[index]);
                composed.Add(missing[index % missing.Count]);
            }
            var longPath = string.Join(Path.PathSeparator, composed);
            longPath.Length.ShouldBeGreaterThan(ceiling);

            var expected = new List<string>();
            var length = 0;
            foreach (var entry in existing.Concat(keep))
            {
                var next = length + (expected.Count == 0 ? 0 : 1) + entry.Length;
                if (next > ceiling)
                    break;
                expected.Add(entry);
                length = next;
            }
            expected.ShouldContain(keep[0]);
            expected.Count.ShouldBeLessThan(existing.Count + keep.Count);

            var script = WriteHelper(scratch);
            var probe = CreateProbe(
                new RunnerProcessReaper(),
                seams: new RunnerProcessProbeSeams { InheritedEnvironmentVariable = InheritedWith("PATH", longPath) });
            var result = await probe.RunAsync(Request(script, ["path"]), CancellationToken.None);

            result.Error.ShouldBeNull();
            result.ExitCode.ShouldBe(0);
            var lines = result.StandardOutput.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
            lines.Length.ShouldBe(2);
            var childPath = lines[1];
            // pwsh puts its own $PSHOME in front unless PATH already starts with exactly that text, also when it
            // comes later in the list. That entry is the child's doing, not the probe's, so it is discounted here.
            var psHomePrefix = lines[0] + Path.PathSeparator;
            if (expected[0] != lines[0] && childPath.StartsWith(psHomePrefix, StringComparison.Ordinal))
                childPath = childPath[psHomePrefix.Length..];
            childPath.Length.ShouldBeLessThanOrEqualTo(ceiling);
            childPath.Split(Path.PathSeparator).ShouldBe(expected);
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    /// <summary>
    /// CARD-1414 repair (Review ddd0512c D2): the bounding kept relative entries such as "." and
    /// "bin" because Directory.Exists resolved them against the server's current directory, while
    /// the child resolves them against its own working directory; the child then searched its
    /// working directory, which the pre-CARD-1414 ceiling refused before start. A relative entry
    /// never reaches the child's bounded PATH.
    /// </summary>
    [Test]
    public async Task Inherited_path_over_the_ceiling_drops_relative_entries()
    {
        const int ceiling = 4000;
        var scratch = CreateScratch();
        try
        {
            var dotDot = "." + Path.DirectorySeparatorChar + ".";
            var relative = new[] { ".", "bin", dotDot };
            Directory.Exists(".").ShouldBeTrue();
            Directory.Exists(dotDot).ShouldBeTrue();
            var keep = new List<string>();
            for (var index = 0; index < 40; index++)
            {
                var directory = Path.Combine(scratch, $"keep-{index:D2}-" + new string('k', 120));
                Directory.CreateDirectory(directory);
                keep.Add(directory);
            }
            // The relative entries sit between real entries at the front, well inside the ceiling,
            // so only the relative-entry rule can drop them.
            var composed = new List<string>
            {
                keep[0], relative[0], keep[1], relative[1], keep[2], relative[2]
            };
            composed.AddRange(keep.Skip(3));
            var longPath = string.Join(Path.PathSeparator, composed);
            longPath.Length.ShouldBeGreaterThan(ceiling);

            var script = WriteHelper(scratch);
            var probe = CreateProbe(
                new RunnerProcessReaper(),
                seams: new RunnerProcessProbeSeams { InheritedEnvironmentVariable = InheritedWith("PATH", longPath) });
            var result = await probe.RunAsync(Request(script, ["path"]), CancellationToken.None);

            result.Error.ShouldBeNull();
            result.ExitCode.ShouldBe(0);
            var lines = result.StandardOutput.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
            lines.Length.ShouldBe(2);
            var childEntries = lines[1].Split(Path.PathSeparator);
            childEntries.ShouldContain(keep[0]);
            childEntries.ShouldContain(keep[2]);
            foreach (var entry in relative)
                childEntries.ShouldNotContain(entry);
            childEntries.ShouldAllBe(entry => Path.IsPathFullyQualified(entry));
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    /// <summary>
    /// CARD-1414 repair: when nothing of an over-ceiling inherited PATH survives the bounding
    /// (every entry missing, or the first surviving entry is itself past the ceiling), the child
    /// must not start with an empty PATH, which on POSIX searches the working directory. The
    /// probe keeps the hard refusal the unbounded ceiling gave before CARD-1414. A PATH of only
    /// relative entries is the same shape (Review ddd0512c D2): every one of them would resolve
    /// against the child's working directory, so none survives the bounding.
    /// </summary>
    [Test]
    [Arguments("all-missing")]
    [Arguments("only-entry-over-ceiling")]
    [Arguments("only-relative-entries")]
    public async Task Inherited_path_with_nothing_bounded_is_still_refused_before_start(string shape)
    {
        const int ceiling = 4000;
        var scratch = CreateScratch();
        try
        {
            string longPath;
            if (shape == "all-missing")
            {
                longPath = string.Join(
                    Path.PathSeparator,
                    Enumerable.Range(0, 40)
                        .Select(index => Path.Combine(scratch, $"missing-{index:D2}-" + new string('m', 120))));
            }
            else if (shape == "only-relative-entries")
            {
                // ".", "./.", "././." ... each exists relative to any current directory, so only
                // the relative-entry rule can drop them.
                var entries = new List<string> { "bin" };
                var dots = ".";
                while (string.Join(Path.PathSeparator, entries).Length <= ceiling)
                {
                    entries.Add(dots);
                    dots += Path.DirectorySeparatorChar + ".";
                }
                Directory.Exists(dots).ShouldBeTrue();
                longPath = string.Join(Path.PathSeparator, entries);
            }
            else
            {
                // One real directory spelled past the ceiling: it exists, so only the length cut
                // can drop it.
                var spelled = new StringBuilder(scratch);
                while (spelled.Length <= ceiling)
                    spelled.Append(Path.DirectorySeparatorChar).Append('.');
                Directory.Exists(spelled.ToString()).ShouldBeTrue();
                longPath = spelled.ToString();
            }
            longPath.Length.ShouldBeGreaterThan(ceiling);

            await ShouldRefuseInheritedValueBeforeStart("PATH", longPath);
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    /// <summary>
    /// CARD-1414: only the inherited PATH list is bounded. Every other inherited value keeps the
    /// hard ceiling, which is also the per-value bound the output redactor allocates for.
    /// </summary>
    [Test]
    public async Task Oversized_inherited_non_path_value_is_still_refused_before_start()
    {
        var name = OperatingSystem.IsWindows() ? "ComSpec" : "LOGNAME";
        await ShouldRefuseInheritedValueBeforeStart(name, new string('v', 4001));
    }

    private static async Task ShouldRefuseInheritedValueBeforeStart(string name, string value)
    {
        var startCalls = 0;
        var probe = CreateProbe(
            new RunnerProcessReaper(),
            seams: new RunnerProcessProbeSeams
            {
                InheritedEnvironmentVariable = InheritedWith(name, value),
                StartProcessAsync = (_, _) =>
                {
                    startCalls++;
                    return Task.FromResult(false);
                }
            });

        var result = await probe.RunAsync(
            new RunnerProcessRequest("unused", [], null, new Dictionary<string, string>(), SecretValues: []),
            CancellationToken.None);

        result.Started.ShouldBeFalse();
        result.StandardOutput.ShouldBeEmpty();
        result.Error.ShouldBe("The bounded child environment is unavailable.");
        startCalls.ShouldBe(0);
    }

    // The probe's inherited environment with one value replaced, leaving the process-wide
    // environment untouched for every concurrently running test.
    private static Func<string, string?> InheritedWith(string name, string value) =>
        candidate => string.Equals(candidate, name, StringComparison.Ordinal)
            ? value
            : Environment.GetEnvironmentVariable(candidate);

    [Test]
    public async Task Probe_preserves_argument_boundaries_without_shell_interpretation()
    {
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var canaryPath = Path.Combine(scratch, "shell-canary.txt");
            var arguments = new[]
            {
                "plain value",
                $"; [IO.File]::WriteAllText('{canaryPath}', 'pwned')",
                "$(Write-Output should-not-run)",
                "& whoami"
            };
            var probe = CreateProbe(maxOutputBytes: 4096);

            var result = await probe.RunAsync(
                Request(script, ["arguments", canaryPath, .. arguments]),
                CancellationToken.None);

            result.ExitCode.ShouldBe(0);
            result.TimedOut.ShouldBeFalse();
            File.Exists(canaryPath).ShouldBeFalse();
            result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => Encoding.UTF8.GetString(Convert.FromBase64String(line)))
                .ShouldBe(arguments);
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Probe_caps_combined_stdout_and_stderr_and_signals_truncation()
    {
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var probe = CreateProbe(maxOutputBytes: 1024);

            var result = await probe.RunAsync(
                Request(script, ["oversized"]),
                CancellationToken.None);

            result.OutputTruncated.ShouldBeTrue();
            (Encoding.UTF8.GetByteCount(result.StandardOutput)
             + Encoding.UTF8.GetByteCount(result.StandardError)).ShouldBeLessThanOrEqualTo(1024);
            result.ExitCode.ShouldBe(0);
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Truncated_output_is_discarded_instead_of_returning_secret_fragments()
    {
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var syntheticValue = new string('S', 256);
            var request = Request(script, ["raw-value", syntheticValue]) with
            {
                SecretValues = [syntheticValue]
            };

            var result = await CreateProbe(maxOutputBytes: 32).RunAsync(
                request,
                CancellationToken.None);

            result.OutputTruncated.ShouldBeTrue();
            result.StandardOutput.ShouldBeEmpty();
            result.StandardError.ShouldBeEmpty();
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Invalid_utf8_output_is_discarded_as_unusable()
    {
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var result = await CreateProbe().RunAsync(
                Request(script, ["invalid-utf8"]),
                CancellationToken.None);

            result.OutputTruncated.ShouldBeTrue();
            result.StandardOutput.ShouldBeEmpty();
            result.StandardError.ShouldBeEmpty();
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Probe_timeout_kills_the_entire_process_tree()
    {
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var pidPath = Path.Combine(scratch, "timeout-pids.txt");
            var reaper = new RunnerProcessReaper();
            var clock = new FakeTimeProvider();
            var probe = CreateProbe(reaper, timeoutSeconds: 10,
                seams: new RunnerProcessProbeSeams { TimeProvider = clock });

            var result = await RunUntilTimeoutAsync(probe, Request(script, ["tree", pidPath]), pidPath, clock);

            result.TimedOut.ShouldBeTrue();
            result.Cancelled.ShouldBeFalse();
            result.CleanupConfirmed.ShouldBeTrue();
            var pids = await ReadPidsAsync(pidPath);
            foreach (var pid in pids)
                await AssertProcessExitedAsync(pid);
            await reaper.WaitForEmptyAsync(TimeSpan.FromSeconds(5));
            reaper.TrackedProcessCount.ShouldBe(0);
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Probe_cancellation_kills_the_tree_and_redacts_secret_canaries()
    {
        const string secretCanary = "synthetic-probe-secret-canary";
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var pidPath = Path.Combine(scratch, "cancel-pids.txt");
            var reaper = new RunnerProcessReaper();
            var probe = CreateProbe(reaper);
            using var cancellation = new CancellationTokenSource();
            var request = Request(script, ["tree-with-secret", pidPath, secretCanary]) with
            {
                SecretValues = [secretCanary]
            };

            var operation = probe.RunAsync(request, cancellation.Token);
            await WaitForFileAsync(pidPath);
            cancellation.Cancel();
            var result = await operation;

            result.Cancelled.ShouldBeTrue();
            result.TimedOut.ShouldBeFalse();
            result.CleanupConfirmed.ShouldBeTrue();
            result.StandardOutput.ShouldNotContain(secretCanary);
            result.StandardError.ShouldNotContain(secretCanary);
            result.SensitiveOutputDetected.ShouldBeTrue();
            var pids = await ReadPidsAsync(pidPath);
            foreach (var pid in pids)
                await AssertProcessExitedAsync(pid);
            await reaper.WaitForEmptyAsync(TimeSpan.FromSeconds(5));
            reaper.TrackedProcessCount.ShouldBe(0);
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Unconfirmed_primary_cleanup_is_owned_and_completed_by_the_reaper()
    {
        var scratch = CreateScratch();
        var reaperEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReaper = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var script = WriteHelper(scratch);
            var pidPath = Path.Combine(scratch, "reaper-pids.txt");
            var clock = new FakeTimeProvider();
            var reaper = new RunnerProcessReaper(async (process, cancellationToken) =>
            {
                reaperEntered.TrySetResult();
                await releaseReaper.Task.WaitAsync(cancellationToken);
                return await RunnerProcessCleanup.StopTreeAsync(process, cancellationToken);
            });
            var probe = CreateProbe(
                reaper,
                timeoutSeconds: 10,
                seams: new RunnerProcessProbeSeams
                {
                    TimeProvider = clock,
                    StopTreeAsync = (_, _) => Task.FromResult(false)
                });

            var result = await RunUntilTimeoutAsync(probe, Request(script, ["tree", pidPath]), pidPath, clock);

            result.TimedOut.ShouldBeTrue();
            result.CleanupConfirmed.ShouldBeFalse();
            result.Error.ShouldBe(
                "The probe process cleanup could not be confirmed; background cleanup is continuing.");
            await reaperEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            reaper.TrackedProcessCount.ShouldBe(1);

            releaseReaper.TrySetResult();
            await reaper.WaitForEmptyAsync(TimeSpan.FromSeconds(5));
            reaper.TrackedProcessCount.ShouldBe(0);
            var pids = await ReadPidsAsync(pidPath);
            foreach (var pid in pids)
                await AssertProcessExitedAsync(pid);
        }
        finally
        {
            releaseReaper.TrySetResult();
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Reaper_host_stop_kills_every_already_started_tracked_process()
    {
        var scratch = CreateScratch();
        var reaperEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReaper = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var script = WriteHelper(scratch);
            var pidPath = Path.Combine(scratch, "host-stop-pids.txt");
            var clock = new FakeTimeProvider();
            var reaper = new RunnerProcessReaper(async (_, cancellationToken) =>
            {
                reaperEntered.TrySetResult();
                await releaseReaper.Task.WaitAsync(cancellationToken);
                return false;
            });
            var probe = CreateProbe(
                reaper,
                timeoutSeconds: 10,
                seams: new RunnerProcessProbeSeams
                {
                    TimeProvider = clock,
                    StopTreeAsync = (_, _) => Task.FromResult(false)
                });

            var result = await RunUntilTimeoutAsync(probe, Request(script, ["tree", pidPath]), pidPath, clock);
            result.CleanupConfirmed.ShouldBeFalse();
            await reaperEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var stopping = reaper.StopAsync(shutdown.Token);
            var pids = await ReadPidsAsync(pidPath);
            foreach (var pid in pids)
                await AssertProcessExitedAsync(pid);
            await Task.Delay(100);
            stopping.IsCompleted.ShouldBeFalse();

            releaseReaper.TrySetResult();
            await stopping;
            await reaper.WaitForEmptyAsync(TimeSpan.FromSeconds(5));
            reaper.TrackedProcessCount.ShouldBe(0);
        }
        finally
        {
            releaseReaper.TrySetResult();
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Reaper_shutdown_waits_for_a_starting_guard_then_kills_and_rejects_future_starts()
    {
        var scratch = CreateScratch();
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startCalls = 0;
        try
        {
            var script = WriteHelper(scratch);
            var pidPath = Path.Combine(scratch, "shutdown-late-start-pids.txt");
            var reaper = new RunnerProcessReaper();
            var probe = CreateProbe(
                reaper,
                timeoutSeconds: 1,
                seams: new RunnerProcessProbeSeams
                {
                    StartProcessAsync = async (guard, _) => await Task.Run(() =>
                    {
                        var started = guard.TryStart();
                        if (started)
                            startedPid.TrySetResult(guard.Process.Id);
                        return started;
                    }),
                    StartCommitted = () =>
                    {
                        Interlocked.Increment(ref startCalls);
                        startEntered.TrySetResult();
                        releaseStart.Task.GetAwaiter().GetResult();
                    }
                });

            var operation = probe.RunAsync(
                Request(script, ["tree", pidPath]),
                CancellationToken.None);
            await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var stopping = reaper.StopAsync(shutdown.Token);
            stopping.IsCompleted.ShouldBeFalse();

            releaseStart.TrySetResult();
            var startedProcessId = await startedPid.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await AssertProcessExitedAsync(startedProcessId);
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
            await stopping;
            reaper.TrackedProcessCount.ShouldBe(0);
            if (File.Exists(pidPath))
            {
                foreach (var pid in await ReadPidsAsync(pidPath))
                    await AssertProcessExitedAsync(pid);
            }

            var rejected = await probe.RunAsync(
                Request(script, ["credential", "unused"]),
                CancellationToken.None);
            rejected.Started.ShouldBeFalse();
            rejected.Error.ShouldBe(
                "The runner process probe is unavailable because the host is shutting down.");
            startCalls.ShouldBe(1);
        }
        finally
        {
            releaseStart.TrySetResult();
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Unexpected_exception_after_registration_transfers_process_to_reaper_cleanup()
    {
        var scratch = CreateScratch();
        var pidPath = Path.Combine(scratch, "unexpected-exception-pids.txt");
        try
        {
            var script = WriteHelper(scratch);
            var reaper = new RunnerProcessReaper();
            var probe = CreateProbe(
                reaper,
                seams: new RunnerProcessProbeSeams
                {
                    StartProcessAsync = async (guard, _) =>
                    {
                        guard.TryStart().ShouldBeTrue();
                        await WaitForFileAsync(pidPath);
                        throw new ApplicationException("synthetic unexpected post-registration failure");
                    }
                });

            await Should.ThrowAsync<ApplicationException>(() => probe.RunAsync(
                Request(script, ["tree", pidPath]),
                CancellationToken.None));

            await reaper.WaitForEmptyAsync(TimeSpan.FromSeconds(30));
            reaper.TrackedProcessCount.ShouldBe(0);
            foreach (var processId in await ReadPidsAsync(pidPath))
                await AssertProcessExitedAsync(processId);
        }
        finally
        {
            if (File.Exists(pidPath))
            {
                foreach (var processId in await ReadPidsAsync(pidPath))
                    StopProcessIfRunning(processId);
            }
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Blocking_path_inspection_observes_the_one_second_deadline()
    {
        var probe = CreateProbe(
            new RunnerProcessReaper(),
            timeoutSeconds: 1,
            seams: new RunnerProcessProbeSeams
            {
                CheckExecutableAsync = async (_, cancellationToken) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return new RunnerPathCheck(true, "Unexpected completion.");
                }
            });

        var elapsed = Stopwatch.StartNew();
        var result = await probe.CheckExecutableAsync("synthetic-runner", CancellationToken.None);
        elapsed.Stop();

        result.IsAvailable.ShouldBeFalse();
        result.Message.ShouldContain("deadline", Case.Insensitive);
        elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task Late_process_start_after_the_one_second_deadline_is_reaped()
    {
        var scratch = CreateScratch();
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var treeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var script = WriteHelper(scratch);
            var pidPath = Path.Combine(scratch, "late-start-pids.txt");
            var reaper = new RunnerProcessReaper();
            var probe = CreateProbe(
                reaper,
                timeoutSeconds: 1,
                seams: new RunnerProcessProbeSeams
                {
                    StartProcessAsync = async (process, _) =>
                    {
                        startEntered.TrySetResult();
                        await releaseStart.Task;
                        var started = process.TryStart();
                        await WaitForFileAsync(pidPath);
                        treeStarted.TrySetResult();
                        return started;
                    }
                });

            var operation = probe.RunAsync(
                Request(script, ["tree", pidPath]),
                CancellationToken.None);
            await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The one-second CancellationTokenSource is already running when this
            // seam is entered. The condition is the timed-out result. Run 6591e378
            // group-7 measured 2.642s from here to TimedOut / not started / cleanup
            // unconfirmed under that chunk's opening herd (provisional, n=1). Twice
            // that observation is 5.284s. Quiet Linux and a 24-core sha256sum load
            // at bc71a95e both stayed under the old 2s wall and did not reproduce
            // the in-process herd.
            var result = await operation.WaitAsync(TimeSpan.FromMilliseconds(5_284));

            result.TimedOut.ShouldBeTrue();
            result.Started.ShouldBeFalse();
            result.CleanupConfirmed.ShouldBeFalse();
            reaper.TrackedProcessCount.ShouldBe(1);

            releaseStart.TrySetResult();
            // Starting the helper and its children is the host's time, not the reaper's: on a busy host it alone took
            // more than the clean-up may take. The five seconds begin when there is something to clean up.
            await treeStarted.Task.WaitAsync(RequiredSignalTimeout);
            await reaper.WaitForEmptyAsync(TimeSpan.FromSeconds(5));
            var pids = await ReadPidsAsync(pidPath);
            foreach (var pid in pids)
                await AssertProcessExitedAsync(pid);
            reaper.TrackedProcessCount.ShouldBe(0);
        }
        finally
        {
            releaseStart.TrySetResult();
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Bounded_startup_that_exits_on_stdin_close_is_clean()
    {
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var pidPath = Path.Combine(scratch, "clean-stop-pid.txt");
            var probe = CreateProbe(new RunnerProcessReaper(), seams: StopWhenStarted(pidPath));
            var request = Request(script, ["stdin-close", pidPath]) with
            {
                StopAfter = StopAfter
            };

            var result = await probe.RunAsync(request, CancellationToken.None);

            result.TimedOut.ShouldBeFalse();
            result.Cancelled.ShouldBeFalse();
            result.CleanlyStopped.ShouldBeTrue();
            result.CleanupConfirmed.ShouldBeTrue();
            result.Error.ShouldBeNull();
            result.ExitCode.ShouldBe(0);
            await AssertProcessExitedAsync((await ReadPidsAsync(pidPath)).Single());
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Probe_redacts_credential_shaped_output_without_persisting_raw_values()
    {
        const string canary = "credential-shaped-canary";
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var probe = CreateProbe(maxOutputBytes: 4096);

            var result = await probe.RunAsync(
                Request(script, ["credential", canary]),
                CancellationToken.None);

            result.SensitiveOutputDetected.ShouldBeTrue();
            result.StandardOutput.ShouldNotContain(canary);
            result.StandardError.ShouldNotContain(canary);
            result.StandardOutput.ShouldNotContain("API_TOKEN", Case.Insensitive);
            result.StandardError.ShouldNotContain("password", Case.Insensitive);
            result.StandardOutput.ShouldNotContain("OPENAI_API_KEY", Case.Insensitive);
            result.StandardError.ShouldNotContain("SERVICE_TOKEN", Case.Insensitive);
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Probe_redacts_common_credential_names_in_assignments_and_json()
    {
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var result = await CreateProbe().RunAsync(
                Request(script, ["common-credentials"]),
                CancellationToken.None);

            result.SensitiveOutputDetected.ShouldBeTrue();
            result.StandardOutput.ShouldNotContain("AWS_SECRET_ACCESS_KEY", Case.Insensitive);
            result.StandardOutput.ShouldNotContain("DATABASE_URL", Case.Insensitive);
            result.StandardError.ShouldNotContain("PRIVATE_KEY", Case.Insensitive);
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Probe_rejects_more_redaction_values_than_environment_entries_before_start()
    {
        var startCalls = 0;
        var probe = CreateProbe(
            new RunnerProcessReaper(),
            seams: new RunnerProcessProbeSeams
            {
                StartProcessAsync = (_, _) =>
                {
                    startCalls++;
                    return Task.FromResult(false);
                }
            });
        var request = new RunnerProcessRequest(
            "unused",
            [],
            null,
            new Dictionary<string, string>(),
            Enumerable.Range(0, 257).Select(index => $"secret-{index}").ToArray());

        var result = await probe.RunAsync(request, CancellationToken.None);

        result.Started.ShouldBeFalse();
        result.StandardOutput.ShouldBeEmpty();
        result.StandardError.ShouldBeEmpty();
        result.Error.ShouldBe("The probe redaction values are invalid or too large.");
        startCalls.ShouldBe(0);
    }

    [Test]
    public async Task Probe_rejects_excessive_aggregate_redaction_material_before_start()
    {
        var startCalls = 0;
        var probe = CreateProbe(
            new RunnerProcessReaper(),
            seams: new RunnerProcessProbeSeams
            {
                StartProcessAsync = (_, _) =>
                {
                    startCalls++;
                    return Task.FromResult(false);
                }
            });
        var secrets = Enumerable.Range(0, 66)
            .Select(index => new string('s', 3_996) + index.ToString("D4"))
            .ToArray();
        var request = new RunnerProcessRequest(
            "unused",
            [],
            null,
            new Dictionary<string, string>(),
            secrets);

        var result = await probe.RunAsync(request, CancellationToken.None);

        result.Started.ShouldBeFalse();
        result.StandardOutput.ShouldBeEmpty();
        result.StandardError.ShouldBeEmpty();
        result.Error.ShouldBe("The probe redaction values are invalid or too large.");
        startCalls.ShouldBe(0);
    }


    [Test]
    public async Task Probe_redacts_many_same_line_assignments_near_the_output_limit_within_budget()
    {
        const int repetitionCount = 4_000;
        const int benchmarkIterations = 100;
        const int benchmarkRounds = 5;
        const string assignment = "token=synthetic ";
        const string lineDelimitedAssignment = "token=synthetic\n";
        var rawOutputBytes = Encoding.UTF8.GetByteCount(assignment) * repetitionCount;
        rawOutputBytes.ShouldBeGreaterThan(60 * 1024);
        rawOutputBytes.ShouldBeLessThan(AgentTuiSettings.MaximumProbeOutputBytes);
        (Encoding.UTF8.GetByteCount(lineDelimitedAssignment) * repetitionCount).ShouldBe(rawOutputBytes);

        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var result = await CreateProbe().RunAsync(
                Request(script, ["repeated-raw-value", assignment, repetitionCount.ToString()]),
                CancellationToken.None);

            result.OutputTruncated.ShouldBeFalse();
            result.SensitiveOutputDetected.ShouldBeTrue();
            result.StandardOutput.ShouldNotBeEmpty();
            result.StandardOutput.All(character => character is '*' or ' ').ShouldBeTrue();
            result.StandardOutput.ShouldNotContain("token", Case.Insensitive);
            result.StandardOutput.ShouldNotContain("synthetic", Case.Insensitive);
            result.StandardError.ShouldBeEmpty();

            // The budget is for the redaction alone; starting the helper is the host's time.
            var elapsed = Stopwatch.StartNew();
            var sanitized = RunnerProcessProbe.Sanitize(
                string.Concat(Enumerable.Repeat(assignment, repetitionCount)), string.Empty, []);
            elapsed.Stop();
            sanitized.SensitiveOutputDetected.ShouldBeTrue();
            sanitized.StandardOutput.ShouldBe(result.StandardOutput);
            elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));

            var collectorMethod = typeof(RunnerProcessProbe).GetMethod(
                "CollectCredentialAssignmentRedactions",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            collectorMethod.ShouldNotBeNull();
            var collect = collectorMethod.CreateDelegate<Func<string, int[], bool>>();
            var sameLineOutput = string.Concat(Enumerable.Repeat(assignment, repetitionCount));
            var lineDelimitedOutput = string.Concat(
                Enumerable.Repeat(lineDelimitedAssignment, repetitionCount));
            var sameLineDeltas = new int[sameLineOutput.Length + 1];
            var lineDelimitedDeltas = new int[lineDelimitedOutput.Length + 1];
            collect(sameLineOutput, sameLineDeltas).ShouldBeTrue();
            collect(lineDelimitedOutput, lineDelimitedDeltas).ShouldBeTrue();

            for (var warmup = 0; warmup < 20; warmup++)
            {
                collect(lineDelimitedOutput, lineDelimitedDeltas);
                collect(sameLineOutput, sameLineDeltas);
            }

            var bestLineDelimited = TimeSpan.MaxValue;
            var bestSameLine = TimeSpan.MaxValue;
            for (var round = 0; round < benchmarkRounds; round++)
            {
                var lineFirst = round % 2 == 0;
                var first = MeasureRedaction(
                    collect,
                    lineFirst ? lineDelimitedOutput : sameLineOutput,
                    lineFirst ? lineDelimitedDeltas : sameLineDeltas,
                    benchmarkIterations);
                var second = MeasureRedaction(
                    collect,
                    lineFirst ? sameLineOutput : lineDelimitedOutput,
                    lineFirst ? sameLineDeltas : lineDelimitedDeltas,
                    benchmarkIterations);
                bestLineDelimited = TimeSpan.FromTicks(Math.Min(
                    bestLineDelimited.Ticks,
                    (lineFirst ? first : second).Ticks));
                bestSameLine = TimeSpan.FromTicks(Math.Min(
                    bestSameLine.Ticks,
                    (lineFirst ? second : first).Ticks));
            }

            bestLineDelimited.ShouldBeLessThan(TimeSpan.FromSeconds(10));
            bestSameLine.ShouldBeLessThan(TimeSpan.FromSeconds(10));
            // Floor of 2.5 s after a 1886 ms flake against a 1828 ms budget; investigation is CARD-1418.
            var linearBudget = TimeSpan.FromTicks(Math.Max(
                (long)(bestLineDelimited.Ticks * 1.35),
                TimeSpan.FromMilliseconds(2_500).Ticks));
            bestSameLine.ShouldBeLessThan(
                linearBudget,
                $"same-line {bestSameLine.TotalMilliseconds:F0} ms; "
                + $"line-delimited {bestLineDelimited.TotalMilliseconds:F0} ms");
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }

        static TimeSpan MeasureRedaction(
            Func<string, int[], bool> collect,
            string output,
            int[] redactionDeltas,
            int iterations)
        {
            var measurement = Stopwatch.StartNew();
            for (var iteration = 0; iteration < iterations; iteration++)
                collect(output, redactionDeltas);
            measurement.Stop();
            return measurement.Elapsed;
        }
    }

    [Test]
    public async Task Executable_path_rejects_an_existing_non_executable_file()
    {
        var scratch = CreateScratch();
        var path = Path.Combine(scratch, OperatingSystem.IsWindows() ? "not-executable.txt" : "not-executable");
        try
        {
            await File.WriteAllTextAsync(path, "ordinary");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var result = await CreateProbe().CheckExecutableAsync(path, CancellationToken.None);

            result.IsAvailable.ShouldBeFalse();
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Executable_path_rejects_execute_access_denied_to_current_identity()
    {
        var scratch = CreateScratch();
        var path = Path.Combine(scratch, OperatingSystem.IsWindows() ? "denied.exe" : "denied");
        FileSystemAccessRule? denyRule = null;
        try
        {
            await File.WriteAllTextAsync(path, "ordinary");
            if (OperatingSystem.IsWindows())
            {
                denyRule = DenyCurrentWindowsFileAccess(path, FileSystemRights.ExecuteFile);
                if (CanOpenWindowsPath(path, WindowsFileExecute, directory: false))
                    throw new SkipTestException("The current Windows identity retained execute access after an explicit deny ACL.");
            }
            else
            {
                SkipIfPrivilegedUnixIdentity();
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            var result = await CreateProbe().CheckExecutableAsync(path, CancellationToken.None);

            result.IsAvailable.ShouldBeFalse();
        }
        finally
        {
            if (OperatingSystem.IsWindows() && denyRule is not null)
                RestoreWindowsFileAccess(path, denyRule);
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Required_file_rejects_a_file_without_read_access()
    {
        var scratch = CreateScratch();
        var path = Path.Combine(scratch, "locked-wrapper.ps1");
        try
        {
            await File.WriteAllTextAsync(path, "ordinary");
            await using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            var result = await CreateProbe().CheckFileAsync(path, CancellationToken.None);

            result.IsAvailable.ShouldBeFalse();
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Required_file_rejects_read_access_denied_to_current_identity()
    {
        var scratch = CreateScratch();
        var path = Path.Combine(scratch, "denied-wrapper.ps1");
        FileSystemAccessRule? denyRule = null;
        try
        {
            await File.WriteAllTextAsync(path, "ordinary");
            if (OperatingSystem.IsWindows())
            {
                denyRule = DenyCurrentWindowsFileAccess(path, FileSystemRights.ReadData);
                if (CanOpenWindowsPath(path, WindowsFileReadData, directory: false))
                    throw new SkipTestException("The current Windows identity retained read access after an explicit deny ACL.");
            }
            else
            {
                SkipIfPrivilegedUnixIdentity();
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }

            var result = await CreateProbe().CheckFileAsync(path, CancellationToken.None);

            result.IsAvailable.ShouldBeFalse();
        }
        finally
        {
            if (OperatingSystem.IsWindows() && denyRule is not null)
                RestoreWindowsFileAccess(path, denyRule);
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Working_directory_requires_search_access_on_unix_and_exists_on_windows()
    {
        var scratch = CreateScratch();
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var result = await CreateProbe().CheckDirectoryAsync(scratch, CancellationToken.None);

            result.IsAvailable.ShouldBe(OperatingSystem.IsWindows());
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    scratch,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Working_directory_rejects_traverse_access_denied_to_current_identity()
    {
        var scratch = CreateScratch();
        FileSystemAccessRule? denyRule = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                denyRule = DenyCurrentWindowsDirectoryAccess(
                    scratch,
                    FileSystemRights.ListDirectory | FileSystemRights.Traverse);
                if (CanOpenWindowsPath(
                        scratch,
                        WindowsFileListDirectory | WindowsFileTraverse,
                        directory: true))
                {
                    throw new SkipTestException(
                        "The current Windows identity retained directory traversal access after an explicit deny ACL.");
                }
            }
            else
            {
                SkipIfPrivilegedUnixIdentity();
                File.SetUnixFileMode(
                    scratch,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            var result = await CreateProbe().CheckDirectoryAsync(scratch, CancellationToken.None);

            result.IsAvailable.ShouldBeFalse();
        }
        finally
        {
            if (OperatingSystem.IsWindows() && denyRule is not null)
                RestoreWindowsDirectoryAccess(scratch, denyRule);
            else if (!OperatingSystem.IsWindows() && Directory.Exists(scratch))
            {
                File.SetUnixFileMode(
                    scratch,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Helper_resolves_the_current_powershell_executable_cross_platform()
    {
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            (await File.ReadAllTextAsync(script)).ShouldNotContain("pwsh.exe", Case.Insensitive);

            var result = await CreateProbe().RunAsync(
                Request(script, ["child-executable"]),
                CancellationToken.None);

            result.ExitCode.ShouldBe(0);
            var executable = result.StandardOutput.Trim();
            File.Exists(executable).ShouldBeTrue();
            Path.GetFileName(executable).ShouldBe(
                OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh",
                StringCompareShould.IgnoreCase);
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    [Test]
    public async Task Bounded_startup_reports_forced_tree_termination_as_not_clean()
    {
        var scratch = CreateScratch();
        try
        {
            var script = WriteHelper(scratch);
            var pidPath = Path.Combine(scratch, "forced-stop-pids.txt");
            var probe = CreateProbe(new RunnerProcessReaper(), seams: StopWhenStarted(pidPath));
            var request = Request(script, ["tree", pidPath]) with
            {
                StopAfter = StopAfter
            };

            var result = await probe.RunAsync(request, CancellationToken.None);

            result.TimedOut.ShouldBeFalse();
            result.Cancelled.ShouldBeFalse();
            result.CleanlyStopped.ShouldBeFalse();
            result.CleanupConfirmed.ShouldBeTrue();
            result.Error.ShouldBe("The probe process required forced cleanup.");
            var pids = await ReadPidsAsync(pidPath);
            foreach (var pid in pids)
                await AssertProcessExitedAsync(pid);
        }
        finally
        {
            DeleteScratchBestEffort(scratch);
        }
    }

    // CARD-0050: the default timeout is a runaway bound, not part of any scenario — on the success
    // path the probe returns when the child exits, so a generous bound costs nothing. Under
    // full-suite parallel load a cold pwsh start was MEASURED taking >6s (2026-08-19 double-suite
    // run: three tree tests timed out at 1s with the helper's pid file never written), so any test
    // whose scenario does not NEED the timeout to fire must not sit near that latency.
    private static RunnerProcessProbe CreateProbe(
        int timeoutSeconds = 30,
        int maxOutputBytes = 64 * 1024) =>
        new(Options.Create(new AgentTuiSettings
        {
            ProbeTimeoutSeconds = timeoutSeconds,
            MaxProbeOutputBytes = maxOutputBytes
        }));

    private static RunnerProcessProbe CreateProbe(
        RunnerProcessReaper reaper,
        int timeoutSeconds = 30,
        int maxOutputBytes = 64 * 1024,
        RunnerProcessProbeSeams? seams = null) =>
        new(
            Options.Create(new AgentTuiSettings
            {
                ProbeTimeoutSeconds = timeoutSeconds,
                MaxProbeOutputBytes = maxOutputBytes
            }),
            reaper,
            seams);

    private const uint WindowsFileReadData = 0x0001;
    private const uint WindowsFileListDirectory = 0x0001;
    private const uint WindowsFileExecute = 0x0020;
    private const uint WindowsFileTraverse = 0x0020;
    private const uint WindowsFileFlagBackupSemantics = 0x02000000;

    [SupportedOSPlatform("windows")]
    private static FileSystemAccessRule DenyCurrentWindowsFileAccess(
        string path,
        FileSystemRights rights)
    {
        var info = new FileInfo(path);
        FileSystemAccessRule? rule = null;
        try
        {
            var restricted = info.GetAccessControl(AccessControlSections.Access);
            rule = new FileSystemAccessRule(
                CurrentWindowsUser(),
                rights,
                AccessControlType.Deny);
            restricted.AddAccessRule(rule);
            info.SetAccessControl(restricted);
            return rule;
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or PlatformNotSupportedException)
        {
            if (rule is not null)
                RestoreWindowsFileAccess(path, rule);
            throw new SkipTestException($"A Windows file deny ACL could not be constructed: {exception.Message}");
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileSystemAccessRule DenyCurrentWindowsDirectoryAccess(
        string path,
        FileSystemRights rights)
    {
        var info = new DirectoryInfo(path);
        FileSystemAccessRule? rule = null;
        try
        {
            var restricted = info.GetAccessControl(AccessControlSections.Access);
            rule = new FileSystemAccessRule(
                CurrentWindowsUser(),
                rights,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Deny);
            restricted.AddAccessRule(rule);
            info.SetAccessControl(restricted);
            return rule;
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or PlatformNotSupportedException)
        {
            if (rule is not null)
                RestoreWindowsDirectoryAccess(path, rule);
            throw new SkipTestException($"A Windows directory deny ACL could not be constructed: {exception.Message}");
        }
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier CurrentWindowsUser()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return identity.User
               ?? throw new SkipTestException("The current Windows user SID is unavailable.");
    }

    [SupportedOSPlatform("windows")]
    private static void RestoreWindowsFileAccess(string path, FileSystemAccessRule denyRule)
    {
        var info = new FileInfo(path);
        var security = info.GetAccessControl(AccessControlSections.Access);
        security.RemoveAccessRuleSpecific(denyRule);
        info.SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static void RestoreWindowsDirectoryAccess(string path, FileSystemAccessRule denyRule)
    {
        var info = new DirectoryInfo(path);
        var security = info.GetAccessControl(AccessControlSections.Access);
        security.RemoveAccessRuleSpecific(denyRule);
        info.SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static bool CanOpenWindowsPath(string path, uint access, bool directory)
    {
        using var handle = CreateFileW(
            path,
            access,
            FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero,
            FileMode.Open,
            directory ? WindowsFileFlagBackupSemantics : 0,
            IntPtr.Zero);
        return !handle.IsInvalid;
    }

    [UnsupportedOSPlatform("windows")]
    private static void SkipIfPrivilegedUnixIdentity()
    {
        if (GetEffectiveUserId() == 0)
        {
            throw new SkipTestException(
                "The privileged Unix identity cannot be denied access by owner mode bits.");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        FileMode creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    private static RunnerProcessRequest Request(string script, IReadOnlyList<string> helperArguments) =>
        new(
            PowerShellExecutable(),
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, .. helperArguments],
            Path.GetDirectoryName(script),
            new Dictionary<string, string> { ["PROBE_ORDINARY"] = "ordinary" },
            SecretValues: []);

    private static string PowerShellExecutable()
        => OperatingSystem.IsWindows()
            ? PowerShellExecutable(Environment.GetEnvironmentVariable("PATH"))
            : "pwsh";

    internal static string PowerShellExecutable(string? searchPath)
    {
        var executable = PowerShellLocator.ResolveInstalledPowerShell(searchPath);
        PowerShellLocator.IsWindowsAppExecutionAlias(executable)
            .ShouldBeFalse("The PATH probe must launch installed PowerShell without an App Execution Alias.");
        return executable;
    }

    private static string CreateScratch()
    {
        var path = Path.Combine(Path.GetTempPath(), $"antiphon-runner-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// CARD-0050: a probe child killed mid-startup can leave shell-cache droppings (a killed pwsh
    /// with the probe's bounded environment wrote <c>Caches\cversions.2.db</c> into its scratch
    /// cwd) that hold access-denied for a moment — and a throwing <c>finally</c> fails a test whose
    /// assertions all passed. Retry briefly, then let temp residue be temp residue.
    /// </summary>
    private static void DeleteScratchBestEffort(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                    return;
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static string WriteHelper(string scratch)
    {
        var path = Path.Combine(scratch, "probe-helper.ps1");
        File.WriteAllText(path, """
            $ErrorActionPreference = 'Stop'
            $mode = $args[0]
            function PublishPidMarker([string]$path, [string]$text) {
                [IO.File]::WriteAllText($path + '.tmp', $text)
                [IO.File]::Move($path + '.tmp', $path)
            }
            if ($mode -eq 'environment') {
                [Console]::Out.WriteLine(('host=' + [bool](Test-Path ('Env:' + $args[1]))))
                [Console]::Out.WriteLine(('declared=' + ([Environment]::GetEnvironmentVariable($args[2]) -eq 'ordinary')))
                exit 0
            }
            if ($mode -eq 'path') {
                [Console]::Out.WriteLine($PSHOME)
                [Console]::Out.Write([Environment]::GetEnvironmentVariable('PATH'))
                exit 0
            }
            if ($mode -eq 'arguments') {
                for ($i = 2; $i -lt $args.Count; $i++) {
                    $bytes = [Text.Encoding]::UTF8.GetBytes([string]$args[$i])
                    [Console]::Out.WriteLine([Convert]::ToBase64String($bytes))
                }
                exit 0
            }
            if ($mode -eq 'oversized') {
                [Console]::Out.Write(('O' * 8192))
                [Console]::Error.Write(('E' * 8192))
                exit 0
            }
            if ($mode -eq 'raw-value') {
                [Console]::Out.Write($args[1])
                exit 0
            }
            if ($mode -eq 'raw-error') {
                [Console]::Error.Write($args[1])
                exit 0
            }
            if ($mode -eq 'repeated-raw-value') {
                [Console]::Out.Write(([string]$args[1]) * [int]$args[2])
                exit 0
            }
            if ($mode -eq 'invalid-utf8') {
                $bytes = [byte[]](0xC3, 0x28)
                $stream = [Console]::OpenStandardOutput()
                $stream.Write($bytes, 0, $bytes.Length)
                $stream.Flush()
                exit 0
            }
            if ($mode -eq 'credential') {
                [Console]::Out.WriteLine(('API_TOKEN=' + $args[1]))
                [Console]::Out.WriteLine(('OPENAI_API_KEY=' + $args[1]))
                [Console]::Out.WriteLine(('{"OPENAI_API_KEY":"' + $args[1] + '"}'))
                [Console]::Error.WriteLine(('password: ' + $args[1]))
                [Console]::Error.WriteLine(('SERVICE_TOKEN=' + $args[1]))
                [Console]::Error.WriteLine(('{"SERVICE_TOKEN":"' + $args[1] + '"}'))
                exit 0
            }
            if ($mode -eq 'common-credentials') {
                [Console]::Out.WriteLine('AWS_SECRET_ACCESS_KEY=synthetic-common-value')
                [Console]::Out.WriteLine('{"DATABASE_URL":"synthetic-json-value"}')
                [Console]::Error.WriteLine('PRIVATE_KEY=synthetic-private-value')
                exit 0
            }
            if ($mode -eq 'child-executable') {
                [Console]::Out.WriteLine([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName)
                exit 0
            }
            if ($mode -eq 'tree' -or $mode -eq 'tree-with-secret') {
                $pwsh = [Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
                $child = Start-Process -FilePath $pwsh -ArgumentList @('-NoProfile', '-Command', 'Start-Sleep -Seconds 60') -PassThru
                if ($mode -eq 'tree-with-secret') {
                    [Console]::Out.WriteLine($args[2])
                    [Console]::Error.WriteLine(('token=' + $args[2]))
                }
                PublishPidMarker $args[1] ($PID.ToString() + ',' + $child.Id.ToString())
                Start-Sleep -Seconds 60
                exit 0
            }
            if ($mode -eq 'stdin-close') {
                PublishPidMarker $args[1] ($PID.ToString())
                [void][Console]::In.ReadLine()
                exit 0
            }
            throw 'Unknown helper mode.'
            """, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    /// <summary>How long a test waits for something that must happen but is not what it measures, such as a helper's start.</summary>
    private static readonly TimeSpan RequiredSignalTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan StopAfter = TimeSpan.FromSeconds(8);

    /// <summary>The probe's timeout of ten seconds passes once the helper has reported its tree.</summary>
    private static async Task<RunnerProcessResult> RunUntilTimeoutAsync(
        RunnerProcessProbe probe, RunnerProcessRequest request, string startedPath, FakeTimeProvider clock)
    {
        var operation = probe.RunAsync(request, CancellationToken.None);
        await WaitForFileAsync(startedPath);
        clock.Advance(TimeSpan.FromSeconds(9));
        await Task.Delay(100);
        operation.IsCompleted.ShouldBeFalse("the probe ended before its timeout");
        clock.Advance(TimeSpan.FromSeconds(1));
        return await operation;
    }

    /// <summary>The time until a bounded startup is stopped is over once the helper has reported that it runs.</summary>
    private static RunnerProcessProbeSeams StopWhenStarted(string startedPath) => new()
    {
        StopDelayAsync = (after, _) =>
        {
            after.ShouldBe(StopAfter);
            return WaitForFileAsync(startedPath);
        }
    };

    private static async Task WaitForFileAsync(string path)
    {
        var deadline = DateTime.UtcNow.Add(RequiredSignalTimeout);
        while (!File.Exists(path) && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        File.Exists(path).ShouldBeTrue();
    }

    private static async Task<int[]> ReadPidsAsync(string path)
    {
        await WaitForFileAsync(path);
        return (await LiveFixtureText.ReadWithRetryAsync(path))
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(int.Parse)
            .ToArray();
    }

    private static async Task AssertProcessExitedAsync(int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                    return;
            }
            catch (ArgumentException)
            {
                return;
            }

            await Task.Delay(50);
        }

        using var survivor = Process.GetProcessById(pid);
        survivor.HasExited.ShouldBeTrue($"Probe process {pid} survived cancellation or timeout.");
    }

    private static void StopProcessIfRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (ArgumentException)
        {
            // The process already exited.
        }
    }
}
