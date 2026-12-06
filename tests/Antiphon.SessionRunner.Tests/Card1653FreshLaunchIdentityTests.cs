using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.TestSupport.FixturePublicationProtocol;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-1653 S1 (G2): a fresh launch sends <see cref="LaunchMessage"/>, whose environment carries
/// the session's secrets, only to a peer whose hello names this session, carries a host instance
/// and is still waiting for launch. The shell executes a native publisher that starts the owned
/// fake host; a test pipe server bound first at
/// the session's pipe name answers the hello as each case says and records every later frame.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(10_000)]
[NativeLinuxOnly("CARD-1653 fake pty-host uses a native Linux apphost and exact-path rename")]
public class Card1653FreshLaunchIdentityTests
{
    private const string MismatchToken = "pty_host_identity_mismatch";

    [Test]
    public Task Pid_publication_write_failure_releases_the_child() =>
        InFixtureRootAsync(async root =>
        {
            var markerRoot = Path.Combine(root, "publication");
            Directory.CreateDirectory(markerRoot);
            await using var fixture = new PtyHostFakeHost(markerRoot);
            var runnableSource = fixture.WriteFakeHostSource(root);
            Directory.Delete(markerRoot);
            using var deadline = new CancellationTokenSource(LaunchBudget);
            var launcher = fixture.StartLauncher(runnableSource);
            var result = await ReadResultAsync(launcher, fixture, deadline.Token);

            AssertFailedAndJoined(result);
            File.Exists(fixture.Marker).ShouldBeFalse();
            Directory.Exists(markerRoot).ShouldBeFalse();
        });

