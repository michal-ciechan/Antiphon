using System.Diagnostics;
using Antiphon.Agents.Pty;
using Antiphon.FakeLlmApi;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core.Exceptions;

namespace Antiphon.Agents.Codex.Tests;

/// <summary>
/// Herdr/Codex extraction slice 18 (owner direction 2026-12-04): one Codex the contract suite
/// (<see cref="CodexContractTests"/>, <see cref="CodexComposerContractTests"/>) runs the same body against. The fake
/// target is the FakeCodex apphost (tests/Antiphon.FakeCodex, staged as <c>fakecodex/</c>); the real target is the
/// installed codex CLI (<see cref="HeadedCodexGate.ResolveCodex"/>, or <see cref="HeadedCodexGate.ExeOverrideEnv"/> for a
/// candidate build). Everything else is shared and is the production path: an owned FakeLlmApiServer as the model
/// provider through <see cref="RealCliStubEnv.ForCodex"/> (a disposable CODEX_HOME and the five <c>-c</c> provider
/// overrides, so no row spends a real model turn or reads the operator's Codex home), a fresh unique cwd that is its own
/// git repository (so the trust dialog shows and the tailer's C2 evidence is exact), an in-process session runner with the production Codex rollout
/// tailer (<see cref="DirectSessionRunnerClient"/>, modern ConPTY on Windows) and the production
/// <see cref="RunnerCodexAdapter"/>.
/// <para>
/// The two targets differ only in the executable. Nothing is scripted per target: the stub answers both the same way,
/// and FakeCodex reads the same arguments and environment the real CLI does. A green real row proves the fake faithful
/// for that behaviour; a red real row means fix the fake.
/// </para>
/// </summary>
internal abstract class CodexContractTarget : IAsyncDisposable
{
    private RealCliStubEnv.CodexLaunchOverlay? _overlay;
    private DirectSessionRunnerClient? _client;
    private RunnerCodexAdapter? _adapter;

    protected CodexContractTarget()
    {
        Root = CodexContractTargets.NewRoot();
        Directory.CreateDirectory(Root);
        Cwd = Directory.CreateDirectory(Path.Combine(Root, "cwd")).FullName;
    }

    /// <summary><see cref="CodexContractTargets.Fake"/> or <see cref="CodexContractTargets.Real"/>.</summary>
    public abstract string Name { get; }

    public abstract bool IsReal { get; }

    /// <summary>The owned temp root: the session cwd and the runner's session logs.</summary>
    public string Root { get; }

    /// <summary>
    /// A fresh directory no Codex has seen, made a git repository before the first launch so that launch shows the
    /// trust dialog. CARD-2500, measured on codex-cli 0.177.4 (Windows, modern ConPTY, 2026-12-15): Codex asks
    /// "Trust this folder?" only for a folder that has something to trust. A bare empty cwd went straight to the
    /// composer (startup classified Unknown, then Ready) with or without <c>--dangerously-bypass-approvals-and-sandbox</c>
    /// and with or without the PATH-alias warning. The same launch in a <c>git init</c> cwd, or in a cwd holding
    /// <c>.codex/config.toml</c> and <c>AGENTS.md</c>, showed the dialog, and answering it wrote
    /// <c>[projects.'&lt;cwd&gt;'] trust_level = "trusted"</c>. Every production cwd is a git worktree.
    /// </summary>
    public string Cwd { get; }

    /// <summary>The model the session is launched with (the boot-pointer canary's choice).</summary>
    public string Model { get; } =
        Environment.GetEnvironmentVariable("ANTIPHON_CODEX_CANARY_MODEL") is { Length: > 0 } model ? model : ModelAlias.Gpt62Sol;

    public FakeLlmApiServer Stub { get; private set; } = null!;

    /// <summary>The synthetic provider key; the stub sees it as the Bearer.</summary>
    public string SyntheticKey { get; } = $"stub-codex-{Guid.NewGuid():N}";

