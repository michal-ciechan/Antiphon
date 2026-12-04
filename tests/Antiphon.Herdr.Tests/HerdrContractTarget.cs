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
/// Real herdr does some things by itself that the fake only does when scripted (a foreground child after a typed
/// command, the <c>pane_closed</c> history, the subscribe rejection for an unknown pane). The <c>Arrange*</c>
/// members carry that difference: on the real target they wait for herdr's own behaviour (or do nothing); on the
/// fake they script the model. A row then asserts the same expectation on both, so the real run fails loudly where
/// the fake's model is wrong.
/// </para>
/// </summary>
internal interface IHerdrContractTarget : IAsyncDisposable
{
    /// <summary><see cref="HerdrContractTargets.Fake"/> or <see cref="HerdrContractTargets.Real"/>.</summary>
    string Name { get; }

    bool IsReal { get; }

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

    /// <summary>
    /// Records that <paramref name="paneId"/> was closed, for the <c>pane_closed</c> replay row. Real herdr keeps the
    /// history itself (measured E5, CARD-0162); the fake replays only what it is told.
    /// </summary>
    void ArrangePaneClosedHistory(string paneId, string workspaceId);

    /// <summary>
    /// Prepares an <c>events.subscribe</c> that names an unknown pane. Real herdr rejects it by itself (measured E2);
    /// the fake rejects only the pane it is told to.
    /// </summary>
    void ArrangeUnknownSubscribePane(string paneId);
}

/// <summary>The two contract targets and their gate (slice 17b).</summary>
internal static class HerdrContractTargets
{
    public const string Fake = "fake";
    public const string Real = "real";

    /// <summary>
    /// The fake target always runs. The real target needs exactly what the isolated installed-Herdr live classes
    /// need today (<see cref="HerdrPaneDisposalGuardedLiveTests.LiveFixture.EnsureEligible"/>): the headed opt-in
    /// flag and an installed stock herdr.exe. Decided before any directory or process exists.
    /// </summary>
    public static void SkipIfNotEligible(string target)
    {
        if (target == Fake)
            return;
        if (target != Real)
            throw new ArgumentOutOfRangeException(nameof(target), target, "unknown Herdr contract target");
        if (!OperatingSystem.IsWindows())
            throw new SkipTestException("The real Herdr contract target is the installed Windows herdr.exe");
        HerdrPaneDisposalGuardedLiveTests.LiveFixture.EnsureEligible(
            Environment.GetEnvironmentVariable(HerdrLiveSession.EnvFlag), RealHerdrContractTarget.ExecutablePath);
    }

    public static async Task<IHerdrContractTarget> StartAsync(string target, CancellationToken cancellationToken)
    {
        SkipIfNotEligible(target);
        IHerdrContractTarget started = target == Real ? new RealHerdrContractTarget() : new FakeHerdrContractTarget();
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
    public string Name => HerdrContractTargets.Fake;
    public bool IsReal => false;
    public HerdrClient Client { get; }
    public string Root { get; } = HerdrContractTargets.NewRoot();
    public IProcessLivenessProbe? ProcessProbe { get; } = new PowershellProcessProbe();

    public FakeHerdrContractTarget() =>
        Client = new HerdrClient(new HerdrSettings { Enabled = true, Session = Fake.Session, SocketPath = Fake.EndpointPath });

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

    public void ArrangePaneClosedHistory(string paneId, string workspaceId) =>
        Fake.AddReplayPaneClosed(paneId, workspaceId);

    public void ArrangeUnknownSubscribePane(string paneId) => Fake.RejectSubscribePaneId = paneId;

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
/// herdr is never dialled. Dispose kills this exact server process tree and any child pid this target itself
/// observed in its own panes; the root (with server-output.txt) is kept as evidence, as the live fixture does.
/// </summary>
internal sealed class RealHerdrContractTarget : IHerdrContractTarget
{
    public const string ExeOverrideEnv = "ANTIPHON_HERDR_EXE";

    private readonly string _session = "c17b-" + Guid.NewGuid().ToString("N");
    private readonly List<int> _observedChildren = [];
    private Process? _server;
    private Task<string>? _stdout, _stderr;

    public static string ExecutablePath =>
        Environment.GetEnvironmentVariable(ExeOverrideEnv) is { Length: > 0 } candidate
            ? candidate
            : HerdrPaneDisposalGuardedLiveTests.LiveFixture.InstalledExecutablePath;

    public string Name => HerdrContractTargets.Real;
    public bool IsReal => true;
    public HerdrClient Client { get; private set; } = null!;
    public string Root { get; } = HerdrContractTargets.NewRoot();
    public IProcessLivenessProbe? ProcessProbe => null;
    public HerdrServerInfo? Info { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var executable = ExecutablePath;
        HerdrPaneDisposalGuardedLiveTests.LiveFixture.EnsureEligible(
            Environment.GetEnvironmentVariable(HerdrLiveSession.EnvFlag), executable);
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
            new HerdrSettings { Enabled = true, Session = _session, ConnectTimeoutMs = 100 },
            Path.Combine(Root, "herdr", "sessions", _session, "herdr.sock"));
        for (var i = 0; i < 100 && Info is null; i++)
        {
            if (_server.HasExited)
                throw new InvalidOperationException("Owned Herdr exited: " + await _stderr);
            try { Info = await Client.ConnectAndValidateAsync(cancellationToken); }
            catch (HerdrBackendUnavailableException) { await Task.Delay(50, cancellationToken); }
        }

        Info.ShouldNotBeNull("the owned isolated herdr never answered ping");
        Info.InstanceId.ShouldNotBeNull().ShouldStartWith(_server.Id + ":");
        Console.WriteLine(
            $"Herdr contract real target {_session}: version={Info.Version} protocol={Info.Protocol} instance={Info.InstanceId} root={Root}");
    }

    public async Task ArrangeForegroundChildAsync(string paneId, CancellationToken cancellationToken)
    {
        var shell = (await Client.PaneProcessInfoAsync(paneId, cancellationToken)).ShellPid;
        await Client.PaneSendTextAsync(paneId, "pwsh -NoLogo -NoProfile -NoExit", cancellationToken);
        await Client.PaneSendKeysAsync(paneId, ["Enter"], cancellationToken);
        for (var i = 0; i < 200; i++)
        {
            var info = await Client.PaneProcessInfoAsync(paneId, cancellationToken);
            var children = (info.ForegroundProcesses ?? []).Where(p => p.Pid != (info.ShellPid ?? shell)).ToList();
            if (children.Count > 0)
            {
                lock (_observedChildren)
                    _observedChildren.AddRange(children.Select(p => p.Pid));
                return;
            }

            await Task.Delay(50, cancellationToken);
        }

        throw new InvalidOperationException($"The typed pwsh never became a foreground child of pane {paneId}.");
    }

    public void ArrangePaneClosedHistory(string paneId, string workspaceId)
    {
        // Real herdr keeps its own pane_closed history.
    }

    public void ArrangeUnknownSubscribePane(string paneId)
    {
        // Real herdr rejects an unknown pane by itself.
    }

    public async ValueTask DisposeAsync()
    {
        int[] observed;
        lock (_observedChildren)
            observed = [.. _observedChildren];
        foreach (var pid in observed)
        {
            // Only a pid this target saw in its own isolated herdr's pane.
            try
            {
                using var child = Process.GetProcessById(pid);
                if (!child.HasExited)
                    child.Kill(entireProcessTree: true);
            }
            catch (ArgumentException)
            {
                // already gone
            }
            catch (InvalidOperationException)
            {
                // already gone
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
