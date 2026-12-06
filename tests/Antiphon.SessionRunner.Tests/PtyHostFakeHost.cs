using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.PtyHost.Client;
using Antiphon.PtyHost.Protocol;
using Antiphon.TestSupport;
using Shouldly;
using static Antiphon.TestSupport.FixturePublicationProtocol;

namespace Antiphon.SessionRunner.Tests;

/// <summary>Owns the fixture generation admitted by the real fake-host intermediary.</summary>
[SupportedOSPlatform("linux")]
internal sealed class PtyHostFakeHost : IAsyncDisposable
{
    internal enum Cut { None, BeforeAdmission, BeforeCommit, BeforeStdout, AfterStdout, BeforeStopAck }
    internal enum PublisherFailure { None, BeforeStdout, AfterStdout }

    private const string NativeHost = "fakePtyHost.exe";
    private readonly FixtureHolderConnection _holder = new();
    private readonly string _controlName = "antiphon-fake-launch-" + Guid.NewGuid().ToString("N");
    private readonly NamedPipeServerStream _control;
    private readonly CancellationTokenSource _dispose = new();
    private readonly TaskCompletionSource<OwnedFixtureProcess> _admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _atCut = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Cut _cut;
    private readonly Task _drive;
    private Process? _directLauncher;
    private LauncherReads? _launcherReads;
    private string? _launcherEntries;

    private sealed record LauncherReads(Task<string?> PidLine, Task<int> ExitCode);

    public string Marker { get; }
    public int LauncherStarts
    {
        get
        {
            var entries = _launcherEntries ?? throw new InvalidOperationException("The launcher source was not written.");
            try { return File.ReadLines(entries).Count(); }
            catch (FileNotFoundException) { return 0; }
        }
    }
    public bool Admitted => _admitted.Task.IsCompletedSuccessfully;
    public LeafObservation? Child { get; private set; }
    public Task<string?> DirectPidLine => Volatile.Read(ref _launcherReads)?.PidLine
        ?? throw new InvalidOperationException("The direct launcher has no stdout reader.");

    public PtyHostFakeHost(string markerRoot, Cut cut = Cut.None)
    {
        Marker = new ChildWrittenPath(markerRoot).WriterPath;
        _cut = cut;
        _control = new NamedPipeServerStream(_controlName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _drive = DriveAsync();
    }

    public string WriteFakeHostSource(string sourceRoot, bool exitBeforeConnecting = false)
    {
        var source = Path.Combine(sourceRoot, "fake-host-src");
        Directory.CreateDirectory(source);
        var staged = Path.Combine(AppContext.BaseDirectory, "fake-ptyhost-native");
        foreach (var asset in Directory.EnumerateFiles(staged))
        {
            var name = Path.GetFileName(asset);
            if (name.EndsWith(".dll", StringComparison.Ordinal) || name == "Antiphon.PtyHost.runtimeconfig.json")
                File.Copy(asset, Path.Combine(source, name));
        }

        var host = Path.Combine(source, NativeHost);
        File.Copy(Path.Combine(staged, "Antiphon.PtyHost"), host);
        var script = Path.Combine(source, PtyHostLauncher.HostExeName);
        _launcherEntries = Path.Combine(Path.GetFullPath(sourceRoot), _controlName + ".entries");
        var args = new[] { Command, Marker, _controlName, _holder.PipeName, _holder.Nonce }.Select(ShellQuote);
        File.WriteAllText(script, "#!/bin/sh\n"
            + $"printf 'entered\\n' >> {ShellQuote(_launcherEntries)} || exit 18\n"
            + (exitBeforeConnecting ? "exit 17\n" : $"exec \"$(dirname \"$0\")/{NativeHost}\" {string.Join(' ', args)}\n"));
        // The shadow-copy closure retains the real host's runtimeconfig basename and the
        // package's DLL assets. Include the renamed native entry point in its asset scan.
        const string depsName = "Antiphon.PtyHost.deps.json";
        var deps = JsonNode.Parse(File.ReadAllText(Path.Combine(staged, depsName)))!.AsObject();
        deps["fixtureAppHost"] = NativeHost;
        File.WriteAllText(Path.Combine(source, depsName), deps.ToJsonString());
        File.SetUnixFileMode(script, File.GetUnixFileMode(host));
        return source;
    }

    public Task AtCutAsync(CancellationToken ct) => _atCut.Task.WaitAsync(ct);

    public Process StartLauncher(string source, PublisherFailure failure = PublisherFailure.None)
    {
        var start = new ProcessStartInfo(Path.Combine(source, PtyHostLauncher.HostExeName))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (failure != PublisherFailure.None)
            start.Environment["ANTIPHON_FAKE_PTYHOST_FAILURE"] = failure.ToString();
        var launcher = Process.Start(start) ?? throw new IOException("The fake host intermediary did not start.");
        _directLauncher = launcher;
        RecordLauncherReads(ReadFirstStdoutLineAsync(launcher.StandardOutput),
            PtyHostLauncher.ReadExitCodeAsync(launcher, launcher.WaitForExitAsync()));
        return launcher;
    }

    private void RecordLauncherReads(Task<string?> pidLine, Task<int> exitCode) =>
        Volatile.Write(ref _launcherReads, new LauncherReads(pidLine, exitCode));

    private static async Task<string?> ReadFirstStdoutLineAsync(StreamReader stdout)
    {
        // Keep the terminator in the direct transcript so the exact-output assertions still
        // catch a truncated or extra line. The runtime uses its own existing ReadLineAsync.
        var prefix = new StringBuilder();
        var next = new char[1];
        while (await stdout.ReadAsync(next.AsMemory()) != 0)
        {
            prefix.Append(next[0]);
            if (next[0] == '\n')
                break;
        }
        return prefix.Length == 0 ? null : prefix.ToString();
    }

    public async Task<string> ReadDirectStdoutAsync(Process launcher, CancellationToken ct)
    {
        var line = await DirectPidLine.WaitAsync(ct);
        var remainder = await launcher.StandardOutput.ReadToEndAsync(ct);
        return line + remainder;
    }

    public void Release(string command) => _decision.SetResult(command);

    public Task FinishAsync(CancellationToken ct) => _drive.WaitAsync(ct);

    public void AssertUnspawned()
    {
        LauncherStarts.ShouldBe(0, "the rejected launch never entered the launcher script");
        Admitted.ShouldBeFalse("a rejected socket directory never admits a fake host");
        File.Exists(Marker).ShouldBeFalse("a rejected socket directory never publishes a host");
    }

    public async Task ObserveRefusalExitAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(LaunchBudget);
        var holder = await _admitted.Task.WaitAsync(deadline.Token);
        File.Exists(Marker).ShouldBeTrue("the fake host source ran");
        try { await holder.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested) { }
        holder.HasExited.ShouldBeTrue($"a refused fresh launch tears down the host it spawned ({holder.Identity}, {holder.Backend})");
    }

