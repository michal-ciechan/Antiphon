using System.Diagnostics;
using System.IO.Abstractions;
using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

public sealed partial class DelegateWatchScriptTests
{
    [Test]
    public void Combines_space_comma_and_file_inputs_and_deduplicates_canonical_ids()
    {
        using var watch = new Watch();
        const string third = "33333333-1111-2222-3333-444444444444";
        const string fourth = "44444444-1111-2222-3333-444444444444";
        var idsPath = watch.PathOf("ids.txt");
        File.WriteAllText(idsPath, "33333333,\n\t" + fourth + " " + First + "\n");
        File.Exists(idsPath).ShouldBeTrue();

        var exit = watch.Run(id => Detail(id switch { Prefix => First, "33333333" => third, _ => id }, "Succeeded"),
            "DA123456, " + Second, "--ids-file", "ids.txt", fourth);

        exit.ShouldBe(0, watch.Error);
        watch.Requests.ShouldBe([Prefix, Second, fourth, "33333333", First]);
        watch.Lines.Length.ShouldBe(4);
        watch.Lines.Select(line => line.Split(' ')[1]).ShouldBe([First, Second, fourth, third]);
        File.Exists(watch.StatePath + ".lock").ShouldBeTrue();
    }

    [Test]
    [Arguments("LINUX", "X64", 0x20000)]
    [Arguments("LINUX", "Arm64", 0x8000)]
    [Arguments("OSX", "X64", 0x100)]
    [Arguments("OSX", "Arm64", 0x100)]
    public void Selects_the_posix_lock_no_follow_flag_by_abi(string os, string architecture, int expectedFlag)
    {
        DelegateWatch.PosixLockNoFollowFlag(OSPlatform.Create(os), architecture).ShouldBe((int?)expectedFlag);
    }

    [Test]
    [Arguments("LINUX", "Ppc64le")]
    [Arguments("LINUX", "S390x")]
    [Arguments("LINUX", "RiscV64")]
    [Arguments("LINUX", "Mips64")]
    [Arguments("LINUX", "Unknown")]
    [Arguments("LINUX", "Arm")]
    [Arguments("LINUX", "X86")]
    [Arguments("OSX", "Unknown")]
    [Arguments("FREEBSD", "X64")]
    public void Refuses_an_unlisted_posix_lock_abi(string os, string architecture)
    {
        DelegateWatch.PosixLockNoFollowFlag(OSPlatform.Create(os), architecture).ShouldBeNull();
    }

    [Test]
    public void Releases_the_state_lock_while_a_forked_child_still_holds_a_copy_of_its_descriptor()
    {
        if (!OperatingSystem.IsLinux())
            Skip.Test("The inherited-descriptor witness reads Linux /proc/self/fd.");

        // CARD-2726: a child forked by the hosting process during a watch keeps a copy of the lock
        // descriptor until it execs. dup() makes the same copy of the same open file description.
        using var watch = new Watch();
        var lockPath = watch.StatePath + ".lock";
        watch.Run(_ => Detail(First, "Succeeded"), First).ShouldBe(0, watch.Error);
        var copy = -1;
        IDisposable OpenAndCopy(string path, CancellationToken token)
        {
            var lease = DelegateWatch.OpenLockHandle(path, token);
            var fd = Directory.GetFiles("/proc/self/fd")
                .Single(link => FdLinkTargetOrNull(link) == lockPath);
            copy = Dup(int.Parse(Path.GetFileName(fd)));
            copy.ShouldBeGreaterThanOrEqualTo(0, "dup must copy the lock descriptor");
            return lease;
        }

        try
        {
            watch.RunWithLockOpen(OpenAndCopy, _ => Detail(First, "Succeeded"), First).ShouldBe(0, watch.Error);
            watch.Run(_ => Detail(First, "Succeeded"), First)
                .ShouldBe(0, "the finished watch must not leave its lock to the copy: " + string.Join(" | ", watch.Lines));
        }
        finally
        {
            if (copy >= 0) Close(copy);
        }
    }

