using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-0204: no test host in this assembly may reach the always-on production session-runner.
///
/// <para>Every <c>WebApplicationFactory&lt;Program&gt;</c> boots the REAL <c>Program</c> — hosted
/// services included — on top of the real <c>server/appsettings.json</c>, which names
/// <c>SessionRunner:BaseUrl = http://localhost:17204</c> and
/// <c>Delegation:CheckInterpreterWorkingDirectory = C:\logs\antiphon\check-interpreter</c>.
/// <c>AgentTaskCheckHostedService</c> then calls <c>CheckInterpreterProvisioner.EnsureAsync</c> at
/// startup, which creates the AlwaysOn check-interpreter agent and starts it IMMEDIATELY through
/// that URL. With <c>AntiphonWebAppFactory</c>'s <c>test-raw</c> definition the exe is
/// <c>cmd.exe</c>, so each boot left a detached <c>Antiphon.PtyHost</c> holding an interactive
/// <c>cmd.exe</c> on the production runner — a child that never exits, so the host's 24 h linger
/// clock never starts — while the owning <c>AgentSessions</c> row lived in a throwaway test schema
/// and vanished at dispose. Measured 2026-08-25: 187 such hosts, ~4 GB resident, one per factory
/// boot, reproduced deterministically by a single <c>HealthEndpointTests</c> run.</para>
///
/// <para>This guard is the assembly-wide belt: environment variables outrank <c>appsettings.json</c>
/// in the default configuration order, so every <c>Program</c> boot in this process — including
/// hosts that build a bare <c>WebApplicationFactory&lt;Program&gt;</c> without going through
/// <c>AntiphonWebAppFactory</c> (<c>SmokeTests</c>) — sees a dead runner URL and a disabled check
/// interpreter unless it explicitly configures otherwise. <c>AntiphonWebAppFactory</c> adds the
/// braces: the same values in-memory plus a refusing <see cref="ISessionRunnerClient"/>, so a
/// launch attempt inside a factory host is a loud exception naming this card, never a process.</para>
///
/// <para>Deliberately NOT a change to production code: the production runner does nothing wrong by
/// launching what it is asked to launch, and the reconciler's CARD-0056 rule that "unclaimed never
/// implies kill" is the reason these were never reaped automatically. The fix is that the tests
/// stop asking.</para>
/// </summary>
public class ProductionRunnerGuard
{
    /// <summary>
    /// A loopback port nothing listens on. Port 1 is reserved (tcpmux) and refuses instantly on
    /// Windows, so a code path that ignores the fake client and builds its own HttpClient fails in
    /// milliseconds with a connection error rather than hanging for a request timeout.
    /// </summary>
    public const string DeadRunnerBaseUrl = "http://127.0.0.1:1";

    public const string BaseUrlEnvVar = "SessionRunner__BaseUrl";
    public const string CheckInterpreterEnvVar = "Delegation__CheckInterpreterEnabled";
    public const string DiagnoseEnvVar = "Delegation__DiagnoseEnabled";
    public const string OutputDistillerEnvVar = "Delegation__OutputDistillerEnabled";
    public const string HangfireServerEnabledEnvVar = "Hangfire__ServerEnabled";
    public const string ZombieCensusEnabledEnvVar = "ZombieCensus__Enabled";
    public const string RepositoryGitMaintenanceEnabledEnvVar = "RepositoryGitMaintenance__Enabled";

    /// <summary>
    /// CARD-2816. Environment form of <c>Delegation:OrchestratorInstructions:Path</c>.
    /// </summary>
    public const string OrchestratorInstructionsPathEnvVar = "Delegation__OrchestratorInstructions__Path";

    /// <summary>CARD-2818. Environment form of <c>DataProtection:KeyRingPath</c>. Composition reads this before a factory's in-memory settings exist.</summary>
    public const string KeyRingPathEnvVar = "DataProtection__KeyRingPath";

    /// <summary>CARD-2818. Environment form of <c>Store:Root</c>.</summary>
    public const string StoreRootEnvVar = "Store__Root";

    /// <summary>CARD-2818. Environment form of <c>TeamHome:Push:KeyPath</c>.</summary>
    public const string PushKeyPathEnvVar = "TeamHome__Push__KeyPath";

    /// <summary>CARD-2818. Environment form of <c>Operator:TokenPath</c>.</summary>
    public const string OperatorTokenPathEnvVar = "Operator__TokenPath";

    /// <summary>One host's five user-data paths. The leaves match the factories that already name them.</summary>
    public readonly record struct HostDataPaths(
        string KeyRing, string Store, string PushKey, string OperatorToken, string Instructions);