    public async Task AssertRepeatedCleanupAsync(int replacementPid, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(LaunchBudget);
        var original = await _admitted.Task.WaitAsync(deadline.Token);
        // The caller keeps the replacement generation alive through reader teardown.
        await File.WriteAllTextAsync(Marker, replacementPid.ToString(CultureInfo.InvariantCulture) + "\n", deadline.Token);
        await FixtureProcessIdentity.ForbidPidLookupsAsync(async () =>
        {
            (await _holder.StopAsync()).ShouldBe(original.Identity);
            (await _holder.StopAsync()).ShouldBe(original.Identity);
        });
    }

    public static async Task AssertReaderTeardownAsync(string root,
        Func<PtyHostFakeHost, int, CancellationToken, Task> runReader, bool expireWatchdog, CancellationToken ct)
    {
        using var decoy = Process.Start(new ProcessStartInfo("/bin/sleep", "30")
        {
            UseShellExecute = false,
            WorkingDirectory = root,
        }) ?? throw new IOException("Could not start the reader teardown decoy.");
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stopDecoy = new Lazy<Task>(() => StopDecoyAsync(decoy));
        using var stopOnCancellation = watchdog.Token.Register(() => _ = stopDecoy.Value);
        try
        {
            decoy.HasExited.ShouldBeFalse("the fixture-owned decoy must be live before reader teardown");
            var fixture = new PtyHostFakeHost(root, expireWatchdog ? Cut.BeforeCommit : Cut.None);
            await using (fixture)
            {
                var reading = ReadWithFixtureAsync();
                if (expireWatchdog)
                {
                    var exitedDuringRead = false;
                    try
                    {
                        using var cutDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cutDeadline.CancelAfter(LaunchBudget);
                        await fixture.AtCutAsync(cutDeadline.Token);
                        watchdog.CancelAfter(TimeSpan.FromMilliseconds(100));
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, watchdog.Token); }
                        catch (OperationCanceledException) when (watchdog.IsCancellationRequested) { }
                        using var check = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                        try
                        {
                            await decoy.WaitForExitAsync(check.Token);
                            exitedDuringRead = true;
                        }
                        catch (OperationCanceledException) when (check.IsCancellationRequested) { }
                    }
                    finally
                    {
                        fixture.Release(Disconnect);
                        await reading;
                    }
                    exitedDuringRead.ShouldBeTrue("the watchdog must stop and join the decoy while the reader is waiting");
                    return;
                }
                await reading;
            }