    public Guid SessionId { get; } = Guid.NewGuid();

    public DirectSessionRunnerClient Client => _client ?? throw new InvalidOperationException("no session started");

    public RunnerCodexAdapter Adapter => _adapter ?? throw new InvalidOperationException("no session started");

    /// <summary>The disposable CODEX_HOME the overlay owns (rollouts and the trust decision land here).</summary>
    public string CodexHome => _overlay?.Env["CODEX_HOME"] ?? throw new InvalidOperationException("not started");

    /// <summary>The executable and argv prefix that runs this target's codex with <paramref name="codexArgs"/>.</summary>
    protected abstract (string App, string[] Args) BuildLaunch(IReadOnlyList<string> codexArgs);

    /// <summary>Starts the stub provider and creates the disposable CODEX_HOME. Every row calls this first.</summary>
    public async Task StartProviderAsync(CancellationToken cancellationToken)
    {
        Stub = await FakeLlmApiServer.StartAsync(new FakeLlmApiOptions { Codex = true }, cancellationToken);
        _overlay = RealCliStubEnv.ForCodex(Stub.BaseUrl, SyntheticKey);
    }

    /// <summary>
    /// Launches the interactive session through the production adapter. <paramref name="pasteBurst"/> false is the
    /// production launch (<see cref="CodexLaunchArgs.DisablePasteBurst"/>, CARD-0133); true is the shape
    /// CodexComposerCanaryTests measured the composer in (paste burst on).
    /// </summary>
    public async Task StartSessionAsync(bool pasteBurst, CancellationToken cancellationToken)
    {
        if (_overlay is null)
            await StartProviderAsync(cancellationToken);
        await InitGitRepositoryAsync(Cwd, cancellationToken);
        var codexArgs = new List<string>
        {
            "--no-alt-screen", "--dangerously-bypass-approvals-and-sandbox", "--model", Model,
            CodexLaunchArgs.ConfigFlag, CodexLaunchArgs.ReasoningEffortOverride(AgentModelLevel.Low),
        };
        if (!pasteBurst)
            codexArgs.AddRange([CodexLaunchArgs.ConfigFlag, CodexLaunchArgs.DisablePasteBurst]);
        codexArgs.AddRange(
        [
            CodexLaunchArgs.ConfigFlag, CodexLaunchArgs.DisableUpdateCheck,
            CodexLaunchArgs.ConfigFlag, $"chatgpt_base_url=\"{Stub.BaseUrl}\"",
            CodexLaunchArgs.ConfigFlag, "analytics.enabled=false",
        ]);
        codexArgs.AddRange(_overlay!.Args);
        var (app, args) = BuildLaunch(codexArgs);
        var env = new Dictionary<string, string>(_overlay.Env, StringComparer.OrdinalIgnoreCase)
        {
            ["TERM"] = "xterm-256color",
            ["NO_PROXY"] = "127.0.0.1,localhost",
        };

        var options = Options.Create(new AgentRegistrySettings
        {
            DefaultDefinition = "codex",
            Definitions = { ["codex"] = new AgentDefinition { Kind = "Codex", Exe = app } },
            CodexReadyQuietPeriodMs = 1_000,
            CodexReadyMaxWaitMs = 60_000,
            CodexDoneQuietPeriodMs = 3_000,
            CodexDoneMaxWaitMs = 120_000,
        });
        var requestedBackend = OperatingSystem.IsWindows() ? "modern" : null;
        _client = new DirectSessionRunnerClient(Path.Combine(Root, "runner"), ptyBackend: requestedBackend, codexTranscript: true);
        _adapter = new RunnerCodexAdapter(_client, options);
        await _adapter.StartAsync(
            new AgentLaunchSpec("codex", AgentKind.Codex, app, args, env, Cwd, 120, 30, SessionId: SessionId),
            cancellationToken);
        // The former CodexComposerCanaryTests' check: the deployment runs modern ConPTY (ADR 0002), and a quiet fallback
        // to the inbox conhost would measure the wrong pty. Windows only; elsewhere the backend is the Unix pty.
        if (requestedBackend == "modern")
        {
            _client.ActualBackend.ShouldBe(PtyBackend.ModernConPty,
                $"[{Name}] modern ConPTY was requested; measuring the inbox conhost would measure the wrong pty");
        }
        Console.WriteLine($"Codex contract {Name} target: app={app} root={Root} codexHome={CodexHome}");
    }