    /// <summary>Paths under <paramref name="root"/> for a host that does not already use a different key-ring leaf.</summary>
    public static HostDataPaths For(string root) => new(
        Path.Combine(root, "data-protection-keys"),
        Path.Combine(root, "store"),
        Path.Combine(root, "web-push-vapid.json"),
        Path.Combine(root, "operator-token"),
        Path.Combine(root, "orchestrator", OrchestratorInstructionsFileName));

    private static readonly object UserDataGate = new();
    private static readonly string[] UserDataEnvVars =
    [
        KeyRingPathEnvVar,
        StoreRootEnvVar,
        PushKeyPathEnvVar,
        OperatorTokenPathEnvVar,
        OrchestratorInstructionsPathEnvVar,
    ];

    /// <summary>
    /// Leaf name of the instructions file. Matches <c>AntiphonDataPaths.OrchestratorInstructionsFileName</c>.
    /// Repeated here because this file is compiled into projects that do not reference the server.
    /// </summary>
    public const string OrchestratorInstructionsFileName = "ANTIPHON_ORCHESTRATOR_INSTRUCTIONS.md";

    /// <summary>The temp file this process's Program boots write. Empty until the guard runs.</summary>
    public static string OrchestratorInstructionsPath { get; private set; } = "";

    /// <summary>What this process inherited, kept so the log can name it.</summary>
    public static string? InheritedBaseUrl { get; private set; }

    public static void PointEveryProgramBootAwayFromTheProductionRunner()
    {
        InheritedBaseUrl = Environment.GetEnvironmentVariable(BaseUrlEnvVar);
        Environment.SetEnvironmentVariable(BaseUrlEnvVar, DeadRunnerBaseUrl);
        Environment.SetEnvironmentVariable(CheckInterpreterEnvVar, "false");
        Environment.SetEnvironmentVariable(DiagnoseEnvVar, "false");
        Environment.SetEnvironmentVariable(OutputDistillerEnvVar, "false");
        Environment.SetEnvironmentVariable(HangfireServerEnabledEnvVar, "false");
        Environment.SetEnvironmentVariable(ZombieCensusEnabledEnvVar, "false");
        Environment.SetEnvironmentVariable(RepositoryGitMaintenanceEnabledEnvVar, "false");
        var paths = For(Path.Combine(Path.GetTempPath(), "antiphon-test-data", Guid.NewGuid().ToString("N")));
        OrchestratorInstructionsPath = paths.Instructions;
        Assign(paths);
        Console.WriteLine(
            $"[CARD-0204] {BaseUrlEnvVar}={DeadRunnerBaseUrl}, {CheckInterpreterEnvVar}=false, "
            + $"{DiagnoseEnvVar}=false and {OutputDistillerEnvVar}=false for every Program boot in "
            + $"this assembly (inherited {BaseUrlEnvVar}='{InheritedBaseUrl ?? "<unset>"}') - test "
            + "hosts never launch on the production session-runner.");
        Console.WriteLine(
            $"[CARD-0298] {HangfireServerEnabledEnvVar}=false for every Program boot in this assembly "
            + "- test hosts never start a Hangfire worker (no WMI census, no production-runner list).");
        Console.WriteLine(
            $"[CARD-1222] {ZombieCensusEnabledEnvVar}=false for every Program boot in this assembly "
            + "- ZombieCensus:Enabled true off Windows fails startup validation.");
        Console.WriteLine(
            $"[CARD-2711] {RepositoryGitMaintenanceEnabledEnvVar}=false for every Program boot in this assembly "
            + "- its repository list defaults to the operator's C:\\src\\Antiphon checkout on Windows.");
        Console.WriteLine(
            $"[CARD-2816] {OrchestratorInstructionsPathEnvVar}={OrchestratorInstructionsPath} for every Program boot in this assembly "
            + "- test hosts never write the operator's orchestrator instructions file.");
        Console.WriteLine(
            $"[CARD-2818] {KeyRingPathEnvVar}={paths.KeyRing}, {StoreRootEnvVar}={paths.Store}, "
            + $"{PushKeyPathEnvVar}={paths.PushKey}, {OperatorTokenPathEnvVar}={paths.OperatorToken} "
            + "for every Program boot in this assembly - test hosts never write the operator's key ring, store, push key or operator token.");
    }

    /// <summary>
    /// Point the process environment at <paramref name="paths"/> for <paramref name="body"/> only.
    /// Composition reads the key ring before a factory's in-memory settings exist, and
    /// <c>WebApplication.CreateBuilder</c> loads the environment at that moment.
    /// The lock is held until the host build returns, which is still inside startup, so a second
    /// boot cannot replace the paths before the first one has read them. The previous values
    /// (the assembly belt) are put back afterwards.
    /// </summary>
    public static T WithHostDataPaths<T>(HostDataPaths paths, Func<T> body)
    {
        lock (UserDataGate)
        {
            var previous = Snapshot();
            try
            {
                Assign(paths);
                return body();
            }
            finally
            {
                Restore(previous);
            }
        }
    }

