using System.Diagnostics;
using System.Globalization;
using Antiphon.Checkpoints;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// CARD-0774: a row's grandchild that left the process tree (setsid, <c>nohup &amp;</c>) keeps the inherited output pipe
/// open. The row waited for it: until it ended by itself, or until ten seconds after the time limit, and it lived on.
/// Real processes, because the reparenting, the pipe and the ownership proof are the kernel's. Windows has its job object.
/// </summary>
[NativeLinuxOnly("A job object holds a Windows row together; TimeoutProcessContractTests covers it.", RunsOnMacOs = true)]
[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class HeldPipeProcessContractTests : CheckpointTestBase
{
    // Far below the holders' 60 s and above the seconds the driver takes on a busy host.
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(20);

    // macOS has no setsid utility.
    private const string Detach = """
        detach() { if command -v setsid >/dev/null; then setsid "$@"; else perl -e 'use POSIX; setsid(); exec @ARGV' "$@"; fi; }
        """;

    [Test]
    [Timeout(120_000)]
    public async Task an_ended_command_does_not_wait_for_a_detached_grandchild(CancellationToken cancellationToken)
    {
        var dir = TempDir();
        await using var holder = new Holder(dir);
        var notes = new List<string>();
        var clock = Stopwatch.StartNew();
        var result = await new ProcessDriver().RunAsync(Shell(dir, Detach + $"""

            echo before; printf unfinished
            (detach sh -c 'echo $$ > {holder.File}; exec sleep 60.774' &)
            while [ ! -s {holder.File} ]; do sleep 0.05; done
            exit 3
            """) with { OnPipeHeld = notes.Add }, cancellationToken);

        clock.Elapsed.ShouldBeLessThan(Prompt);
        result.ExitCode.ShouldBe(3, "the command's own exit code is the row's");
        result.Stdout.ReplaceLineEndings("\n").ShouldBe("before\nunfinished\n");
        var pid = holder.Pid;
        // A shell that waits for the grandchild may hold the pipe as well.
        var note = notes.ShouldHaveSingleItem();
        note.ShouldStartWith("output pipe held by pid=");
        note.ShouldContain($"pid={pid} name=sleep ended");
        note.ShouldNotContain("60.774", Case.Sensitive, "a command line can hold a secret");
        holder.Lives().ShouldBeFalse();
        (await File.ReadAllTextAsync(Path.Combine(dir, "console.log"), cancellationToken)).ShouldContain($"pid={pid} name=sleep ended");
    }

    [Test]
    [Timeout(120_000)]
    public async Task a_row_at_its_limit_ends_its_detached_grandchild_and_says_so(CancellationToken cancellationToken)
    {
        var dir = TempDir();
        await using var holder = new Holder(dir);
        await using var silent = new Holder(dir, "silent");
        var script = Path.Combine(dir, "row.sh");
        // The second one holds no pipe, so only its environment tells whose it is. macOS hides that of its own sleep.
        await File.WriteAllTextAsync(script, Detach + $"""

            echo before
            (nohup sh -c 'echo $$ > {holder.File}; exec sleep 60.774' &)
            {(OperatingSystem.IsLinux() ? $"(exec >/dev/null 2>&1; detach sh -c 'echo $$ > {silent.File}; exec sleep 60.774' &)" : "")}
            sleep 60.774
            """, cancellationToken);
        var output = new StringWriter();
        var clock = Stopwatch.StartNew();
        var time = new FakeTimeProvider();
        var deadline = TimeSpan.FromSeconds(4);
        var run = new RowRunner(new ProcessDriver(), new RuntimePlatform(), time).RunAsync(new RowRequest
        {
            Name = "CP-held", Command = "sh " + script, WorkingDirectory = dir, ResultsDirectory = Path.Combine(dir, "rows"),
            Deadline = deadline,
        }, output, cancellationToken);
        while (!holder.Lives() || OperatingSystem.IsLinux() && !silent.Lives())
            await Task.Delay(50, cancellationToken);
        time.Advance(deadline);
        var result = await run.WaitAsync(Prompt, cancellationToken);

        clock.Elapsed.ShouldBeLessThan(Prompt);
        result.TimedOut.ShouldBeTrue();
        result.ExitCode.ShouldBe(ExitCodes.Timeout);
        var note = $"CHECKPOINT-PIPE CP-held output pipe held by pid={holder.Pid} name=sleep ended";
        result.JournalDiagnostic.ShouldBe(note, "the row's own children were still in its tree and are not news");
        output.ToString().ShouldContain(note);
        (await File.ReadAllTextAsync(Path.Combine(dir, "rows", "console.log"), cancellationToken)).ShouldStartWith("before");
        holder.Lives().ShouldBeFalse();
        if (OperatingSystem.IsLinux()) silent.Lives().ShouldBeFalse("it belongs to the row although it holds no pipe");
    }

    [Test]
    [Timeout(120_000)]
    public async Task a_holder_without_proof_is_named_and_left_running(CancellationToken cancellationToken)
    {
        var dir = TempDir();
        await using var holder = new Holder(dir);
        var notes = new List<string>();
        var clock = Stopwatch.StartNew();
        // No environment, and the pipe is not its stdout or stderr: nothing says that it is the row's.
        var result = await new ProcessDriver().RunAsync(Shell(dir, $"""
            echo before
            (env -i /bin/sh -c 'echo $$ > {holder.File}; exec /bin/sleep 60.774 3>&1 >/dev/null 2>&1' &)
            while [ ! -s {holder.File} ]; do sleep 0.05; done
            """) with { OnPipeHeld = notes.Add }, cancellationToken);

        clock.Elapsed.ShouldBeLessThan(Prompt);
        result.ExitCode.ShouldBe(0);
        result.Stdout.ShouldContain("before");
        notes.ShouldBe([$"output pipe held by pid={holder.Pid} name=sleep left running (not proven to be this row's)"]);
        holder.Lives().ShouldBeTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(120_000)]
    public async Task a_shared_build_server_is_left_running(bool atLimit, CancellationToken cancellationToken)
    {
        var dir = TempDir();
        await using var server = new Holder(dir, processName: "bash");
        // What the server runs inherited the marker of the row that started the server, and may be another row's work.
        await using var work = new Holder(dir, "work");
        var script = Path.Combine(dir, "server.sh");
        await File.WriteAllTextAsync(script, $"""
            bash -c 'echo $$ > {work.File}; exec sleep 60.774' >/dev/null 2>&1 &
            while [ ! -s {work.File} ]; do sleep 0.05; done
            echo $$ > {server.File}
            wait
            """, cancellationToken);
        var notes = new List<string>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // In the row's own tree at the limit, and with its pipe and marker: still the server of other rows' builds.
        var run = new ProcessDriver().RunAsync(Shell(dir, $"""
            bash -c 'exec -a /sdk/VBCSCompiler bash {script}' &
            while [ ! -s {server.File} ]; do sleep 0.05; done
            {(atLimit ? "sleep 60.774" : "")}
            """) with { OnPipeHeld = notes.Add }, limit.Token);
        if (atLimit)
        {
            while (!server.Lives() || !work.Lives()) await Task.Delay(50, cancellationToken);
            limit.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => run.WaitAsync(Prompt, cancellationToken));
        }
        else (await run.WaitAsync(Prompt, cancellationToken)).ExitCode.ShouldBe(0);

        notes.ShouldBe([$"output pipe held by pid={server.Pid} name=bash left running (shared build server)"]);
        server.Lives().ShouldBeTrue();
        work.Lives().ShouldBeTrue();
    }

    [Test]
    [Timeout(120_000)]
    public async Task ending_one_row_leaves_the_rows_beside_it(CancellationToken cancellationToken)
    {
        var dir = TempDir();
        await using var holder = new Holder(dir);
        await using var other = new Holder(dir, "other");
        var driver = new ProcessDriver();
        var release = Path.Combine(dir, "release");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var beside = driver.RunAsync(Shell(dir, Detach + $"""

            (exec >/dev/null 2>&1; detach sh -c 'echo $$ > {other.File}; exec sleep 60.774' &)
            while [ ! -e {release} ]; do sleep 0.05; done; echo finished
            """) with { LogPath = null }, stop.Token);
        try
        {
            while (!other.Started) await Task.Delay(50, cancellationToken);
            await driver.RunAsync(Shell(dir, Detach + $"""

                (detach sh -c 'echo $$ > {holder.File}; exec sleep 60.774' &)
                while [ ! -s {holder.File} ]; do sleep 0.05; done
                """), cancellationToken);
            holder.Lives().ShouldBeFalse();
            other.Lives().ShouldBeTrue();
            await File.WriteAllTextAsync(release, "", cancellationToken);
            var result = await beside.WaitAsync(Prompt, cancellationToken);
            (result.ExitCode, result.Stdout.Trim()).ShouldBe((0, "finished"));
            other.Lives().ShouldBeTrue("a clean end with a closed pipe ends nothing");
        }
        finally
        {
            stop.Cancel();
            await ((Task)beside).WaitAsync(Prompt, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task a_reused_pid_is_not_killed(CancellationToken cancellationToken)
    {
        using var sleeper = Process.Start(new ProcessStartInfo("sleep", "60.774"))!;
        RegisterCheckpointChild(sleeper);
        try
        {
            var table = UnixRowProcessTable.Current;
            var process = table.List("none").Single(item => item.Pid == sleeper.Id);
            process.Marked.ShouldBeFalse();
            table.Kill(process with { Token = process.Token - 1 });
            await Task.Delay(300, cancellationToken);
            table.Lives(process).ShouldBeTrue();
            table.Kill(process);
            await sleeper.WaitForExitAsync(cancellationToken).WaitAsync(Prompt, cancellationToken);
            table.Lives(process).ShouldBeFalse();
        }
        finally { if (!sleeper.HasExited) sleeper.Kill(); }
    }

    // The pipe still holds the output of an ended command that this tool hands over slowly. That is not a held pipe.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(120_000)]
    public async Task a_slow_reader_gets_every_line(bool held, CancellationToken cancellationToken)
    {
        var dir = TempDir();
        await using var holder = new Holder(dir);
        await using var silent = new Holder(dir, "silent");
        var notes = new List<string>();
        var request = Shell(dir, Detach + $"""

            (exec >/dev/null 2>&1; detach sh -c 'echo $$ > {silent.File}; exec sleep 60.774' &)
            {(held ? $"(nohup sh -c 'echo $$ > {holder.File}; exec sleep 60.774' &)" : $"echo 0 > {holder.File}")}
            while [ ! -s {silent.File} ] || [ ! -s {holder.File} ]; do sleep 0.05; done
            i=0; while [ $i -lt 1500 ]; do echo "line $i"; i=$((i+1)); done
            exit 7
            """) with { OnOutput = _ => Thread.Sleep(6), OnPipeHeld = notes.Add };
        var result = await new ProcessDriver().RunAsync(request, cancellationToken);

        result.ExitCode.ShouldBe(7);
        result.Stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .ShouldBe(Enumerable.Range(0, 1500).Select(i => "line " + i));
        if (held)
        {
            notes.ShouldHaveSingleItem().ShouldContain($"pid={holder.Pid} name=sleep ended");
            holder.Lives().ShouldBeFalse();
        }
        else
        {
            notes.ShouldBeEmpty("nobody held the pipe");
            silent.Lives().ShouldBeTrue("nobody held the pipe, so nothing is ended");
        }
    }

    // A setuid program, or another user's: /proc shows neither its marker nor its pipe. It goes on printing, now and then
    // or faster than the reader takes it, and what the command itself wrote still arrives in full.
    [Test]
    [Arguments("echo tick; sleep 0.3")]
    [Arguments("echo tick ........................................................................................................")]
    [Timeout(120_000)]
    public async Task a_writer_that_cannot_be_seen_does_not_keep_the_row_open(string step, CancellationToken cancellationToken)
    {
        var dir = TempDir();
        await using var writer = new Holder(dir, processName: OperatingSystem.IsMacOS() ? "bash" : "sh");
        var notes = new List<string>();
        var clock = Stopwatch.StartNew();
        var result = await new ProcessDriver(new Blind()).RunAsync(Shell(dir, $"""
            i=0; while [ $i -lt 1500 ]; do echo "line $i"; i=$((i+1)); done
            (sh -c 'echo $$ > {writer.File}; while :; do {step}; done' &)
            while [ ! -s {writer.File} ]; do sleep 0.05; done
            exit 4
            """) with { OnOutput = _ => Thread.Sleep(1), OnPipeHeld = notes.Add }, cancellationToken).WaitAsync(Prompt, cancellationToken);

        clock.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(9), "nobody can say yet that the output has ended");
        result.ExitCode.ShouldBe(4);
        var lines = result.Stdout.ReplaceLineEndings("\n").Split('\n');
        lines.Where(line => line.StartsWith("line ", StringComparison.Ordinal)).ShouldBe(Enumerable.Range(0, 1500).Select(i => "line " + i));
        lines.ShouldContain(line => line.StartsWith("tick", StringComparison.Ordinal));
        notes.ShouldBe(["output pipe held by a process this user cannot see"]);
        writer.Lives().ShouldBeTrue();
    }

    // The post-kill drain can reach its bound before the pipe handover finishes.
    [Test]
    [Timeout(60_000)]
    public async Task a_writer_that_cannot_be_seen_is_named_at_the_limit_too(CancellationToken cancellationToken)
    {
        var dir = TempDir();
        await using var writer = new Holder(dir);
        var notes = new List<string>();
        var table = new Blind();
        var clock = new ExpiringDrainClock();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var run = new ProcessDriver(table) { KillDrainClock = clock }.RunAsync(Shell(dir, $"""
            (sh -c 'echo $$ > {writer.File}; exec sleep 60.774' &)
            while [ ! -s {writer.File} ]; do sleep 0.05; done
            """) with { OnPipeHeld = notes.Add }, limit.Token);
        try
        {
            while (!(table.Handle.HasExited && writer.Lives()))
                await Task.Delay(50, cancellationToken);
        }
        finally
        {
            limit.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => run.WaitAsync(Prompt));
        }

        clock.Bound.ShouldBe(TimeSpan.FromSeconds(10));
        notes.ShouldBe(["output pipe held by a process this user cannot see"]);
        writer.Lives().ShouldBeTrue();
    }

    private sealed class ExpiringDrainClock : FakeTimeProvider
    {
        public TimeSpan Bound { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Bound = dueTime;
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Advance(dueTime);
            return timer;
        }
    }

    // The writer went on after the command and is gone too: the rest is in the pipe and ends by itself.
    [Test]
    [Timeout(120_000)]
    public async Task a_slow_reader_gets_everything_from_a_writer_that_is_gone(CancellationToken cancellationToken)
    {
        var dir = TempDir();
        var notes = new List<string>();
        var result = await new ProcessDriver(new Blind()).RunAsync(Shell(dir, """
            (sh -c 'i=0; while [ $i -lt 12000 ]; do echo "line $i"; i=$((i+1)); done' &)
            exit 4
            """) with { OnOutput = _ => Thread.Sleep(2), OnPipeHeld = notes.Add }, cancellationToken);

        result.ExitCode.ShouldBe(4);
        result.Stdout.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').ShouldBe(Enumerable.Range(0, 12_000).Select(i => "line " + i));
        notes.ShouldBeEmpty();
    }

    // The table of a tool that may look at nobody.
    private sealed class Blind : UnixRowProcessTable, IProcessHandleFactory
    {
        public UnixRowProcessHandle Handle { get; private set; } = null!;
        public IProcessHandle Create(ProcessStartInfo startInfo) => Handle = new UnixRowProcessHandle(startInfo, this);
        internal override string? PipeRead(int descriptor) => Current.PipeRead(descriptor);
        internal override IReadOnlyList<int> Writes(int pid, IReadOnlyCollection<string> pipes) => [];
        protected override IEnumerable<int> Pids() => [];
        protected override (int Parent, long Token, bool Alive, string Name)? Stat(int pid) => null;
        protected override (IReadOnlyList<string> Arguments, IReadOnlyList<string>? Environment) Strings(int pid) => ([], null);
    }

    // The starter is gone, its pipe is closed, and the executor goes on in a session of its own.
    [Test]
    [Timeout(60_000)]
    public async Task a_detached_executor_outlives_its_starter(CancellationToken cancellationToken)
    {
        var dir = TempDir();
        var done = Path.Combine(dir, "done");
        using var starter = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(DetachedLauncher).Assembly.Location, "smoke-detach", done },
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = dir,
        })!;
        RegisterCheckpointChild(starter);
        try
        {
            var error = starter.StandardError.ReadToEndAsync(cancellationToken);
            var line = await starter.StandardOutput.ReadLineAsync(cancellationToken).AsTask().WaitAsync(Prompt, cancellationToken);
            if (line is null) throw new InvalidOperationException("no executor: " + await error.WaitAsync(Prompt, cancellationToken));
            var executor = int.Parse(line["executor=".Length..], CultureInfo.InvariantCulture);
            getsid(executor).ShouldBe(executor);
            File.Exists(done).ShouldBeFalse("the executor writes a second after its start");
            starter.Kill();
            (await starter.StandardOutput.ReadToEndAsync(cancellationToken).WaitAsync(Prompt, cancellationToken)).ShouldBeEmpty();
            for (var wait = Stopwatch.StartNew(); !File.Exists(done) && wait.Elapsed < Prompt;) await Task.Delay(50, cancellationToken);
            (await File.ReadAllTextAsync(done, cancellationToken)).ShouldBe("ok\n");
        }
        finally { if (!starter.HasExited) starter.Kill(); }
    }

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int getsid(int pid);

    // 4096 bytes in one write, one of them the first half of a character: the runtime's text reader asks for more bytes
    // before it hands over the block.
    [Test]
    [Timeout(60_000)]
    public async Task a_full_block_with_a_wide_character_is_shown_at_once(CancellationToken cancellationToken)
    {
        var dir = TempDir();
        var shown = Path.Combine(dir, "shown");
        var request = Shell(dir, $$"""
            perl -e 'syswrite STDOUT, ("\xc3\xa9" x 2047) . "x\n"'
            i=0; while [ ! -e {{shown}} ] && [ $i -lt 300 ]; do sleep 0.05; i=$((i+1)); done; [ -e {{shown}} ]
            """) with { OnOutput = _ => File.WriteAllText(shown, "") };
        var result = await new ProcessDriver().RunAsync(request, cancellationToken);
        result.ExitCode.ShouldBe(0, "the line arrived only when the command had ended");
        result.Stdout.TrimEnd().ShouldBe(new string('\u00e9', 2047) + "x");
    }

    [Test]
    [Timeout(60_000)]
    public async Task a_canceled_row_names_every_process_it_ended(CancellationToken cancellationToken)
    {
        var dir = TempDir();
        await using var child = new Holder(dir);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var notes = new List<string>();
        var run = new ProcessDriver().RunAsync(Shell(dir, $"""
            sh -c 'echo $$ > {child.File}; exec sleep 60.774' &
            wait
            """) with { OnPipeHeld = notes.Add }, cancel.Token);
        while (!child.Lives()) await Task.Delay(50, cancellationToken);
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => run.WaitAsync(Prompt, cancellationToken));
        child.Lives().ShouldBeFalse();
        notes.ShouldBeEmpty("it was where it belonged");
        var log = await File.ReadAllTextAsync(Path.Combine(dir, "console.log"), cancellationToken);
        log.ShouldContain("processes ended with the row: ");
        log.ShouldContain($"pid={child.Pid} name=sleep ended");
        log.ShouldNotContain("60.774", Case.Sensitive, "a command line can hold a secret");
    }

    // A full disk: nobody reads the pipe any more, so the command would block in its next write until the row's limit.
    [Test]
    [Timeout(60_000)]
    public async Task output_that_cannot_be_written_ends_the_row_at_once(CancellationToken cancellationToken)
    {
        var dir = TempDir();
        await using var command = new Holder(dir, processName: "yes");
        var notes = new List<string>();
        var result = await new ProcessDriver().RunAsync(Shell(dir, $"echo $$ > {command.File}; exec yes") with
        {
            LogPath = null,
            OnOutput = _ => { if (command.Lives()) throw new IOException("No space left on device"); },
            OnPipeHeld = notes.Add,
        }, cancellationToken).WaitAsync(Prompt, cancellationToken);
        result.ExitCode.ShouldBe(ExitCodes.Invalid);
        result.Stderr.ShouldContain("output could not be written: IOException: No space left on device");
        notes.ShouldHaveSingleItem().ShouldStartWith("output could not be written");
        command.Lives().ShouldBeFalse();
    }

    [Test]
    [Timeout(60_000)]
    public async Task a_chatty_command_loses_no_line(CancellationToken cancellationToken)
    {
        var result = await new ProcessDriver().RunAsync(Shell(TempDir(), """
            i=0; while [ $i -lt 40000 ]; do echo "out $i"; echo "err $i" >&2; i=$((i+1)); done
            printf 'a\r\nb\n\nlast'
            """), cancellationToken);
        var lines = result.Stdout.ReplaceLineEndings("\n").Split('\n');
        lines.Length.ShouldBe(40_005);
        lines[39_999].ShouldBe("out 39999");
        lines[40_000..].ShouldBe(["a", "b", "", "last", ""]);
        result.Stderr.ReplaceLineEndings("\n").Split('\n').Length.ShouldBe(40_001);
    }

    private static DriverRequest Shell(string dir, string script) =>
        new("/bin/sh", ["-c", script], dir, Path.Combine(dir, "console.log"));

    // A sleeper this test started through a row. Its own start token says that the pid is still it.
    private sealed class Holder(string dir, string name = "holder", string processName = "sleep") : IAsyncDisposable
    {
        private UnixRowProcess? _process;

        public string File { get; } = Path.Combine(dir, name + ".pid");
        public bool Started => System.IO.File.Exists(File) && new FileInfo(File).Length > 0;
        public int Pid => int.Parse(System.IO.File.ReadAllText(File), CultureInfo.InvariantCulture);

        public bool Lives()
        {
            if (!Started) return false;
            _process ??= UnixRowProcessTable.Current.List("none").SingleOrDefault(item => item.Pid == Pid && item.Name == processName);
            return _process is not null && UnixRowProcessTable.Current.Lives(_process);
        }

        public ValueTask DisposeAsync()
        {
            if (Started && Lives()) UnixRowProcessTable.Current.Kill(_process!);
            return ValueTask.CompletedTask;
        }
    }
}