    // Another test running in parallel can close a descriptor between the directory listing and
    // readlink; readlink then reports ENOENT for that entry only. Such a vanished entry cannot be
    // the lock descriptor this test holds open, so it is skipped and the Single assertion stays.
    private static string? FdLinkTargetOrNull(string link)
    {
        try
        {
            return new FileInfo(link).LinkTarget;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    [DllImport("libc", EntryPoint = "dup")]
    private static extern int Dup(int fd);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void Refuses_an_unlisted_lock_architecture_before_creating_files_or_polling(bool timed)
    {
        using var watch = new Watch();
        const string architecture = "Ppc64le";
        var lockPath = watch.StatePath + ".lock";
        File.Exists(lockPath).ShouldBeFalse();
        File.Exists(watch.StatePath).ShouldBeFalse();
        var args = timed ? new[] { First, "--timeout-minutes", "1" } : new[] { First };

        var exit = watch.RunWithLockOpen((path, token) => DelegateWatch.OpenPosixLock(path, OSPlatform.Linux, architecture, token),
            _ => Detail(First, "Succeeded"), args);

        exit.ShouldBe(5);
        watch.Lines.ShouldHaveSingleItem().ShouldContain(architecture);
        watch.Requests.ShouldBeEmpty();
        watch.Delays.ShouldBeEmpty();
        File.Exists(lockPath).ShouldBeFalse();
        File.Exists(watch.StatePath).ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void Refuses_a_lock_symlink_without_touching_its_target(bool targetExists)
    {
        using var watch = new Watch("state");
        var target = watch.PathOf("outside-lock-target");
        const string contents = "outside file contents";
        if (targetExists) File.WriteAllText(target, contents);
        Directory.CreateDirectory(Path.GetDirectoryName(watch.StatePath)!);
        var link = File.CreateSymbolicLink(watch.StatePath + ".lock", target);
        link.LinkTarget.ShouldBe(target);
        File.Exists(target).ShouldBe(targetExists);

        var exit = watch.Run(_ => Detail(First, "Succeeded"), First);

        File.Exists(target).ShouldBe(targetExists, "opening the lock must never create its link target");
        if (targetExists) File.ReadAllText(target).ShouldBe(contents);
        exit.ShouldBe(5);
        watch.Requests.ShouldBeEmpty();
        File.Exists(watch.StatePath).ShouldBeFalse();
        watch.Lines.ShouldHaveSingleItem().ShouldContain("regular files");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void Timed_watch_waits_for_a_live_lock_holder(bool releaseBeforeExpiry)
    {
        using var watch = new Watch();
        using var holder = File.Open(watch.StatePath + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        if (releaseBeforeExpiry) watch.OnDelay = _ => holder.Dispose();

        var exit = watch.Run(_ => Detail(First, "Succeeded"), First, "--timeout-minutes", "1");

        exit.ShouldBe(releaseBeforeExpiry ? 0 : 4);
        watch.Delays.ShouldNotBeEmpty();
        var maximumBackoff = TimeSpan.FromMilliseconds(500);
        watch.Delays.ShouldAllBe(delay => delay > TimeSpan.Zero && delay <= maximumBackoff);
        if (releaseBeforeExpiry)
        {
            watch.Requests.ShouldBe([First]);
            watch.SavedStates()[First].ShouldBe("Succeeded");
        }
        else
        {
            watch.Delays.Aggregate(TimeSpan.Zero, (total, delay) => total + delay).ShouldBe(TimeSpan.FromMinutes(1));
            watch.Requests.ShouldBeEmpty();
            File.Exists(watch.StatePath).ShouldBeFalse();
            watch.Lines.ShouldBe(["ERROR watch timeout expired pollErrors=0"]);
        }
    }

    [Test]
    public async Task Stalled_lock_open_times_out_before_state_or_http()
    {
        using var watch = new Watch();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable StallOpen(string path, CancellationToken token)
        {
            opening.SetResult();
            release.Task.GetAwaiter().GetResult();
            return DelegateWatch.OpenLockHandle(path, token);
        }

        var run = Task.Run(() => watch.RunWithLockOpen(StallOpen, _ => Detail(First, "Succeeded"), First, "--timeout-minutes", "1"));
        try
        {
            await WaitForSignalAsync(opening.Task, "opening");
            watch.Advance(TimeSpan.FromMinutes(1));

            await WaitForSignalAsync(run, "watch returned");
            (await run).ShouldBe(4, "the watch must return while the lock open is still stalled");
            watch.Requests.ShouldBeEmpty();
            File.Exists(watch.StatePath).ShouldBeFalse();
            watch.Lines.ShouldBe(["ERROR watch timeout expired pollErrors=0"]);
        }
        finally
        {
            release.SetResult();
            await run;
        }
    }

    [Test]
    public async Task Disposes_a_lock_acquired_by_a_worker_after_watch_timeout()
    {
        using var watch = new Watch();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable CompleteLateOpen(string path, CancellationToken _)
        {
            // Simulate a native open already in progress when cancellation arrives.
            opening.SetResult();
            release.Task.GetAwaiter().GetResult();
            return new ObservedLock(DelegateWatch.OpenLockHandle(path, CancellationToken.None), disposed);
        }

        var run = Task.Run(() => watch.RunWithLockOpen(CompleteLateOpen, _ => Detail(First, "Succeeded"), First, "--timeout-minutes", "1"));
        try
        {
            await WaitForSignalAsync(opening.Task, "opening");
            watch.Advance(TimeSpan.FromMinutes(1));

            (await WaitForSignalAsync(run, "watch returned")).ShouldBe(4);
            disposed.Task.IsCompleted.ShouldBeFalse();
            watch.Requests.ShouldBeEmpty();
            File.Exists(watch.StatePath).ShouldBeFalse();
            File.Exists(watch.StatePath + ".lock").ShouldBeFalse();
        }
        finally
        {
            release.SetResult();
            await run;
            if (opening.Task.IsCompletedSuccessfully)
                await WaitForSignalAsync(disposed.Task, "lock disposed");
        }

        File.Exists(watch.StatePath + ".lock").ShouldBeTrue();
        watch.Run(_ => Detail(First, "Succeeded"), First).ShouldBe(0);
        watch.Requests.ShouldBe([First]);
    }

    [Test]
    [Arguments("--ids-file")]
    [Arguments("--state-file")]
    public async Task Hundred_day_deadline_cancels_a_stalled_input_read(string flag)
    {
        using var watch = new Watch();
        using var release = new CancellationTokenSource();
        var reading = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishedReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var path = flag == "--ids-file" ? watch.PathOf("ids.txt") : watch.StatePath;
        File.WriteAllText(path, First);

        async Task<string> Stall(StreamReader reader, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(release.Token, token);
            using var registration = token.Register(() => canceled.TrySetResult());
            reading.SetResult(token);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
                return await reader.ReadToEndAsync(token);
            }
            finally
            {
                reader.Dispose();
                finishedReading.SetResult();
            }
        }

        string[] args = flag == "--ids-file"
            ? [First, flag, path, "--timeout-minutes", "144000"]
            : [First, "--timeout-minutes", "144000"];
        var run = Task.Run(() => watch.RunWithRead(Stall, _ => Detail(First, "Succeeded"), args));
        try
        {
            var readOrExit = await WaitForSignalAsync(Task.WhenAny(reading.Task, run), "stalled read or watch exit");
            readOrExit.ShouldBeSameAs(reading.Task, watch.Error + string.Join("\n", watch.Lines));
            var token = await reading.Task;
            token.CanBeCanceled.ShouldBeTrue("a finite 100-day watch must pass cancellation to the read");
            watch.Advance(TimeSpan.FromDays(50));
            token.IsCancellationRequested.ShouldBeFalse("the watch still has 50 days left");
            watch.Advance(TimeSpan.FromDays(50));

            (await WaitForSignalAsync(run, "watch returned")).ShouldBe(4);
            await WaitForSignalAsync(canceled.Task, "read canceled");
            watch.Requests.ShouldBeEmpty();
            watch.Lines.ShouldBe(["ERROR watch timeout expired pollErrors=0"]);
        }
        finally
        {
            release.Cancel();
            await run;
            if (reading.Task.IsCompletedSuccessfully)
                await WaitForSignalAsync(finishedReading.Task, "stalled read finished");
        }
    }

    [Test]
    public void Refuses_a_fifo_replaced_at_lock_open()
    {
        if (!OperatingSystem.IsLinux())
            Skip.Test("The FIFO lock witness requires Linux mkfifo.");

        using var watch = new Watch();
        var lockPath = watch.StatePath + ".lock";
        var fifo = watch.PathOf("lock.fifo");
        File.WriteAllText(lockPath, "");
        File.Exists(lockPath).ShouldBeTrue();
        MkFifo(fifo, 0x180).ShouldBe(0, "mkfifo must create a private FIFO");
        IDisposable ReplaceThenOpen(string path, CancellationToken token)
        {
            File.Move(fifo, lockPath, overwrite: true);
            return DelegateWatch.OpenLockHandle(path, token);
        }

        watch.RunWithLockOpen(ReplaceThenOpen, _ => Detail(First, "Succeeded"), First).ShouldBe(5);
        watch.Requests.ShouldBeEmpty();
        File.Exists(watch.StatePath).ShouldBeFalse();
        watch.Lines.ShouldHaveSingleItem().ShouldContain("regular files");
    }

    [Test]
    [Arguments("--ids-file", 2, false)]
    [Arguments("--state-file", 5, false)]
    [Arguments("--state-file", 5, true)]
    public async Task Refuses_a_fifo_while_its_writer_is_still_open(string flag, int expectedExit, bool replaceAtLockOpen)
    {
        if (!OperatingSystem.IsLinux())
            Skip.Test("The FIFO input witness requires Linux mkfifo.");

        using var watch = new Watch();
        // The known state path lets the state case exercise the ordinary lock and load path.
        var fifo = flag == "--state-file" && !replaceAtLockOpen ? watch.StatePath : watch.PathOf("input.fifo");
        MkFifo(fifo, 0x180).ShouldBe(0, "mkfifo must create a private FIFO");
        using var writer = File.Open(fifo, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Func<string, CancellationToken, IDisposable>? openLock = null;
        if (replaceAtLockOpen)
        {
            File.WriteAllText(watch.StatePath, "{}");
            // Replace the original regular state before watch reads it.
            openLock = (path, token) =>
            {
                File.Move(fifo, watch.StatePath, overwrite: true);
                return DelegateWatch.OpenLockHandle(path, token);
            };
        }
        var args = flag == "--state-file"
            ? new[] { First, "--timeout-minutes", "1" }
            : new[] { flag, fifo, "--timeout-minutes", "1" };
        var run = Task.Run(() => watch.RunWithLockOpen(openLock, _ => Detail(First, "Succeeded"), args));
        try
        {
            var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)));
            ReferenceEquals(finished, run).ShouldBeTrue(flag + " blocked on an open FIFO (replaceAtLockOpen=" + replaceAtLockOpen + ")");
            (await run).ShouldBe(expectedExit);
            watch.Requests.ShouldBeEmpty();
            (watch.Error + string.Join("\n", watch.Lines)).ShouldContain("regular file");
        }
        finally
        {
            writer.Dispose();
            await run;
        }
    }

    // CARD-2737: the product deadline stays on the fake clock. These waits are for in-process signals.
    // The 5 s bound expired on Windows (four cases in the same second) because the class starved the thread
    // pool: each synchronous case blocks a pool thread in DelegateWatch.RunFileOperation while its file read
    // and these signals need another worker. With the pool fixed at 16 workers the class finished nothing in
    // 300 s. NotInParallel on the class removes the starvation, so the 5 s hang bound stays; the time is printed.
    private static readonly TimeSpan WatchScheduleBound = TimeSpan.FromSeconds(5);

    private static async Task WaitForSignalAsync(Task signal, string name) =>
        await WaitForSignalAsync(Signal(signal), name);

    private static async Task<T> WaitForSignalAsync<T>(Task<T> signal, string name)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var result = await signal.WaitAsync(WatchScheduleBound);
            Console.WriteLine($"C2737 {name} ms={watch.ElapsedMilliseconds}");
            return result;
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"C2737 {name} did not complete within {WatchScheduleBound.TotalSeconds:0} s (ms={watch.ElapsedMilliseconds})");
        }
    }

    private static async Task<int> Signal(Task signal)
    {
        await signal;
        return 0;
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MkFifo(string path, uint mode);

    private sealed class ObservedLock(IDisposable handle, TaskCompletionSource disposed) : IDisposable
    {
        public void Dispose()
        {
            handle.Dispose();
            disposed.SetResult();
        }
    }

    private sealed class RecordingWriter : StringWriter
    {
        public int Flushes { get; private set; }
        public override void Flush() => Flushes++;
    }

    private sealed class Watch(string stateDirectory = "") : IDisposable
    {
        private readonly NightlyFixture _fixture = NightlyFixture.Create("delegate-watch");
        private readonly FakeTimeProvider _clock = new(NightlyFixture.DefaultNow);
        private readonly RecordingWriter _output = new();
        private readonly StringWriter _error = new();

        public List<string> Requests { get; } = [];
        public List<TimeSpan> Delays { get; } = [];
        public Action<TimeSpan>? OnDelay { get; set; }
        public string[] Lines => _output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        public string Error => _error.ToString();
        public int Flushes => _output.Flushes;
        public string StatePath => PathOf(Path.Combine(stateDirectory, "watch.json"));
        public string PathOf(string name) => _fixture.PathOf(name);
        public void Advance(TimeSpan interval) => _clock.Advance(interval);

        public Dictionary<string, string> SavedStates()
        {
            using var json = JsonDocument.Parse(File.ReadAllText(StatePath));
            return json.RootElement.GetProperty("tasks").Deserialize<Dictionary<string, string>>()!;
        }

        public int Run(Func<string, NightlyReportHttpResponse> respond, params string[] args) =>
            Run(respond, args, null, null);

        public int RunWithLockOpen(Func<string, CancellationToken, IDisposable>? openLock,
            Func<string, NightlyReportHttpResponse> respond, params string[] args) =>
            Run(respond, args, null, openLock);

        public int RunWithRead(Func<StreamReader, CancellationToken, Task<string>> read,
            Func<string, NightlyReportHttpResponse> respond, params string[] args) =>
            Run(respond, args, read, null);

        private int Run(Func<string, NightlyReportHttpResponse> respond, string[] args,
            Func<StreamReader, CancellationToken, Task<string>>? read, Func<string, CancellationToken, IDisposable>? openLock)
        {
            Requests.Clear();
            Delays.Clear();
            _output.GetStringBuilder().Clear();
            _error.GetStringBuilder().Clear();
            var env = new DelegateCliEnvironment { Api = "http://delegate.test", WorkingDirectory = _fixture.Root };
            var host = new NightlyHost
            {
                Clock = _clock,
                Sleep = delay =>
                {
                    Delays.Add(delay);
                    _clock.Advance(delay);
                    OnDelay?.Invoke(delay);
                },
                Git = new FakeGit().Run, Launcher = new RecordingLauncher(),
                Processes = new FakeProcessTable(), Probe = new FakeHostProbe(), Out = _output, Error = _error,
                Trace = TextWriter.Null,
            };
            NightlyReportHttp http = (method, url, headers, body) =>
            {
                const string prefix = "http://delegate.test/api/agent-tasks/";
                const string suffix = "/watch";
                method.ShouldBe("GET");
                body.ShouldBeNull();
                url.ShouldStartWith(prefix);
                url.ShouldEndWith(suffix);
                var id = url[prefix.Length..^suffix.Length];
                Requests.Add(id);
                return respond(id);
            };
            try
            {
                var options = DelegateCliOptions.Parse(["watch", "--state-file", StatePath, .. args], env);
                var files = new FileSystem();
                if (read != null || openLock != null)
                    return new DelegateWatch(options, host, files, (method, url, headers, body, _) => http(method, url, headers, body),
                        new Dictionary<string, string>(), read, openLock).Run(_clock.GetTimestamp());
                return DelegateCli.Run(options, host, files, http, http, null!);
            }
            catch (NightlyUsageException error)
            {
                _error.WriteLine(error.Message);
                return 2;
            }
        }

        public void Dispose()
        {
            _output.Dispose();
            _error.Dispose();
            _fixture.Dispose();
        }
    }
}