            var replacement = decoy.Id.ToString(CultureInfo.InvariantCulture) + "\n";
            (await File.ReadAllTextAsync(fixture.Marker)).ShouldBe(replacement, "reader teardown must see a marker naming the live decoy");
            // A signal sent in a reader's finally can take time to reach the child after Kill returns.
            using var observation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try { await decoy.WaitForExitAsync(observation.Token); }
            catch (OperationCanceledException) when (observation.IsCancellationRequested) { }
            decoy.HasExited.ShouldBeFalse("reader teardown must leave the fixture-owned decoy alive");

            async Task ReadWithFixtureAsync()
            {
                var previous = PtyHostLauncher.ReadObserver.Value;
                PtyHostLauncher.ReadObserver.Value = fixture.RecordLauncherReads;
                try { await runReader(fixture, decoy.Id, watchdog.Token); }
                finally { PtyHostLauncher.ReadObserver.Value = previous; }
            }
        }
        finally
        {
            await stopDecoy.Value;
        }
    }

    private static async Task StopDecoyAsync(Process decoy)
    {
        if (!decoy.HasExited)
            decoy.Kill();
        using var cleanup = new CancellationTokenSource(FixtureProcessOwner.CleanupBudget);
        await decoy.WaitForExitAsync(cleanup.Token);
    }

    private async Task DriveAsync()
    {
        await _control.WaitForConnectionAsync(_dispose.Token);
        using var reader = new StreamReader(_control, Encoding.UTF8, leaveOpen: true);
        using var launch = CancellationTokenSource.CreateLinkedTokenSource(_dispose.Token);
        launch.CancelAfter(LaunchBudget);
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(launch.Token);
        var ct = launch.Token;
        Task<OwnedFixtureProcess>? accepting = null;
        var control = ControlState.Open;
        var stopRequested = false;
        Exception? protocolFailure = null;
        try
        {
            var started = JsonSerializer.Deserialize<Started>(await ReceiveAsync(reader, ct))
                ?? throw new IOException("The fake launcher did not identify its direct child.");
            accepting = _holder.AcceptAsync(async (hello, token) =>
            {
                if (hello.Identity != started.Child)
                    throw new IOException("The launcher and holder disagree on the child's birth identity.");
                Child = new LeafObservation(started);
                if (_cut == Cut.BeforeAdmission)
                {
                    _atCut.SetResult();
                    await FixtureHolderProtocol.SendAsync(_control, await _decision.Task.WaitAsync(token), token);
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
            }, admission.Token);

            var next = ReceiveAsync(reader, ct);
            if (await Task.WhenAny(accepting, next) == next)
                throw new IOException($"Publication reported {await next} before holder admission.");
            _admitted.SetResult(await accepting);
            await FixtureHolderProtocol.SendAsync(_control, FixtureHolderProtocol.Admit, ct);

            Require(await next, Prepared);
            if (_cut == Cut.BeforeStopAck)
                await FixtureHolderProtocol.SendAsync(_control, Cancel, ct);
            else
                await ReplyAtCutAsync(Cut.BeforeCommit, Commit, ct);
            Require(await ReceiveAsync(reader, ct), Committed);
            if (_cut == Cut.AfterStdout)
            {
                await FixtureHolderProtocol.SendAsync(_control, Report, ct);
                Require(await _decision.Task.WaitAsync(ct), Disconnect);
                control = ControlState.Eof;
            }
            else
            {
                await ReplyAtCutAsync(Cut.BeforeStdout, Report, ct);
                await AwaitPublicationEventAsync(reader, ct);
            }
        }
        catch (PublicationEnded end)
        {
            control = end.Disconnected ? ControlState.Eof : ControlState.Open;
            stopRequested = !end.Disconnected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            control = ControlState.Error;
            protocolFailure = ex;
        }

        var disposition = Disposition.StopAndJoin;
        try
        {
            var reads = Volatile.Read(ref _launcherReads);
            var received = ReceivedPid(reads?.PidLine);
            var status = ObserveExit(reads);
            var observed = Decide(received, status, control, ct.IsCancellationRequested);
            if (observed == Disposition.Keep && status == LauncherStatus.Running)
            {
                // Closing the diagnostic channel releases a publisher held after stdout.
                // Recheck against its actual exit when available so nonzero cannot hide behind EOF.
                await _control.DisposeAsync();
                using var exitBudget = new CancellationTokenSource(FixtureProcessOwner.CleanupBudget);
                try { await reads!.ExitCode.WaitAsync(exitBudget.Token); }
                catch (OperationCanceledException) when (exitBudget.IsCancellationRequested) { }
                observed = Decide(received, ObserveExit(reads), ControlState.Eof, ct.IsCancellationRequested);
            }

            disposition = observed;
            if (disposition != Disposition.Keep && stopRequested && _cut == Cut.BeforeStopAck)
            {
                _atCut.SetResult();
                Require(await _decision.Task.WaitAsync(ct), Disconnect);
            }
        }
        finally
        {
            try
            {
                if (disposition != Disposition.Keep)
                {
                    await ReleaseHolderAsync(admission, accepting);
                    if (stopRequested && _cut != Cut.BeforeStopAck)
                    {
                        using var ack = new CancellationTokenSource(FixtureProcessOwner.CleanupBudget);
                        try { await FixtureHolderProtocol.SendAsync(_control, Stopped, ack.Token); }
                        catch (IOException) { /* The publisher can fall back to its direct child. */ }
                    }
                }
            }
            finally
            {
                await _control.DisposeAsync();
            }
        }
        if (disposition == Disposition.StopAndFail)
            throw new IOException("The fake launcher exited nonzero after its reader received the child PID.");
        if (disposition != Disposition.Keep && protocolFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(protocolFailure);
    }

    private enum Disposition { Keep, StopAndJoin, StopAndFail }
    private enum LauncherStatus { NotObserved, Running, ExitedZero, ExitedNonzero }
    private enum ControlState { Open, Eof, Error }

    private bool ReceivedPid(Task<string?>? line) =>
        line is { IsCompletedSuccessfully: true } && Child is { } child
        && line.Result?.TrimEnd('\r', '\n') == child.Launch.Child.Pid.ToString(CultureInfo.InvariantCulture);

    private async Task AwaitPublicationEventAsync(StreamReader reader, CancellationToken ct)
    {
        // The publisher can hold stdout open during failure cleanup. Wait for the
        // reader and the control channel together, with no stdout drain after control loss.
        using var readControl = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var control = ReceiveAsync(reader, readControl.Token);
        var line = Volatile.Read(ref _launcherReads)?.PidLine;
        if (line is not null && await Task.WhenAny(line, control) == line && ReceivedPid(line))
        {
            readControl.Cancel();
            try { await control; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            return;
        }
        throw new IOException($"Unexpected message after publication request: {await control}.");
    }

    private static LauncherStatus ObserveExit(LauncherReads? reads) => reads?.ExitCode switch
    {
        null => LauncherStatus.NotObserved,
        { IsCompleted: false } => LauncherStatus.Running,
        { IsCompletedSuccessfully: true, Result: 0 } => LauncherStatus.ExitedZero,
        { IsCompletedSuccessfully: true } => LauncherStatus.ExitedNonzero,
        _ => LauncherStatus.NotObserved,
    };

    // PID read | Launcher             | Control         | Deadline | Disposition
    // Yes      | Zero or running      | Any             | Any      | Keep
    // Yes      | Nonzero              | Any             | Any      | Stop, join and fail
    // No       | Any                  | Any             | Any      | Stop and join
    // Yes      | Unknown              | Any             | Any      | Stop and join
    // Sample only at a terminal protocol event or the deadline. An open channel
    // can reach a terminal event via an explicit stop request.
    private static Disposition Decide(bool received, LauncherStatus launcher, ControlState control,
        bool deadlineExpired) => (received, launcher, control, deadlineExpired) switch
    {
        (true, LauncherStatus.ExitedZero or LauncherStatus.Running, _, _) => Disposition.Keep,
        (true, LauncherStatus.ExitedNonzero, _, _) => Disposition.StopAndFail,
        _ => Disposition.StopAndJoin,
    };

    private async Task ReleaseHolderAsync(CancellationTokenSource admission, Task<OwnedFixtureProcess>? accepting)
    {
        admission.Cancel();
        try
        {
            if (accepting is not null)
                await accepting;
        }
        catch (OperationCanceledException) when (admission.IsCancellationRequested) { }
        finally
        {
            await _holder.DisposeAsync();
        }
    }

    private async Task ReplyAtCutAsync(Cut phase, string normal, CancellationToken ct)
    {
        var reply = normal;
        if (_cut == phase)
        {
            _atCut.SetResult();
            reply = await _decision.Task.WaitAsync(ct);
        }
        await FixtureHolderProtocol.SendAsync(_control, reply, ct);
    }

    private static async Task<string> ReceiveAsync(StreamReader reader, CancellationToken ct) =>
        (await reader.ReadLineAsync(ct)) switch
        {
            null => throw new PublicationEnded(disconnected: true),
            FixtureHolderProtocol.Stop => throw new PublicationEnded(disconnected: false),
            var message => message,
        };

    private static void Require(string actual, string expected)
    {
        if (actual != expected)
            throw new IOException($"Expected fake host publication phase {expected}, received {actual}.");
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    public async ValueTask DisposeAsync()
    {
        _dispose.Cancel();
        try { await _drive; }
        catch (OperationCanceledException) when (_dispose.IsCancellationRequested) { }
        finally
        {
            try { await _holder.DisposeAsync(); }
            finally
            {
                Child?.Dispose();
                await _control.DisposeAsync();
                _dispose.Dispose();
                using var launcher = _directLauncher;
                using var deadline = new CancellationTokenSource(FixtureProcessOwner.CleanupBudget);
                if (launcher is not null)
                    await launcher.WaitForExitAsync(deadline.Token);
            }
        }
    }

    private sealed class PublicationEnded(bool disconnected) : IOException
    {
        public bool Disconnected { get; } = disconnected;
    }

    // Keep the original procfs descriptor after the owner disposes its termination handle.
    // The direct parent must have reaped the generation. A zombie alone only proves exit.
    internal sealed class LeafObservation(Started launch) : IDisposable
    {
        private readonly FixtureProcessHandles.LinuxProcStat _stat = new(launch.Child.Pid);
        private readonly byte[] _buffer = new byte[4096];

        public Started Launch => launch;
        public bool Reaped => ReadState() is null;
        public bool HasExited => ReadState() is null or 'Z' or 'X';

        private char? ReadState()
        {
            const int noSuchProcess = 3;
            var (count, error) = _stat.Read(_buffer);
            if (count < 0)
            {
                if (error == noSuchProcess) return null;
                throw new Win32Exception(error, $"Could not inspect original fake host {launch.Child}.");
            }

            var snapshot = Encoding.ASCII.GetString(_buffer, 0, count);
            if (!LinuxProcessIdentity.TryParseStartTicks(snapshot, out var start) || start != launch.Child.StartTime)
                throw new IOException($"Unexpected generation in the pinned stat for {launch.Child}.");
            return snapshot[snapshot.LastIndexOf(')') + 2];
        }

        public void Dispose() => _stat.Dispose();
    }

    /// <summary>
    /// A peer squatting a session's pipe. It answers hello with the given ack, records each later
    /// frame, and closes on the first one so an unchecked Launch fails at once.
    /// </summary>
    internal sealed class FakePeer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
        private readonly ConcurrentQueue<(string Type, string Json)> _frames = new();
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly NamedPipeServerStream _pipe;
        private Task? _server;
        private volatile bool _helloSeen;

        private FakePeer(string pipeName) =>
            _pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        /// <summary>Frames read after hello.</summary>
        public IReadOnlyList<(string Type, string Json)> Frames => _frames.ToArray();

        /// <summary>The runner wrote a hello to this peer.</summary>
        public bool HelloSeen => _helloSeen;

        public static Task<FakePeer> StartAsync(Guid sessionId, HelloAckMessage ack) =>
            StartAsync(PtyHostProtocol.PipeNameFor(sessionId), ack);

        public static Task<FakePeer> StartAsync(string pipeName, HelloAckMessage ack)
        {
            var peer = new FakePeer(pipeName);
            peer._server = peer.ServeAsync(ack);
            return Task.FromResult(peer);
        }

        public Task PeerClosedAsync(TimeSpan timeout, CancellationToken ct = default) => _closed.Task.WaitAsync(timeout, ct);

        private async Task ServeAsync(HelloAckMessage ack)
        {
            try
            {
                await _pipe.WaitForConnectionAsync(_stop.Token);
                if (await PtyHostFraming.ReadAsync(_pipe, _stop.Token) is not HelloMessage) return;
                _helloSeen = true;
                await PtyHostFraming.WriteAsync(_pipe, ack, _stop.Token);
                if (await PtyHostFraming.ReadAsync(_pipe, _stop.Token) is { } frame)
                    _frames.Enqueue((frame.GetType().Name, JsonSerializer.Serialize<PtyHostMessage>(frame)));
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            finally
            {
                await _pipe.DisposeAsync();
                _closed.TrySetResult();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            if (_server is not null) try { await _server; } catch { }
            _stop.Dispose();
        }
    }
}
