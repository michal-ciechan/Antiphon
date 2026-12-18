using System.ComponentModel;
using System.Diagnostics;
using Shouldly;
using TUnit.Core.Exceptions;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// Herdr/Codex extraction slice 17b (owner direction 2026-12-04): one Herdr endpoint the contract suite
/// (<see cref="HerdrContractTests"/>, <see cref="HerdrWireContractTests"/>) runs the same body against. The real
/// target is an isolated, owned <c>herdr --session &lt;name&gt; server</c> started for the test; the fake target is
/// <see cref="FakeHerdrServer"/>. Both hand out a <see cref="HerdrClient"/> bound only to that endpoint, so a
/// contract row never touches the operator's default herdr.
/// <para>
/// The fake models the <c>pane_closed</c> history and the subscribe rejection of an unknown pane from its own
/// state, as real herdr does, so no row scripts them. The one remaining difference is a foreground child after a
/// typed command, which the fake has no shell to run: <see cref="ArrangeForegroundChildAsync"/> waits for herdr's
/// own behaviour on the real target and scripts it on the fake, and a row that uses it asserts only the response
/// shape on the fake.
/// </para>
/// </summary>
internal interface IHerdrContractTarget : IAsyncDisposable
{
    /// <summary><see cref="HerdrContractTargets.Fake"/>, <see cref="HerdrContractTargets.Fake09"/> or <see cref="HerdrContractTargets.Real"/>.</summary>
    string Name { get; }

    bool IsReal { get; }

    /// <summary>GitHub #250: the protocol the target's <c>ping</c> reports, for rows whose contract differs by herdr version.</summary>
    int Protocol { get; }

    /// <summary>A client bound to this target's endpoint only.</summary>
    HerdrClient Client { get; }

    /// <summary>A disposable temp directory owned by this target (pane cwds, runner session logs).</summary>
    string Root { get; }

    /// <summary>
    /// The process probe a <see cref="SessionRunnerRuntime"/> built over this target needs: the fake's pids are
    /// not real processes, so it answers a PowerShell name for them; null (the OS) on the real target.
    /// </summary>
    IProcessLivenessProbe? ProcessProbe { get; }

    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Makes an idle shell pane run a foreground child. Real: types <c>pwsh -NoExit</c> and waits until
    /// <c>pane.process_info</c> lists a non-shell foreground process. Fake: scripts that process_info.
    /// </summary>
    Task ArrangeForegroundChildAsync(string paneId, CancellationToken cancellationToken);
}

/// <summary>The two contract targets and their gate (slice 17b).</summary>
internal static class HerdrContractTargets
{
    public const string Fake = "fake";

    /// <summary>GitHub #250: the fake modelling herdr 0.9.5 (<see cref="FakeHerdrProfile.V095"/>).</summary>
    public const string Fake09 = "fake-0.9";

    public const string Real = "real";

    /// <summary>
    /// The fake target always runs. The real target needs exactly what the isolated installed-Herdr live classes
    /// need today (<see cref="HerdrPaneDisposalGuardedLiveTests.LiveFixture.EnsureEligible"/>): the headed opt-in
    /// flag and an installed stock herdr.exe, and skips without them. A candidate named by
    /// <see cref="RealHerdrContractTarget.ExeOverrideEnv"/> that does not exist is an operator error, so the opted-in
    /// real row fails naming it rather than skipping. Decided before any directory or process exists.
    /// </summary>
    public static void SkipIfNotEligible(string target)
    {
        if (target is Fake or Fake09)
            return;
        if (target != Real)
            throw new ArgumentOutOfRangeException(nameof(target), target, "unknown Herdr contract target");
        if (!OperatingSystem.IsWindows())
            throw new SkipTestException("The real Herdr contract target is the installed Windows herdr.exe");
        var optIn = Environment.GetEnvironmentVariable(HerdrLiveSession.EnvFlag);
        if (HerdrReleaseSession.Pin is not null)
        {
            if (optIn != "1" || HerdrReleaseSession.Executable is null)
                throw new InvalidOperationException("No admitted headed Herdr release.");
            return;
        }
        if (optIn == "1" && RealHerdrContractTarget.ExeOverride is { } candidate && !File.Exists(candidate))
        {
            throw new InvalidOperationException(
                $"{RealHerdrContractTarget.ExeOverrideEnv} names a Herdr candidate that does not exist: '{candidate}'. "
                + $"Fix or unset {RealHerdrContractTarget.ExeOverrideEnv}; the real contract rows do not fall back to the installed herdr.");
        }

        HerdrPaneDisposalGuardedLiveTests.LiveFixture.EnsureEligible(optIn, RealHerdrContractTarget.ExecutablePath);
    }

