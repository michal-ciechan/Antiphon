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
        var files = new OnFirstStreamAccessFileSystem(() =>
        {
            opening.SetResult();
            release.Task.GetAwaiter().GetResult();
        });
        var run = Task.Run(() => watch.Run(files, _ => Detail(First, "Succeeded"), First, "--timeout-minutes", "1"));
        try
        {
            await opening.Task.WaitAsync(TimeSpan.FromSeconds(5));
            watch.Advance(TimeSpan.FromMinutes(1));

            var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5)));
            finished.ShouldBeSameAs(run, "the watch must return while the lock open is still stalled");
            (await run).ShouldBe(4);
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
            var readOrExit = await Task.WhenAny(reading.Task, run).WaitAsync(TimeSpan.FromSeconds(5));
            readOrExit.ShouldBeSameAs(reading.Task, watch.Error + string.Join("\n", watch.Lines));
            var token = await reading.Task;
            token.CanBeCanceled.ShouldBeTrue("a finite 100-day watch must pass cancellation to the read");
            watch.Advance(TimeSpan.FromDays(50));
            token.IsCancellationRequested.ShouldBeFalse("the watch still has 50 days left");
            watch.Advance(TimeSpan.FromDays(50));

            (await run.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(4);
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            watch.Requests.ShouldBeEmpty();
            watch.Lines.ShouldBe(["ERROR watch timeout expired pollErrors=0"]);
        }
        finally
        {
            release.Cancel();
            await run;
            if (reading.Task.IsCompletedSuccessfully)
                await finishedReading.Task.WaitAsync(TimeSpan.FromSeconds(5));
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
        var files = new OnFirstStreamAccessFileSystem(() => File.Move(fifo, lockPath, overwrite: true));

        watch.Run(files, _ => Detail(First, "Succeeded"), First).ShouldBe(5);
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
        IFileSystem files = new FileSystem();
        if (replaceAtLockOpen)
        {
            File.WriteAllText(watch.StatePath, "{}");
            // Replace the original regular state exactly when watch opens its lock, after the
            // old pathname check and before either implementation would read the state.
            files = new OnFirstStreamAccessFileSystem(() => File.Move(fifo, watch.StatePath, overwrite: true));
        }
        var args = flag == "--state-file"
            ? new[] { First, "--timeout-minutes", "1" }
            : new[] { flag, fifo, "--timeout-minutes", "1" };
        var run = Task.Run(() => watch.Run(files, _ => Detail(First, "Succeeded"), args));
        try
        {
            var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(2)));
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

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MkFifo(string path, uint mode);

    private sealed class OnFirstStreamAccessFileSystem(Action beforeAccess) : FileSystem
    {
        private Action? _beforeAccess = beforeAccess;

        public override IFileStreamFactory FileStream
        {
            get
            {
                Interlocked.Exchange(ref _beforeAccess, null)?.Invoke();
                return base.FileStream;
            }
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
            Run(new FileSystem(), respond, args);

        public int Run(IFileSystem files, Func<string, NightlyReportHttpResponse> respond, params string[] args) =>
            Run(files, respond, null, args);

        public int RunWithRead(Func<StreamReader, CancellationToken, Task<string>> read,
            Func<string, NightlyReportHttpResponse> respond, params string[] args) =>
            Run(new FileSystem(), respond, read, args);

        private int Run(IFileSystem files, Func<string, NightlyReportHttpResponse> respond,
            Func<StreamReader, CancellationToken, Task<string>>? read, string[] args)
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
                if (read != null)
                    return new DelegateWatch(options, host, files, (method, url, headers, body, _) => http(method, url, headers, body),
                        new Dictionary<string, string>(), read).Run(_clock.GetTimestamp());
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