    [Test]
    public Task Pid_publication_denied_write_joins_the_child() =>
        InFixtureRootAsync(async root =>
        {
            if (PtyHostStrangerWorld.Euid() == 0)
                Skip.Test("An unprivileged Linux user is required to exercise directory write denial.");

            var markerRoot = Directory.CreateDirectory(Path.Combine(root, "publication")).FullName;
            var originalMode = File.GetUnixFileMode(markerRoot);
            File.SetUnixFileMode(markerRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                Should.Throw<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(markerRoot, "probe"), ""));
                await using var fixture = new PtyHostFakeHost(markerRoot);
                using var deadline = new CancellationTokenSource(LaunchBudget);
                var launcher = fixture.StartLauncher(fixture.WriteFakeHostSource(root));
                var result = await ReadResultAsync(launcher, fixture, deadline.Token);

                result.ExitCode.ShouldNotBe(0);
                result.Stdout.ShouldBeEmpty();
                result.Stderr.ShouldContain(nameof(UnauthorizedAccessException));
                result.Joined.ShouldNotBeNull("the direct launcher must join the original child after a denied write");
                AssertFailedAndJoined(result);
                Directory.EnumerateFileSystemEntries(markerRoot).ShouldBeEmpty();
            }
            finally
            {
                File.SetUnixFileMode(markerRoot, originalMode);
            }
        });

    [Test]
    public Task Losing_publication_control_before_stdout_stops_and_joins_the_child() =>
        InFixtureRootAsync(async root =>
        {
            await using var fixture = new PtyHostFakeHost(root);
            using var deadline = new CancellationTokenSource(LaunchBudget);
            var launcher = fixture.StartLauncher(fixture.WriteFakeHostSource(root), PtyHostFakeHost.PublisherFailure.BeforeStdout);
            var result = await ReadResultAsync(launcher, fixture, deadline.Token);

            result.Stderr.ShouldContain("The publication channel was lost before stdout.");
            AssertFailedAndJoined(result);
        });

    [Test]
    public Task Stop_ack_timeout_still_joins_the_original_child() =>
        InFixtureRootAsync(async root =>
        {
            await using var fixture = new PtyHostFakeHost(root, PtyHostFakeHost.Cut.BeforeStopAck);
            using var deadline = new CancellationTokenSource(LaunchBudget);
            var ct = deadline.Token;
            var launcher = fixture.StartLauncher(fixture.WriteFakeHostSource(root));
            try
            {
                await fixture.AtCutAsync(ct);
                var child = fixture.Child!;
                child.HasExited.ShouldBeFalse("the owner is holding the original child through the stop acknowledgement cut");
                await launcher.WaitForExitAsync(ct);
                child.Reaped.ShouldBeTrue("the direct parent must stop and reap its own child when acknowledgement expires");
            }
            finally
            {
                fixture.Release(Disconnect);
            }
            var result = await ReadResultAsync(launcher, fixture, ct);
            result.Stderr.ShouldContain("The fake host stop acknowledgement expired.");
            AssertFailedAndJoined(result);
        });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task Losing_publication_control_after_stdout_keeps_the_child_owned(bool expireDecision, CancellationToken ct) =>
        InFixtureRootAsync(async root =>
        {
            await using var fixture = new PtyHostFakeHost(root, PtyHostFakeHost.Cut.AfterStdout);
            using var deadline = new CancellationTokenSource(LaunchBudget);
            var launcher = fixture.StartLauncher(fixture.WriteFakeHostSource(root));
            var line = await fixture.DirectPidLine.WaitAsync(deadline.Token);
            line.ShouldBe(PidLine(fixture.Child!.Launch.Child));
            if (expireDecision)
            {
                await fixture.FinishAsync(ct);
                fixture.Child.HasExited.ShouldBeFalse("a PID line received by the reader retains the original child after the decision deadline");
            }
            else
            {
                fixture.Release(Disconnect);
            }

            using var resultDeadline = new CancellationTokenSource(LaunchBudget);
            var result = await ReadResultAsync(launcher, fixture, resultDeadline.Token);
            result.ExitCode.ShouldBe(0, $"stdout already reported PID {line}. Launcher stderr: {result.Stderr}");
            await AssertPublishedAsync(fixture.Marker, result, resultDeadline.Token);
            fixture.Admitted.ShouldBeTrue("the independent holder still owns the published generation");
            result.Joined.ShouldBeNull();
        });

    [Test]
    public Task Nonzero_exit_after_the_pid_line_fails_publication() =>
        InFixtureRootAsync(async root =>
        {
            var fixture = new PtyHostFakeHost(root, PtyHostFakeHost.Cut.AfterStdout);
            using var deadline = new CancellationTokenSource(LaunchBudget);
            var ct = deadline.Token;
            IOException? contradiction = null;
            try
            {
                var launcher = fixture.StartLauncher(fixture.WriteFakeHostSource(root),
                    PtyHostFakeHost.PublisherFailure.AfterStdout);
                var line = await fixture.DirectPidLine.WaitAsync(ct);
                var child = fixture.Child!;
                line.ShouldBe(PidLine(child.Launch.Child));
                child.HasExited.ShouldBeFalse("the publisher has reported a PID for a live admitted child");
                fixture.Release(Disconnect);

                contradiction = await Should.ThrowAsync<IOException>(() => fixture.FinishAsync(ct));
                contradiction.Message.ShouldContain("exited nonzero after its reader received the child PID");
                (await launcher.StandardError.ReadToEndAsync(ct)).ShouldContain(JoinedPrefix);
                child.Reaped.ShouldBeTrue("a contradictory publication must leave its original child reaped");
            }
            finally
            {
                try { await fixture.DisposeAsync(); }
                catch (IOException ex) when (ReferenceEquals(ex, contradiction)) { }
            }
        });

    [Test]
    public Task Pid_publication_fails_for_an_empty_directory() =>
        InFixtureRootAsync(async root =>
        {
            var markerRoot = Path.Combine(root, "publication");
            await using var fixture = new PtyHostFakeHost(markerRoot);
            Directory.CreateDirectory(fixture.Marker);
            using var deadline = new CancellationTokenSource(LaunchBudget);
            var launcher = fixture.StartLauncher(fixture.WriteFakeHostSource(root));
            var result = await ReadResultAsync(launcher, fixture, deadline.Token);

            AssertFailedAndJoined(result);
            Directory.Exists(fixture.Marker).ShouldBeTrue();
            Directory.EnumerateFileSystemEntries(fixture.Marker).ShouldBeEmpty();
            Directory.EnumerateFileSystemEntries(markerRoot).ShouldBe([fixture.Marker]);
        });

    [Test]
    public Task Pid_publication_reports_the_live_child_at_the_exact_path() =>
        InFixtureRootAsync(async root =>
        {
            var markerRoot = Path.Combine(root, "publication");
            Directory.CreateDirectory(markerRoot);
            await using var fixture = new PtyHostFakeHost(markerRoot, PtyHostFakeHost.Cut.BeforeCommit);
            using var deadline = new CancellationTokenSource(LaunchBudget);
            var launcher = fixture.StartLauncher(fixture.WriteFakeHostSource(root));
            var ct = deadline.Token;

            await fixture.AtCutAsync(ct);
            await AssertClosedSiblingsAsync(markerRoot, fixture.Marker, [fixture.Child!.Launch.Child], ct);
            fixture.Release(Commit);
            var result = await ReadResultAsync(launcher, fixture, ct);
            await AssertPublishedAsync(fixture.Marker, result, ct);
            Directory.EnumerateFileSystemEntries(markerRoot).ShouldBe([fixture.Marker]);
        });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task Pid_publication_preserves_an_existing_destination(bool symlink) =>
        InFixtureRootAsync(async root =>
        {
            const string sentinel = "existing marker contents\n";
            var markerRoot = Path.Combine(root, "publication");
            Directory.CreateDirectory(markerRoot);
            await using var fixture = new PtyHostFakeHost(markerRoot, PtyHostFakeHost.Cut.BeforeCommit);
            using var deadline = new CancellationTokenSource(LaunchBudget);
            var launcher = fixture.StartLauncher(fixture.WriteFakeHostSource(root));
            var ct = deadline.Token;

            await fixture.AtCutAsync(ct);
            var target = symlink ? Path.Combine(root, "sentinel") : fixture.Marker;
            await File.WriteAllTextAsync(target, sentinel, ct);
            if (symlink)
                File.CreateSymbolicLink(fixture.Marker, target);
            fixture.Release(Commit);
            var result = await ReadResultAsync(launcher, fixture, ct);

            new FileInfo(fixture.Marker).LinkTarget.ShouldBe(symlink ? target : null);
            (await LiveFixtureText.ReadWithRetryAsync(fixture.Marker, cancellationToken: ct)).ShouldBe(sentinel);
            AssertFailedAndJoined(result);
            Directory.EnumerateFileSystemEntries(markerRoot).ShouldBe([fixture.Marker]);
        });

    [Test]
    public Task Only_one_launcher_publishes_to_the_same_path() =>
        InFixtureRootAsync(async root =>
        {
            var markerRoot = Path.Combine(root, "publication");
            Directory.CreateDirectory(markerRoot);
            await using var first = new PtyHostFakeHost(markerRoot, PtyHostFakeHost.Cut.BeforeCommit);
            await using var second = new PtyHostFakeHost(markerRoot, PtyHostFakeHost.Cut.BeforeCommit);
            var firstSource = first.WriteFakeHostSource(Path.Combine(root, "first"));
            var secondSource = second.WriteFakeHostSource(Path.Combine(root, "second"));
            using var deadline = new CancellationTokenSource(LaunchBudget);
            var firstLauncher = first.StartLauncher(firstSource);
            var secondLauncher = second.StartLauncher(secondSource);
            var ct = deadline.Token;

            await Task.WhenAll(first.AtCutAsync(ct), second.AtCutAsync(ct));
            await AssertClosedSiblingsAsync(markerRoot, first.Marker, [first.Child!.Launch.Child, second.Child!.Launch.Child], ct);
            first.Release(Commit);
            second.Release(Commit);
            var results = await Task.WhenAll(ReadResultAsync(firstLauncher, first, ct), ReadResultAsync(secondLauncher, second, ct));

            var winners = results.Where(result => result.ExitCode == 0).ToArray();
            winners.Length.ShouldBe(1, "exactly one fake launcher published the shared marker");
            await AssertPublishedAsync(first.Marker, winners[0], ct);
            AssertFailedAndJoined(results.Single(result => result.ExitCode != 0));
            Directory.EnumerateFileSystemEntries(markerRoot).ShouldBe([first.Marker]);
        });

    [Test]
    [Arguments("cancel")]
    [Arguments("disconnect")]
    [Arguments("stdout-failure")]
    public Task Abandoned_pid_publication_releases_the_child(string failure) =>
        InFixtureRootAsync(async root =>
        {
            var (cut, command) = failure switch
            {
                "cancel" => (PtyHostFakeHost.Cut.BeforeAdmission, Cancel),
                "disconnect" => (PtyHostFakeHost.Cut.BeforeCommit, Disconnect),
                "stdout-failure" => (PtyHostFakeHost.Cut.BeforeStdout, CloseStdout),
                _ => throw new ArgumentOutOfRangeException(nameof(failure)),
            };
            var markerRoot = Path.Combine(root, "publication");
            Directory.CreateDirectory(markerRoot);
            await using var fixture = new PtyHostFakeHost(markerRoot, cut);
            using var deadline = new CancellationTokenSource(LaunchBudget);
            var launcher = fixture.StartLauncher(fixture.WriteFakeHostSource(root));
            var ct = deadline.Token;

            await fixture.AtCutAsync(ct);
            var child = fixture.Child!;
            child.HasExited.ShouldBeFalse("the original child is live at the abandonment cut");
            fixture.Admitted.ShouldBe(failure != "cancel");
            if (failure == "stdout-failure")
                (await LiveFixtureText.ReadWithRetryAsync(fixture.Marker, cancellationToken: ct))
                    .ShouldBe(PidLine(child.Launch.Child));
            else
                File.Exists(fixture.Marker).ShouldBeFalse();

            fixture.Release(command);
            var result = await ReadResultAsync(launcher, fixture, ct);
            AssertFailedAndJoined(result);
            if (failure == "stdout-failure")
            {
                result.Stderr.ShouldContain("Could not write the fake host PID to stdout.");
                (await LiveFixtureText.ReadWithRetryAsync(fixture.Marker, cancellationToken: ct))
                    .ShouldBe(PidLine(child.Launch.Child));
                Directory.EnumerateFileSystemEntries(markerRoot).ShouldBe([fixture.Marker]);
            }
            else
            {
                Directory.EnumerateFileSystemEntries(markerRoot).ShouldBeEmpty();
                if (failure == "cancel")
                    result.Joined!.ExitCode.ShouldBe(0, "closing the pending connection released the child before its startup cap");
            }
        });

    private static async Task InFixtureRootAsync(Func<string, Task> run)
    {
        var root = ShortSocketRoot.Create("c1653p");
        try { await run(root); }
        finally { ShortSocketRoot.Delete(root); }
    }

    private sealed record Publication(int ExitCode, string Stdout, string Stderr, Started ActualLaunch,
        Joined? Joined, bool ChildExited, bool ChildReaped);

    [SupportedOSPlatform("linux")]
    private static async Task<Publication> ReadResultAsync(Process launcher, PtyHostFakeHost fixture, CancellationToken ct)
    {
        var stdout = fixture.ReadDirectStdoutAsync(launcher, ct);
        var stderr = launcher.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(stdout, stderr, launcher.WaitForExitAsync(ct));
        await fixture.FinishAsync(ct);
        var error = await stderr;
        var line = error.Split('\n').SingleOrDefault(line => line.StartsWith(JoinedPrefix, StringComparison.Ordinal));
        var receipt = line is null ? null : JsonSerializer.Deserialize<Joined>(line[JoinedPrefix.Length..]);
        var child = fixture.Child ?? throw new InvalidOperationException("The direct child never reached its held-generation cut.");
        child.Launch.LauncherPid.ShouldBe(launcher.Id, "the native publisher is the original direct parent");
        return new Publication(launcher.ExitCode, await stdout, error, child.Launch,
            receipt, child.HasExited, child.Reaped);
    }

    private static void AssertFailedAndJoined(Publication result)
    {
        result.ExitCode.ShouldNotBe(0, result.Stderr);
        result.Stdout.ShouldBeEmpty("only a successful exact publication can print a PID");
        result.ChildExited.ShouldBeTrue($"the original child must exit before fixture fallback ({result.Stderr})");
        result.Joined.ShouldNotBeNull("the direct parent must report its actual child wait");
        result.Joined!.Launch.ShouldBe(result.ActualLaunch);
        result.ChildReaped.ShouldBeTrue("the retained observer must see the original generation reaped");
    }

    private static async Task AssertPublishedAsync(string marker, Publication result, CancellationToken ct)
    {
        result.ExitCode.ShouldBe(0, result.Stderr);
        var pidLine = PidLine(result.ActualLaunch.Child);
        result.Stdout.ShouldBe(pidLine);
        (await LiveFixtureText.ReadWithRetryAsync(marker, cancellationToken: ct)).ShouldBe(pidLine);
        result.ChildExited.ShouldBeFalse("successful publication leaves the admitted child running");
    }

    private static async Task AssertClosedSiblingsAsync(string markerRoot, string marker,
        FixtureProcessIdentity[] children, CancellationToken ct)
    {
        File.Exists(marker).ShouldBeFalse("the PID marker became visible before commit");
        var siblings = Directory.GetFiles(markerRoot);
        siblings.Length.ShouldBe(children.Length);
        var snapshots = await Task.WhenAll(siblings.Select(path => LiveFixtureText.ReadWithRetryAsync(path, cancellationToken: ct)));
        snapshots.Order().ShouldBe(children.Select(PidLine).Order());
    }

    private static string PidLine(FixtureProcessIdentity identity) =>
        identity.Pid.ToString(CultureInfo.InvariantCulture) + "\n";

    [Test]
    [Arguments("other-session", false)]
    [Arguments("missing-instance", false)]
    [Arguments("running-status", false)]
    [Arguments("other-session", true)]
    public async Task Fresh_launch_refuses_an_unproven_hello_before_Launch(string shape, bool expireWatchdog, CancellationToken ct)
    {
        var root = TestSessionLogRoot.Create("c1653-launch");
        await PtyHostFakeHost.AssertReaderTeardownAsync(root, async (fixture, replacementPid, watchdog) =>
        {
            var sessionId = Guid.NewGuid();
            var stranger = Guid.NewGuid();
            var canary = Guid.NewGuid().ToString("N");
            var (ackSession, ackInstance, ackStatus) = shape switch
            {
                "other-session" => (stranger, (Guid?)Guid.NewGuid(), PtyHostStatus.WaitingForLaunch),
                "missing-instance" => (sessionId, (Guid?)null, PtyHostStatus.WaitingForLaunch),
                "running-status" => (sessionId, (Guid?)Guid.NewGuid(), PtyHostStatus.Running),
                _ => throw new ArgumentOutOfRangeException(nameof(shape)),
            };
            var settings = new SessionRunnerSettings
            {
                SessionLogPath = root,
                PtyHostSourceDir = fixture.WriteFakeHostSource(root),
                PtyHostConnectTimeoutSec = 5,
                PtyHostLingerHours = 0.02,
            };
            var logger = new PtyHostStrangerWorld.RecordingLogger();
            await using var peer = await PtyHostFakeHost.FakePeer.StartAsync(sessionId,
                new HelloAckMessage(PtyHostProtocol.Version, "c1653-fake", ackSession, ackStatus, [], ackInstance));
            var runtime = new SessionRunnerRuntime(Options.Create(settings), logger);
            try
            {
                var ex = await Should.ThrowAsync<Exception>(() => runtime.StartAsync(new RunnerLaunchRequest(sessionId,
                    "/bin/sh", ["-c", "read line"], new Dictionary<string, string> { ["C1653_CANARY"] = canary },
                    root, 80, 24, AcceptedStartedAt: SessionGeneration.Normalize(DateTime.UtcNow)), watchdog));

                if (expireWatchdog)
                {
                    ex.ShouldBeAssignableTo<OperationCanceledException>().CancellationToken.ShouldBe(watchdog);
                    return;
                }

                try { await peer.PeerClosedAsync(TimeSpan.FromSeconds(5), watchdog); }
                catch (TimeoutException) { throw new TimeoutException($"the peer never saw the runner close its connection; StartAsync threw {ex}"); }
                peer.Frames.Select(f => f.Type).ShouldBeEmpty("nothing past hello, above all no Launch, reaches an unproven peer");
                peer.Frames.ShouldNotContain(f => f.Json.Contains(canary), "the launch environment never reaches an unproven peer");

                var surfaced = ex.ToString();
                surfaced.ShouldContain(MismatchToken);
                logger.Text.ShouldContain($"{MismatchToken}: launch refused for session {sessionId}");
                foreach (var format in new[] { "D", "N" })
                {
                    surfaced.ShouldNotContain(stranger.ToString(format), Case.Insensitive);
                    logger.Text.ShouldNotContain(stranger.ToString(format), Case.Insensitive,
                        "the refusal names the session only, never the identity the peer claimed");
                }

                await fixture.ObserveRefusalExitAsync(watchdog);
                await fixture.AssertRepeatedCleanupAsync(replacementPid, watchdog);
            }
            finally
            {
                await runtime.DisposeAsync();
            }
        }, expireWatchdog, ct);
    }
}