    public static async Task<IHerdrContractTarget> StartAsync(string target, CancellationToken cancellationToken)
    {
        SkipIfNotEligible(target);
        IHerdrContractTarget started = target switch
        {
            Real => new RealHerdrContractTarget(),
            Fake09 => new FakeHerdrContractTarget(FakeHerdrProfile.V095, Fake09),
            _ => new FakeHerdrContractTarget(),
        };
        try
        {
            await started.StartAsync(cancellationToken);
            return started;
        }
        catch
        {
            await started.DisposeAsync();
            throw;
        }
    }

    internal static void AssertTarget(IHerdrContractTarget target)
    {
        if (target.IsReal && HerdrReleaseSession.Release is { } release)
        {
            var ping = target.ShouldBeOfType<RealHerdrContractTarget>().Info.ShouldNotBeNull();
            ping.Version.ShouldBe(release.Version);
            ping.Protocol.ShouldBe(release.Protocol);
        }
    }

    /// <summary>The prefix of every contract target's temp root; cleanup refuses any other path.</summary>
    internal static string RootPrefix => Path.Combine(Path.GetTempPath(), "antiphon-herdr-contract-");

    internal static string NewRoot() => RootPrefix + Guid.NewGuid().ToString("N")[..12];

    /// <summary>A pane, tab or workspace id that no target has handed out: the given live id with a suffix.</summary>
    internal static string Unknown(string liveId) => liveId + "9999";
}

/// <summary>The fake target: <see cref="FakeHerdrServer"/> on its own per-test endpoint.</summary>
internal sealed class FakeHerdrContractTarget : IHerdrContractTarget
{
    // pane.send_text reaches the visible screen as on real herdr (the revision row types a marker).
    public FakeHerdrServer Fake { get; } = new() { EchoSendTextToScreen = true };
    public string Name { get; }
    public bool IsReal => false;
    public int Protocol => Fake.PingProtocol;
    public HerdrClient Client { get; }
    public string Root { get; } = HerdrContractTargets.NewRoot();
    public IProcessLivenessProbe? ProcessProbe { get; } = new PowershellProcessProbe();