    /// <summary>The configuration keys, with colons, for the same paths <see cref="Assign"/> puts in the environment.</summary>
    public static void Bind(HostDataPaths paths, Action<string, string> set)
    {
        set(KeyRingPathEnvVar.Replace("__", ":", StringComparison.Ordinal), paths.KeyRing);
        set(StoreRootEnvVar.Replace("__", ":", StringComparison.Ordinal), paths.Store);
        set(PushKeyPathEnvVar.Replace("__", ":", StringComparison.Ordinal), paths.PushKey);
        set(OperatorTokenPathEnvVar.Replace("__", ":", StringComparison.Ordinal), paths.OperatorToken);
        set(OrchestratorInstructionsPathEnvVar.Replace("__", ":", StringComparison.Ordinal), paths.Instructions);
    }

    private static void Assign(HostDataPaths paths)
    {
        Environment.SetEnvironmentVariable(KeyRingPathEnvVar, paths.KeyRing);
        Environment.SetEnvironmentVariable(StoreRootEnvVar, paths.Store);
        Environment.SetEnvironmentVariable(PushKeyPathEnvVar, paths.PushKey);
        Environment.SetEnvironmentVariable(OperatorTokenPathEnvVar, paths.OperatorToken);
        Environment.SetEnvironmentVariable(OrchestratorInstructionsPathEnvVar, paths.Instructions);
    }

    private static string?[] Snapshot()
    {
        var previous = new string?[UserDataEnvVars.Length];
        for (var i = 0; i < UserDataEnvVars.Length; i++)
            previous[i] = Environment.GetEnvironmentVariable(UserDataEnvVars[i]);
        return previous;
    }

    private static void Restore(string?[] previous)
    {
        for (var i = 0; i < UserDataEnvVars.Length; i++)
            Environment.SetEnvironmentVariable(UserDataEnvVars[i], previous[i]);
    }
}

/// <summary>
/// The <see cref="ISessionRunnerClient"/> a factory host gets instead of the HTTP client. Lists
/// nothing, streams nothing, and REFUSES to start a session — recording the attempt so a test can
/// assert that booting the host launched nothing anywhere.
/// </summary>
public sealed class RefusingSessionRunnerClient : ISessionRunnerClient
{
    private readonly List<(Guid SessionId, AgentLaunchSpec Spec)> _launchAttempts = [];

    /// <summary>Every <see cref="StartAsync"/> call this host made, in order.</summary>
    public IReadOnlyList<(Guid SessionId, AgentLaunchSpec Spec)> LaunchAttempts
    {
        get { lock (_launchAttempts) return _launchAttempts.ToList(); }
    }

    private int _listCalls;

    public int ListCalls
    {
        get { lock (_launchAttempts) return _listCalls; }
    }

    public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct)
    {
        lock (_launchAttempts) _listCalls++;
        return Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
    }

    public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
    {
        lock (_launchAttempts)
            _launchAttempts.Add((sessionId, spec));
        throw new InvalidOperationException(
            $"CARD-0204: a test host tried to start session {sessionId} ({spec.Exe} in {spec.Cwd}) "
            + "on a session-runner. AntiphonWebAppFactory hosts never launch real processes; a test "
            + "that needs a live session uses DirectSessionRunnerClient or the E2E fixture's "
            + "isolated runner.");
    }

    public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException(Reason);

    public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException(Reason);

    public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException(Reason);

    public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException(Reason);

    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
        throw new NotSupportedException(Reason);

    public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException(Reason);

    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
        throw new NotSupportedException(Reason);

    public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException(Reason);

    public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // An empty stream, not an exception: the event pump is switched off in the factory, but a
        // pump that does run must see "connected, nothing happening" rather than log an error a
        // second forever.
        await Task.CompletedTask;
        yield break;
    }

    private const string Reason =
        "CARD-0204: AntiphonWebAppFactory hosts have no session-runner; this host never started a session.";

    public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
        Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

    public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

    public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerTranscriptRangePage?>(null);

    public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
        Task.FromResult(new HerdrPlacementCheckResult("create"));
}

/// <summary>
/// CARD-0298: factory hosts must not enumerate Win32_Process. A call is a loud exception so a
/// test that re-enables the Hangfire worker cannot silently WMI-scan the developer machine.
/// </summary>
public sealed class RefusingZombieProcessCensus : IZombieProcessCensus
{
    private int _calls;

    public int Calls => _calls;

    public Task<IReadOnlyList<ZombieOsProcess>> SnapshotAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        throw new InvalidOperationException(
            "CARD-0298: a test host tried to run the OS zombie census. AntiphonWebAppFactory "
            + "hosts never enumerate Win32_Process or call the production session-runner.");
    }
}