    /// <summary>
    /// <c>git init</c> in the cwd, once, before the first launch (see <see cref="Cwd"/>). The repository is empty: no
    /// commit, no identity, nothing a row reads.
    /// </summary>
    private static async Task InitGitRepositoryAsync(string cwd, CancellationToken cancellationToken)
    {
        if (Directory.Exists(Path.Combine(cwd, ".git")))
            return;
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in new[] { "init", "--quiet", cwd })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git init did not start");
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        process.ExitCode.ShouldBe(0, $"git init {cwd}: {await stderr}");
    }

    /// <summary>The command that prints this target's <c>--version</c> banner (with the owned CODEX_HOME).</summary>
    public (string App, string[] Args, IReadOnlyDictionary<string, string> Env) VersionCommand()
    {
        var (app, args) = BuildLaunch(["--version"]);
        return (app, args, _overlay?.Env ?? throw new InvalidOperationException("not started"));
    }

    /// <summary>Raw bytes into the session's pty, as the queue's own writes reach it.</summary>
    public Task WriteAsync(string input, CancellationToken cancellationToken) =>
        Client.SendInputAsync(SessionId, input, cancellationToken);

    /// <summary>The UserPrompt rows the production tailer and normalizer produced from the rollout.</summary>
    public async Task<IReadOnlyList<SessionRunnerTranscriptEvent>> UserPromptsAsync(CancellationToken cancellationToken)
    {
        var transcript = await Client.GetTranscriptAsync(SessionId, cancellationToken);
        return transcript.Entries.Where(e => e.Kind == TranscriptKinds.UserPrompt).ToList();
    }

    public async Task<SessionRunnerTranscriptEvent?> WaitForPromptAsync(
        string marker, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var row = (await UserPromptsAsync(cancellationToken))
                .FirstOrDefault(e => e.Text?.Contains(marker, StringComparison.Ordinal) == true);
            if (row is not null)
                return row;
            await Task.Delay(250, cancellationToken);
        }
        return null;
    }

    /// <summary>Waits until the session's output sequence has not moved for <paramref name="quiet"/>.</summary>
    public async Task WaitForQuietAsync(TimeSpan quiet, TimeSpan max, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + max;
        var last = -1L;
        var since = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            var mark = (await Client.GetSnapshotAsync(SessionId, cancellationToken)).LastSequence;
            if (mark != last)
            {
                last = mark;
                since = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - since >= quiet)
            {
                return;
            }
            await Task.Delay(100, cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_adapter is not null)
        {
            try { await _adapter.KillAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Console.WriteLine($"Codex contract {Name}: kill failed: {ex.Message}"); }
            await _adapter.DisposeAsync();
        }
        if (_client is not null)
            await _client.DisposeAsync();
        if (Stub is not null)
            await Stub.DisposeAsync();
        _overlay?.Dispose();
        if (IsReal)
        {
            Console.WriteLine($"Codex contract real target: evidence kept at {Root}");
            return;
        }
        var root = Path.GetFullPath(Root);
        if (!root.StartsWith(CodexContractTargets.RootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unsafe Codex contract cleanup: " + root);
        // The cwd is a git repository (CARD-2500): its tree can hold read-only files, which a raw recursive
        // Directory.Delete cannot remove on Windows.
        if (Directory.Exists(root)) ReadOnlyDirectory.Delete(root);
    }
}

/// <summary>The fake target: the FakeCodex apphost.</summary>
internal sealed class FakeCodexContractTarget : CodexContractTarget
{
    public static string ExecutablePath => TestHelperOutput.PathOf(
        "Antiphon.FakeCodex", OperatingSystem.IsWindows() ? "fakecodex.exe" : "fakecodex");

    public override string Name => CodexContractTargets.Fake;
    public override bool IsReal => false;

    protected override (string App, string[] Args) BuildLaunch(IReadOnlyList<string> codexArgs)
    {
        if (!File.Exists(ExecutablePath))
            throw new InvalidOperationException($"FakeCodex is not staged at {ExecutablePath}; build Antiphon.Agents.Codex.Tests.");
        return (ExecutablePath, codexArgs.ToArray());
    }
}

/// <summary>
/// The real target: the installed codex CLI as <see cref="HeadedCodexGate"/> resolves it (the vendored native
/// codex.exe first, then the npm shim), launched the way the headed canaries launch it.
/// </summary>
internal sealed class RealCodexContractTarget : CodexContractTarget
{
    public override string Name => CodexContractTargets.Real;
    public override bool IsReal => true;

    protected override (string App, string[] Args) BuildLaunch(IReadOnlyList<string> codexArgs) =>
        HeadedCodexGate.BuildLaunch(HeadedCodexGate.ResolveOrThrow(), codexArgs.ToArray());
}

/// <summary>The contract targets and their gate (slice 18).</summary>
internal static class CodexContractTargets
{
    public const string Fake = "fake";
    public const string Real = "real";

    /// <summary>
    /// The fake target always runs (on Windows it needs ConPTY, which every supported Windows has). The real target is
    /// the real-CLI stub-proxy lane: <c>ANTIPHON_REAL_CLI_STUB_TESTS=1</c>, Windows and an installed codex
    /// (<see cref="RealCliStubGate.SkipIfNotEligibleCodex"/>); it skips without them. A candidate named by
    /// <see cref="HeadedCodexGate.ExeOverrideEnv"/> that does not exist is an operator error, so the opted-in real row
    /// fails naming it rather than falling back to the installed codex. Decided before any directory or process exists.
    /// </summary>
    public static void SkipIfNotEligible(string target)
    {
        if (target == Fake)
            return;
        if (target != Real)
            throw new ArgumentOutOfRangeException(nameof(target), target, "unknown Codex contract target");
        if (Environment.GetEnvironmentVariable(RealCliStubGate.EnvFlag) == "1"
            && Environment.GetEnvironmentVariable(HeadedCodexGate.ExeOverrideEnv) is { Length: > 0 } candidate
            && !File.Exists(candidate))
        {
            throw new InvalidOperationException(
                $"{HeadedCodexGate.ExeOverrideEnv} names a Codex candidate that does not exist: '{candidate}'. "
                + $"Fix or unset {HeadedCodexGate.ExeOverrideEnv}; the real contract rows do not fall back to the installed codex.");
        }

        RealCliStubGate.SkipIfNotEligibleCodex();
    }

    public static CodexContractTarget Create(string target)
    {
        SkipIfNotEligible(target);
        return target == Real ? new RealCodexContractTarget() : new FakeCodexContractTarget();
    }

    /// <summary>The prefix of every contract target's temp root; cleanup refuses any other path.</summary>
    internal static string RootPrefix => Path.Combine(Path.GetTempPath(), "antiphon-codex-contract-");

    internal static string NewRoot() => RootPrefix + Guid.NewGuid().ToString("N")[..12];

    /// <summary>Runs a short command to completion and returns its stdout (for the version row).</summary>
    internal static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string app, IEnumerable<string> args, IReadOnlyDictionary<string, string>? env, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(app)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        if (env is not null)
        {
            foreach (var (key, value) in env)
                start.Environment[key] = value;
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{app} did not start");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(budget.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            throw new System.TimeoutException($"{app} --version did not exit within 60 s");
        }
        return (process.ExitCode, await stdout, await stderr);
    }
}