    public FakeHerdrContractTarget(FakeHerdrProfile? profile = null, string name = HerdrContractTargets.Fake)
    {
        Name = name;
        Fake.Profile = profile ?? FakeHerdrProfile.V082;
        // A contract target reaches any herdr version (AllowUnverifiedProtocol defaults true): the suite is how a protocol
        // joins the verified range (HerdrProtocols.NewestVerified).
        Client = new HerdrClient(new HerdrSettings { Enabled = true, Session = Fake.Session, SocketPath = Fake.EndpointPath, AllowUnverifiedProtocol = true });
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Root);
        Fake.Start();
        await Fake.WaitUntilListeningAsync(cancellationToken);
    }

    public Task ArrangeForegroundChildAsync(string paneId, CancellationToken cancellationToken)
    {
        Fake.SetPaneProcessInfo(paneId, 4242, [(4243, "pwsh.exe", new[] { "pwsh", "-NoExit" }, Root)]);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await Fake.DisposeAsync();
        var root = Path.GetFullPath(Root);
        if (!root.StartsWith(HerdrContractTargets.RootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unsafe Herdr contract cleanup: " + root);
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}

/// <summary>
/// The real target: the installed stock herdr.exe (or <see cref="ExeOverrideEnv"/>, for a candidate build before
/// it is installed) as <c>herdr --session &lt;unique&gt; server</c>, with APPDATA, LOCALAPPDATA, USERPROFILE and
/// HOME pointed at the owned root and the provider and socket variables removed, the shape
/// <see cref="HerdrPaneDisposalGuardedLiveTests.LiveFixture"/> measured. Its pipe is unique, so the operator's
/// herdr is never dialled. Dispose kills any child this target itself observed in its own panes (only while its pid
/// still has the StartTime recorded at observation) and this exact server process tree; the root (with
/// server-output.txt) is kept as evidence, as the live fixture does.
/// </summary>
internal sealed class RealHerdrContractTarget : IHerdrContractTarget
{
    public const string ExeOverrideEnv = "ANTIPHON_HERDR_EXE";

    private readonly string _session = "c17b-" + Guid.NewGuid().ToString("N");
    private readonly List<(int Pid, DateTime StartTime)> _observedChildren = [];
    private Process? _server;
    private Task<string>? _stdout, _stderr;

    /// <summary>The candidate herdr.exe named by <see cref="ExeOverrideEnv"/>, or null when it is unset.</summary>
    public static string? ExeOverride =>
        Environment.GetEnvironmentVariable(ExeOverrideEnv) is { Length: > 0 } candidate ? candidate : null;

    public static string ExecutablePath =>
        HerdrReleaseSession.Pin is null
            ? HerdrReleaseMatrix.Candidate(ExeOverride, HerdrPaneDisposalGuardedLiveTests.LiveFixture.InstalledExecutablePath)
            : HerdrReleaseSession.Executable ?? throw new InvalidOperationException("No admitted Herdr executable.");

    public string Name => HerdrContractTargets.Real;
    public bool IsReal => true;
    public HerdrClient Client { get; private set; } = null!;
    public string Root { get; } = HerdrContractTargets.NewRoot();
    public IProcessLivenessProbe? ProcessProbe => null;
    public HerdrServerInfo? Info { get; private set; }
    public int Protocol => Info.ShouldNotBeNull("the real target has not started").Protocol;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // The same gate as the row's own call: a missing ANTIPHON_HERDR_EXE candidate fails, a missing install skips.
        HerdrContractTargets.SkipIfNotEligible(HerdrContractTargets.Real);
        var executable = ExecutablePath;
        Directory.CreateDirectory(Root);
        var config = Path.Combine(Root, "config.toml");
        await File.WriteAllTextAsync(config,
            "onboarding = false\n[terminal]\ndefault_shell = 'pwsh.exe'\nshell_mode = 'non_login'\n[update]\nversion_check = false\nmanifest_check = false\n",
            cancellationToken);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Root,
        };
        foreach (var arg in new[] { "--session", _session, "server" })
            start.ArgumentList.Add(arg);
        start.Environment["APPDATA"] = Root;
        start.Environment["LOCALAPPDATA"] = Root;
        start.Environment["USERPROFILE"] = Root;
        start.Environment["HOME"] = Root;
        start.Environment["HERDR_CONFIG_PATH"] = config;
        foreach (var key in new[]
                 {
                     "HERDR_SOCKET_PATH", "HERDR_SESSION", "ANTIPHON_TASK_TOKEN", "OPENAI_API_KEY", "ANTHROPIC_API_KEY",
                     "XAI_API_KEY", "GROK_HOME", "CODEX_HOME", "CLAUDE_CONFIG_DIR",
                 })
        {
            start.Environment.Remove(key);
        }

        _server = Process.Start(start)!;
        _stdout = _server.StandardOutput.ReadToEndAsync(CancellationToken.None);
        _stderr = _server.StandardError.ReadToEndAsync(CancellationToken.None);
        Client = new HerdrClient(
            new HerdrSettings { Enabled = true, Session = _session, ConnectTimeoutMs = 100, AllowUnverifiedProtocol = true },
            Path.Combine(Root, "herdr", "sessions", _session, "herdr.sock"));
        for (var i = 0; i < 100 && Info is null; i++)
        {
            if (_server.HasExited)
                throw new InvalidOperationException("Owned Herdr exited: " + await _stderr);
            try { Info = await Client.ConnectAndValidateAsync(cancellationToken); }
            catch (HerdrBackendUnavailableException) { await Task.Delay(50, cancellationToken); }
        }

        Info.ShouldNotBeNull("the owned isolated herdr never answered ping");
        var release = HerdrReleaseSession.Release;
        HerdrReleaseMatrix.RequireReady(Info, $"{_server.Id}:{_server.StartTime.ToUniversalTime().Ticks}", release);
        Console.WriteLine($"Herdr target={release?.Version ?? "candidate"} sha256={release?.ArchiveSha256 ?? "unpinned"} "
            + $"version={Info.Version} protocol={Info.Protocol} owned=true");
    }

    public async Task ArrangeForegroundChildAsync(string paneId, CancellationToken cancellationToken)
    {
        var shell = (await Client.PaneProcessInfoAsync(paneId, cancellationToken)).ShellPid;
        await Client.PaneSendTextAsync(paneId, "pwsh -NoLogo -NoProfile -NoExit", cancellationToken);
        await Client.PaneSendKeysAsync(paneId, ["Enter"], cancellationToken);
        HerdrPaneProcessInfo? last = null;
        for (var i = 0; i < 200; i++)
        {
            var info = last = await Client.PaneProcessInfoAsync(paneId, cancellationToken);
            var children = (info.ForegroundProcesses ?? []).Where(p => p.Pid != (info.ShellPid ?? shell)).ToList();
            if (children.Count > 0)
            {
                foreach (var child in children)
                    ObserveChild(child.Pid);
                return;
            }

            await Task.Delay(50, cancellationToken);
        }

        // The evidence tells a typed line that never ran (the screen) from a child process_info does not report.
        var screen = (await Client.PaneReadAsync(paneId, "visible", stripAnsi: true, lines: null, cancellationToken)).Text;
        var foreground = string.Join("; ", (last?.ForegroundProcesses ?? []).Select(p => $"{p.Pid} {p.Name}"));
        throw new InvalidOperationException(
            $"The typed pwsh never became a foreground child of pane {paneId}. Last foreground: [{foreground}] "
            + $"(shell {last?.ShellPid}, group {last?.ForegroundProcessGroupId}). Visible screen:\n{screen}");
    }

    /// <summary>
    /// Records a child pid with its process StartTime, read now while the pane still lists it, so dispose can tell
    /// this process from a later one that reuses the pid. A pid whose StartTime cannot be read is not recorded: the
    /// server tree kill in <see cref="DisposeAsync"/> already covers the pane's descendants.
    /// </summary>
    private void ObserveChild(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var started = process.StartTime;
            lock (_observedChildren)
                _observedChildren.Add((pid, started));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception
                                       or NotSupportedException)
        {
            Console.WriteLine($"Herdr contract real target {_session}: child pid {pid} not recorded ({ex.GetType().Name}: {ex.Message})");
        }
    }

    public async ValueTask DisposeAsync()
    {
        (int Pid, DateTime StartTime)[] observed;
        lock (_observedChildren)
            observed = [.. _observedChildren];
        foreach (var (pid, startTime) in observed)
        {
            // Only a pid this target saw in its own isolated herdr's pane, and only while it is still that process:
            // a reused pid has a different StartTime and is left alone.
            try
            {
                using var child = Process.GetProcessById(pid);
                if (child.HasExited)
                    continue;
                if (child.StartTime != startTime)
                {
                    Console.WriteLine(
                        $"Herdr contract real target {_session}: pid {pid} now started {child.StartTime:O}, observed {startTime:O}; not killed (pid reuse)");
                    continue;
                }

                child.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception
                                           or NotSupportedException)
            {
                // Already gone, or no longer readable: the server tree kill below still covers the pane's descendants.
                Console.WriteLine($"Herdr contract real target {_session}: pid {pid} not killed ({ex.GetType().Name}: {ex.Message})");
            }
        }

        if (_server is not null)
        {
            // This exact Process was created by this target with an isolated home and a unique pipe.
            if (!_server.HasExited)
            {
                _server.Kill(entireProcessTree: true);
                await _server.WaitForExitAsync();
            }

            await File.WriteAllTextAsync(Path.Combine(Root, "server-output.txt"), (await _stdout!) + (await _stderr!));
            _server.Dispose();
        }
    }
}
