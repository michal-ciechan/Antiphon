using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

/// <summary>
/// CARD-1677 S2. One registered temp family: an exact regex anchored by <c>^</c> and <c>\z</c> (never <c>$</c>, which also
/// matches before a final line feed) over a top-level temp name (or, with
/// <see cref="Container"/>, over <c>&lt;container&gt;/&lt;child&gt;</c> at depth 2), and the repository file whose
/// <see cref="Literal"/> creates it. <see cref="Producer"/> is null for the CLI harness family (D-12),
/// the .NET SDK empty-directory family (CARD-1981), and the four historical clone families (CARD-2126).
/// The harness and SDK families stay off unless flagged. The historical families are on, wait 48 hours,
/// and use <see cref="InventoryCeiling"/> instead of the global 1 GiB walk.
/// </summary>
public sealed record TempFamily(
    string Id, string Pattern, string? Producer, string? Literal, string Sample,
    string? Container = null, bool DefaultEnabled = true, bool RequiresMirrorAbsent = false,
    int MinAgeHours = 0, bool FilesOnly = false, long? InventoryCeiling = null)
{
    private Regex? _regex;

    public Regex Regex => _regex ??= new Regex(Pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}

/// <summary>
/// CARD-1677 S2. Runner-side ceilings. A request's per-tick bounds are clamped to <see cref="MaxEntries"/> and
/// <see cref="MaxBytes"/>; an entry over <see cref="InventoryEntries"/> entries or <see cref="InventoryBytes"/> is refused.
/// </summary>
public sealed record TempSweepLimits(int MaxEntries = 200, long MaxBytes = 21_474_836_480, int InventoryEntries = 100_000,
    long InventoryBytes = 1_073_741_824)
{
    /// <summary>The sweep starts no new removal past this.</summary>
    public TimeSpan TimeBudget { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Kept candidates beyond this are counted, not listed (the response says Truncated).</summary>
    public int MaxReportedKept { get; init; } = 500;

    /// <summary>The bounded byte count of unregistered names, across the whole sweep.</summary>
    public int UnregisteredWalkEntries { get; init; } = 200_000;
}

/// <summary>
/// CARD-1677 S2 (plan §3.5). A bounded sweep of the runner's temp root that can act only on a REGISTERED
/// family name (top level only; <c>claude-scratch</c> at depth 2 under its container), and only when the
/// entry is not denied, its family is switched on, it is not a symlink, the runner uid owns it and every
/// descendant, it is within the inventory limit, its newest regular-file write is older than the request's
/// age, and the fail-closed holder scan is complete and finds no holder. Every other name is reported as
/// <c>unregistered</c> (count and bytes per normalized prefix) and never touched. DryRun never deletes.
/// Deletion goes through <see cref="RunnerWorkspaceNoFollowDelete"/> (descriptor-relative, never follows a
/// link: an inner symlink is unlinked itself). Any doubt keeps the entry with a reason.
/// A <c>dotnet-diagnostic-{pid}-{start}-socket</c> leaf is the one denied prefix that can be removed,
/// and only when the named process is gone and this network namespace has no listener for it.
/// </summary>
public sealed class RunnerTempSweep
{
    public const string ClaudeScratch = "claude-scratch";
    public const string ClaudeContainer = "claude-1654";
    public const string ReviewClone = "review-clone";
    public const string SessionAnsi = "session-ansi";
    public const string DotnetSdkEmpty = "dotnet-sdk-empty";
    public const string LandClone = "land-clone";
    public const string MasterClone = "master-clone";
    public const string RcCheckout = "rc-checkout";
    public const string CardWt = "card-wt";
    internal const string DiagnosticSocket = "dotnet-diagnostic-socket";
    private const int DotnetSdkEmptyUid = 1654;

    /// <summary>
    /// The shipped family table (plan §3.5). The <c>pty-test-root</c> alternation equals
    /// <c>TestSessionLogRoot.KnownPrefixes</c> (V-48b); each producer file still contains its literal (V-48).
    /// </summary>
    internal static IReadOnlyList<TempFamily> RegisteredFamilies { get; } =
    [
        new("c487-probe", "^c487-probe-[0-9a-f]{32}\\z",
            "tests/Antiphon.Tests/TestHelpers/TestClassificationPolicyTests.cs", "\"c487-probe-\"",
            "c487-probe-0123456789abcdef0123456789abcdef"),
        // The "c487" family (c487-<guid>, New-C487Root's default root) left the table with its producer,
        // scripts/lib/c487-harness.ps1 (unit 62 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md): a
        // family without a producer pin is never swept, so an old c487-<guid> root is reported as unregistered.
        new("pty-test-root",
            "^antiphon-(cpu-watchdog-tests|liveness-tests|adoption-tests|bufbounds-tests|backend-seam|first-write-race|0180-dto"
            + "|card0395-adoption|card0395-write-fault|card0395-http|c420-barrier|c502-v25|c502-v26|c502-v26-manifest|c502-v26-herdr"
            + "|c502-v27|c514-gen|c514-seq|c514-gate|c514-dest|c649-prompt|c79-stop|c628-token|c710-platform|c1636-adopt"
            + "|c1653-adopt|c1653-launch|c1653-sock|c1653-peer|c1778-trust|c2626-release)-[0-9a-f]{32}\\z",
            "tests/Antiphon.SessionRunner.Tests/PtyHostLeakSweep.cs", "$\"antiphon-{prefix}-{Guid.NewGuid():N}\"",
            "antiphon-adoption-tests-0123456789abcdef0123456789abcdef"),
        new("c514-pty", "^antiphon-c514-pty-[0-9a-f]{32}\\z",
            "tests/Antiphon.Tests/TestHelpers/RemoteControlPtyLane.cs", "$\"antiphon-c514-pty-{sessionId:N}\"",
            "antiphon-c514-pty-0123456789abcdef0123456789abcdef"),
        new("c502-exit-cap", "^c502-exit-cap-[0-9a-f]{32}\\z",
            "tests/Antiphon.Server.Sessions.Tests/Application/SessionGenerationExitTests.cs", "$\"c502-exit-cap-{Guid.NewGuid():N}\"",
            "c502-exit-cap-0123456789abcdef0123456789abcdef"),
        new("c1514", "^c1514-[0-9a-f]{32}\\z",
            "tests/Antiphon.Tests.Support.Core/TestHelpers/C1514Support.cs", "\"c1514-\" + Guid.NewGuid().ToString(\"N\")",
            "c1514-0123456789abcdef0123456789abcdef"),
        new("land-verify", "^antiphon-land-verify-[0-9a-f]{32}\\z",
            "server/Application/Services/AgentTaskLandService.cs", "\"antiphon-land-verify-\" + Guid.NewGuid().ToString(\"N\")",
            "antiphon-land-verify-0123456789abcdef0123456789abcdef"),
        new("bridge-queue", "^antiphon-bridge-queue-[0-9a-f]{32}\\z",
            "tests/Antiphon.Tests.Support/TestHelpers/BridgeQueueHarness.cs", "$\"antiphon-bridge-queue-{Guid.NewGuid():N}\"",
            "antiphon-bridge-queue-0123456789abcdef0123456789abcdef"),
        new("rcspeed", "^rcspeed-[0-9a-f]{32}(\\.ps1)?\\z",
            "tests/Antiphon.Tests.Release/Scripts/RcFullTimingContractTests.cs", "\"rcspeed-\" + Guid.NewGuid().ToString(\"N\")",
            "rcspeed-0123456789abcdef0123456789abcdef.ps1"),
        new("c459", "^c459-[0-9a-f]{8}\\z",
            "tests/Antiphon.Tests/TestHelpers/RetirementScratch.cs", "\"c459-\"",
            "c459-0123abcd"),
        new("c487-tw", "^c487-tw-[0-9a-f]{32}\\z",
            "tests/Antiphon.Tests/TestHelpers/TestClassificationPolicyTests.cs", "\"c487-tw-\"",
            "c487-tw-0123456789abcdef0123456789abcdef"),
        new("c487-reg", "^c487-reg-[0-9a-f]{32}\\.txt\\z",
            "tests/Antiphon.Tests/TestHelpers/TestClassificationPolicyTests.cs", "\"c487-reg-\"",
            "c487-reg-0123456789abcdef0123456789abcdef.txt", FilesOnly: true),
        new("antiphon-c448", "^antiphon-c448-[0-9a-f]{32}\\z",
            "tests/Antiphon.Tests/TestHelpers/LandingGitFixture.cs", "\"antiphon-c448-\"",
            "antiphon-c448-0123456789abcdef0123456789abcdef"),
        new("antiphon-c1150", "^antiphon-c1150-[0-9a-f]{32}\\z",
            "tests/Antiphon.Tests/Application/DelegationDispatchRecoveryBoundaryTests.BriefIdentity.cs", "\"antiphon-c1150-\"",
            "antiphon-c1150-0123456789abcdef0123456789abcdef"),
        new("antiphon-remote-prep-ws", "^antiphon-remote-prep-ws[A-Za-z0-9]{6}\\z",
            "tests/Antiphon.Tests.Support/TestHelpers/RemoteWorkspacePreparerFixture.cs", "\"antiphon-remote-prep-ws\"",
            "antiphon-remote-prep-wsabcdef"),
        new("rh", "^rh-[0-9a-f]{32}\\z",
            "tests/Antiphon.Tests.Release/Scripts/RcHistoricalEvidenceTests.cs", "\"rh-\"",
            "rh-0123456789abcdef0123456789abcdef"),
        new("antiphon-owned", "^antiphon-owned-[0-9a-f]{32}\\z",
            "tests/Antiphon.Tests/TestHelpers/OwnedTempRoot.cs", "\"antiphon-owned-\"",
            "antiphon-owned-0123456789abcdef0123456789abcdef"),
        // D-12: the Claude Code CLI scratchpad keyed by the session cwd (the mirror). Produced by the CLI
        // harness, not by a repository file, so it has no producer pin, is off unless its flag is on, and
        // is eligible only when the mirror it names is gone from the worktree root and the retiring root.
        new(ClaudeScratch, "^claude-1654/-work-worktrees-task-[0-9a-f]{8}\\z", null, null,
            "claude-1654/-work-worktrees-task-0123abcd",
            Container: ClaudeContainer, DefaultEnabled: false, RequiresMirrorAbsent: true),
        new(ReviewClone, "^(?:antiphon-review-[0-9a-f]{8}|review-[0-9a-f]{8}-master[0-9]?)\\z",
            "scripts/lib/Antiphon.Nightly/ReviewScratch.cs", "\"antiphon-review-\"", "antiphon-review-0123abcd",
            DefaultEnabled: false, MinAgeHours: 168),
        new(SessionAnsi, "^[0-9a-f]{32}\\.ansi\\.log\\z",
            "src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs", "$\"{_sessionId:N}.ansi.log\"",
            "0123456789abcdef0123456789abcdef.ansi.log", DefaultEnabled: false, MinAgeHours: 168, FilesOnly: true),
        // CARD-1981. The SDK 10.0.404 RestoringCommand leaves one empty mode-0700 directory
        // named with six [A-Za-z0-9] characters. No repository file creates it. Off unless flagged.
        new(DotnetSdkEmpty, "^[A-Za-z0-9]{6}\\z", null, null, "Ab12Cd",
            DefaultEnabled: false, MinAgeHours: 1),
        // CARD-2126. Historical clones with no repository producer. On by default. A null LiveOwners list keeps them.
        new(LandClone, @"^antiphon-[0-9a-f]{8}-land\.[A-Za-z0-9]{6}\z", null, null,
            "antiphon-d3005598-land.bIYSW6", MinAgeHours: 48, InventoryCeiling: 20L << 30),
        new(MasterClone, @"^antiphon-[0-9a-f]{8}-master\.[A-Za-z0-9]{6}\z", null, null,
            "antiphon-77ea6da9-master.zN4vha", MinAgeHours: 48, InventoryCeiling: 20L << 30),
        new(RcCheckout, @"^antiphon-rc[0-9]{1,4}-[0-9a-f]{8}\z", null, null,
            "antiphon-rc25-9e44e4dd", MinAgeHours: 48, InventoryCeiling: 20L << 30),
        new(CardWt, @"^c[0-9]{4}-[A-Za-z0-9]{1,32}-wt\z", null, null,
            "c2152-red-wt", MinAgeHours: 48, InventoryCeiling: 20L << 30),
    ];

    private static readonly string[] DeniedExact =
    [
        "antiphon-pty-hosts", "node-compile-cache",
        // CARD-0826 CleanupFamilyRegistry.IsDenied components, at the top level.
        ".git", ".claude", ".codex", ".grok", "node_modules", "build-slots", "runner-state", "hangfire",
        "postgres", "docker", "reports", "deliverables",
    ];

    private static readonly string[] DeniedPrefixes = ["antiphon-pty-", "CoreFxPipe_", "dotnet-diagnostic-", "clr-debug-pipe-", ".X", "systemd-"];

    // Not registered and not a request switch. The name is still denied unless every gate below admits it.
    private static readonly TempFamily DiagnosticSocketFamily = new(DiagnosticSocket,
        @"^dotnet-diagnostic-(?<pid>[1-9][0-9]{0,9})-(?<start>[0-9]{1,20})-socket\z",
        null, null, "dotnet-diagnostic-1-1-socket");

    private static readonly Regex HexRun = new("[0-9a-f]{8,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DigitRun = new(@"(?<![A-Za-z0-9])[0-9]+(?![A-Za-z0-9])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RandomName = new(@"^(?:MSBuildTemp)?[A-Za-z0-9]{6}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex EightHex = new("[0-9a-f]{8}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string _tempRoot;
    private readonly IReadOnlyList<TempFamily> _families;
    private readonly IWorkspaceHolderScan _holders;
    private readonly Func<string, int?> _ownerUid;
    private readonly int _runnerUid;
    private readonly TimeProvider _clock;
    private readonly TempSweepLimits _limits;
    private readonly Func<string, bool> _mirrorPresent;
    private readonly string _retiringRoot;
    private string? _sessionLogRoot;
    private Func<Guid, bool>? _sessionKnown;
    private Func<Guid, Action, bool>? _withUntrackedSession;
    private RunnerScratchClonePolicy? _scratchPolicy;
    private readonly RunnerEvidenceRetention _evidenceRetention;
    internal Func<Guid, CancellationToken, Task<bool>>? OwnerIsTerminal { get; init; }

    public RunnerTempSweep(string tempRoot, IReadOnlyList<TempFamily> families, IWorkspaceHolderScan holders,
        Func<string, int?> ownerUid, int runnerUid, TimeProvider clock, TempSweepLimits limits,
        Func<string, bool> mirrorPresent, string retiringRoot = "/work/worktrees-retiring")
    {
        _tempRoot = tempRoot.Replace('\\', '/').TrimEnd('/');
        _families = families;
        _holders = holders;
        _ownerUid = ownerUid;
        _runnerUid = runnerUid;
        _clock = clock;
        _limits = limits;
        _mirrorPresent = mirrorPresent;
        _retiringRoot = retiringRoot.Replace('\\', '/').TrimEnd('/');
        _evidenceRetention = new RunnerEvidenceRetention(Path.GetDirectoryName(_retiringRoot)!, _tempRoot,
            holders, ownerUid, runnerUid, clock, VerifyTerminalAsync);
    }

    private Task<bool> VerifyTerminalAsync(Guid taskId, CancellationToken ct) =>
        OwnerIsTerminal?.Invoke(taskId, ct) ?? Task.FromResult(false);

    /// <summary>The production sweep: <c>/tmp</c>, the shipped families, the real /proc scan and lstat owner.</summary>
    public static RunnerTempSweep CreateDefault(string retiringRoot) => CreateDefault(retiringRoot, "/tmp");

    /// <summary>The production composition over another temp root (the native witnesses bind it to a test root, never /tmp).</summary>
    internal static RunnerTempSweep CreateDefault(string retiringRoot, string tempRoot,
        Func<Guid, CancellationToken, Task<bool>>? ownerIsTerminal = null, IWorkspaceHolderScan? holders = null) =>
        new(tempRoot, RegisteredFamilies, holders ?? new ProcWorkspaceSlotProcessProbe(), TempSweepNative.LstatUid,
            TempSweepNative.EffectiveUid(), TimeProvider.System, new TempSweepLimits(), DefaultMirrorPresent, retiringRoot)
        { _sessionKnown = _ => true, OwnerIsTerminal = ownerIsTerminal }; // Without the runtime's census, log ownership is unknown.

    /// <summary>The same factory is used by Program and the native witness over private roots.</summary>
    internal static RunnerTempSweep CreateForRunner(string retiringRoot, string tempRoot,
        SessionRunnerSettings settings, SessionRunnerRuntime runtime, RunnerWorkspaceService workspace,
        Func<Guid, CancellationToken, Task<bool>>? ownerIsTerminal = null, int slotReceiptAgeDays = 7,
        IWorkspaceHolderScan? holders = null)
    {
        var sweep = CreateDefault(retiringRoot, tempRoot, ownerIsTerminal, holders);
        sweep._evidenceRetention.SlotReceiptAgeDays = slotReceiptAgeDays;
        sweep._sessionLogRoot = Path.GetFullPath(settings.SessionLogPath).Replace('\\', '/').TrimEnd('/');
        // Keep every tracked session, including one awaiting release after process exit.
        sweep._sessionKnown = id => !runtime.TryWithUntrackedSession(id, static () => { });
        sweep._withUntrackedSession = runtime.TryWithUntrackedSession;
        sweep._scratchPolicy = new RunnerScratchClonePolicy(workspace, retiringRoot);
        return sweep;
    }

    public string TempRoot => _tempRoot;

    /// <summary>The holder scan this sweep consults; production composes the /proc probe.</summary>
    internal IWorkspaceHolderScan Holders => _holders;

    /// <summary>Test seam (review 12ba9a25 A-2): runs between the delete-time inventory and the validated delete.</summary>
    internal Action<string>? AfterDeleteInventory { get; set; }

    /// <summary>Null reads this boot's id and the start ticks in the socket name.</summary>
    internal Func<int, long, LinuxChildState>? DiagnosticProcess { get; set; }

    /// <summary>True when this namespace lists the path, false when the table was read and the path is absent, null when the table cannot be read. Null reads <c>/proc/net/unix</c>.</summary>
    internal Func<string, bool?>? DiagnosticListener { get; set; }

    internal Func<int, string, ulong?> ReadMountId { get; set; } = TempSweepNative.MountId;
    internal Func<TempSweepAuthorityCheck, CancellationToken, Task<TempSweepAuthorityStatus>>? CheckExecutionAsync { get; set; }
    internal RunnerTempSweepDispositionJournal? Dispositions { get; set; }
    private readonly SemaphoreSlim _sweepTurn = new(1, 1);

    private sealed record Facts(string Name, string Path, TempFamily Family, bool IsFile, long Bytes, DateTime Newest,
        string? Root, RunnerWorkspaceNoFollowDelete.LinuxLeaf? LinuxLeaf);

    public async Task<PhoneHomeTempSweepResponse> SweepAsync(PhoneHomeTempSweepRequest request, CancellationToken ct)
    {
        await _sweepTurn.WaitAsync(ct);
        try { return await SweepUnderTurnAsync(request, ct); }
        finally { _sweepTurn.Release(); }
    }

    private async Task<PhoneHomeTempSweepResponse> SweepUnderTurnAsync(PhoneHomeTempSweepRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var execute = request.Mode == TempSweepModes.Execute;
        if ((!execute && request.Mode != TempSweepModes.DryRun) || request.MinAgeHours is < 1 or > 87_600
            || request.MaxEntries < 1 || request.MaxBytes < 1)
            return new PhoneHomeTempSweepResponse(request.Mode, [], [], Complete: false, Reason: TempSweepCodes.RequestInvalid,
                Detail: "mode must be DryRun or Execute; MinAgeHours, MaxEntries and MaxBytes must be positive", Root: _tempRoot);
        if (_tempRoot.Length < 2 || !_tempRoot.StartsWith('/') && !Path.IsPathFullyQualified(_tempRoot))
            return new PhoneHomeTempSweepResponse(request.Mode, [], [], Complete: false, Reason: TempSweepCodes.RequestInvalid,
                Detail: "temp root must be an absolute path below /", Root: _tempRoot);

        var now = _clock.GetUtcNow().UtcDateTime;
        var separateLogs = _sessionLogRoot is not null && _sessionLogRoot != _tempRoot;
        var maxEntries = Math.Min(request.MaxEntries, _limits.MaxEntries);
        var maxBytes = Math.Min(request.MaxBytes, _limits.MaxBytes);
        var evidence = request.Evidence;
        if (evidence is not null && (!OperatingSystem.IsLinux() || evidence.Owners is null
                || evidence.Exemptions is null || evidence.ReceiptAgeHours is < 1 or > 87_600
                || evidence.Exemptions.Any(path => !ValidExemption(path))))
            return new PhoneHomeTempSweepResponse(request.Mode, [], [], Complete: false, Reason: TempSweepCodes.RequestInvalid,
                Detail: "invalid or unsupported evidence policy", Root: _tempRoot);
        async Task AuthorizeUnlinkAsync(Guid? owner, string path, CancellationToken token)
        {
            if (!execute || CheckExecutionAsync is null)
                return;
            if (request.Execution is not { OwnerGenerations: not null, RunId: var run } authority || run == Guid.Empty)
                throw new RetentionAuthorityUnavailableException();
            Guid? generation = null;
            if (owner is { } id)
            {
                if (!authority.OwnerGenerations.TryGetValue(id, out var expected) || expected == Guid.Empty)
                    throw new RunnerWorkspaceNoFollowDelete.Refusal("owner_not_terminal", path);
                generation = expected;
            }
            var status = await CheckExecutionAsync(new(run, request.RequestId, owner, generation), token);
            if (!status.Active)
                throw new RetentionAuthorityUnavailableException();
            if (owner is not null && !status.OwnerCurrent)
                throw new RunnerWorkspaceNoFollowDelete.Refusal("owner_not_terminal", path);
        }

        try
        {
            if (Dispositions is not null)
                await Dispositions.ReconcileAsync(ct);
            await AuthorizeUnlinkAsync(null, _tempRoot, ct);
        }
        catch (RetentionAuthorityUnavailableException)
        {
            return new PhoneHomeTempSweepResponse(request.Mode, [], [], Complete: false,
                Reason: "retention_authority_unavailable", Root: _tempRoot);
        }

        var holderSnapshot = new Lazy<Func<string, HolderScan>>(() => _holders.Capture(ct));
        var evidenceResult = evidence is null
            ? (Rows: new List<TempSweepCandidate>(), Count: 0, Bytes: 0L, Truncated: false, AuthorityLost: false)
            : await _evidenceRetention.SweepAsync(request, maxEntries, maxBytes, path => holderSnapshot.Value(path),
                CheckExecutionAsync is null ? null : AuthorizeUnlinkAsync, Dispositions, ct);
        if (evidenceResult.AuthorityLost)
            return new PhoneHomeTempSweepResponse(request.Mode, evidenceResult.Rows, [], Complete: false,
                Removed: evidenceResult.Count, RemovedBytes: evidenceResult.Bytes,
                Reason: "retention_authority_unavailable", Root: _tempRoot);
        maxEntries -= evidenceResult.Count;
        maxBytes -= evidenceResult.Bytes;
        var kept = new List<TempSweepCandidate>();
        var acted = new List<TempSweepCandidate>();
        var unregistered = new Dictionary<string, (int Count, long Bytes, bool Complete)>(StringComparer.Ordinal);
        var unregisteredBudget = _limits.UnregisteredWalkEntries;
        var eligible = new List<Facts>();
        var keptCount = 0;

        void Keep(TempSweepCandidate candidate)
        {
            keptCount++;
            if (kept.Count < _limits.MaxReportedKept)
                kept.Add(candidate);
        }

        void Unregistered(string name, string path)
        {
            var (bytes, complete) = MeasureUnregistered(path, ref unregisteredBudget);
            if (TaskScratch.IsMatch(name))
            {
                Keep(new TempSweepCandidate(name, "task-scratch", TempSweepCodes.Kept,
                    complete ? "unregistered_task_scratch" : "scratch_measurement_incomplete", bytes, Root: _tempRoot));
                return;
            }
            var prefix = Normalize(name);
            var current = unregistered.TryGetValue(prefix, out var value) ? value : (0, 0L, true);
            unregistered[prefix] = (current.Item1 + 1, current.Item2 + bytes, current.Item3 && complete);
        }

        List<string> names;
        try
        {
            names = Directory.EnumerateFileSystemEntries(_tempRoot).Select(entry => Path.GetFileName(entry)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PhoneHomeTempSweepResponse(request.Mode, [], [], Complete: false, Detail: ex.GetType().Name, Root: _tempRoot);
        }
        names.Sort(StringComparer.Ordinal);

        string? bootId = null;
        var bootRead = false;
        string? BootId()
        {
            if (!bootRead)
            {
                bootRead = true;
                bootId = ReadDiagnosticBootId();
            }
            return bootId;
        }

        HashSet<string>? unixPaths = null;
        var unixRead = false;
        bool? Listener(string path)
        {
            if (DiagnosticListener is not null)
                return DiagnosticListener(path);
            if (!unixRead)
            {
                unixRead = true;
                unixPaths = ReadUnixListenerPaths();
            }
            return unixPaths?.Contains(path);
        }

        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            if (TryAdmitDiagnosticSocket(name, now, request, BootId, Listener, Keep, eligible))
                continue;
            var containerFamilies = _families.Where(f => f.Container == name).ToList();
            if (containerFamilies.Count > 0)
            {
                var containerPath = _tempRoot + "/" + name;
                var refusal = ContainerRefusal(containerPath);
                if (refusal is not null)
                {
                    Keep(new TempSweepCandidate(name, containerFamilies[0].Id, TempSweepCodes.Kept, refusal));
                    continue;
                }
                List<string> children;
                try
                {
                    children = Directory.EnumerateFileSystemEntries(containerPath).Select(entry => Path.GetFileName(entry)).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Keep(new TempSweepCandidate(name, containerFamilies[0].Id, TempSweepCodes.Kept, TempSweepCodes.UnprovenContent, Detail: ex.GetType().Name));
                    continue;
                }
                children.Sort(StringComparer.Ordinal);
                foreach (var child in children)
                {
                    var relative = name + "/" + child;
                    var family = IsDenied(child) || HasControl(child) ? null : containerFamilies.FirstOrDefault(f => f.Regex.IsMatch(relative));
                    if (family is null)
                        Unregistered(relative, containerPath + "/" + child);
                    else
                        Evaluate(relative, family);
                }
                continue;
            }

            // Review 12ba9a25 D-1: a name carrying a line break or any other control character is never a family
            // candidate, whatever a pattern says (defence in depth beside the \z anchors).
            var match = HasControl(name) ? null : _families.FirstOrDefault(f => f.Container is null
                && (!separateLogs || f.Id != SessionAnsi) && f.Regex.IsMatch(name));
            if (IsDenied(name))
            {
                // Hard deny regardless of family; a denied name is never measured or touched.
                if (match is not null)
                    Keep(new TempSweepCandidate(name, match.Id, TempSweepCodes.Kept, TempSweepCodes.Denied));
                else if (evidence is null && name.StartsWith("clr-debug-pipe-", StringComparison.Ordinal))
                    Unregistered(name, _tempRoot + "/" + name);
                continue;
            }
            if (match is null)
                Unregistered(name, _tempRoot + "/" + name);
            else
                Evaluate(name, match);
        }

        if (separateLogs && Directory.Exists(_sessionLogRoot))
        {
            var family = _families.Single(f => f.Id == SessionAnsi);
            var refusal = ContainerRefusal(_sessionLogRoot!);
            if (refusal is null && !RunnerCompletedCardWorkspaceRemoval.UnlinkedPath(_sessionLogRoot!))
                refusal = TempSweepCodes.Symlink;
            if (refusal is not null)
                Keep(new TempSweepCandidate("", family.Id, TempSweepCodes.Kept, refusal, Root: _sessionLogRoot));
            else
            {
                try
                {
                    foreach (var path in Directory.EnumerateFileSystemEntries(_sessionLogRoot!).Order(StringComparer.Ordinal))
                    {
                        ct.ThrowIfCancellationRequested();
                        var name = Path.GetFileName(path);
                        if (!HasControl(name) && family.Regex.IsMatch(name))
                            Evaluate(name, family, _sessionLogRoot);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Keep(new TempSweepCandidate("", family.Id, TempSweepCodes.Kept, TempSweepCodes.UnprovenContent,
                        Detail: ex.GetType().Name, Root: _sessionLogRoot));
                }
            }
        }

        void Evaluate(string name, TempFamily family, string? root = null)
        {
            var path = (root ?? _tempRoot) + "/" + name;
            if (evidence is not null && RunnerEvidenceRetention.IsExempt(path, evidence.Exemptions))
            {
                Keep(new TempSweepCandidate(name, family.Id, TempSweepCodes.Kept, "exempt", Root: root));
                return;
            }
            var enabled = request.Families is not null && request.Families.TryGetValue(family.Id, out var flag) ? flag : family.DefaultEnabled;
            if (!enabled)
            {
                Keep(new TempSweepCandidate(name, family.Id, TempSweepCodes.Kept, TempSweepCodes.FamilyDisabled, Root: root));
                return;
            }
            if (family.RequiresMirrorAbsent && MirrorPresent(name))
            {
                Keep(new TempSweepCandidate(name, family.Id, TempSweepCodes.Kept, TempSweepCodes.MirrorPresent));
                return;
            }

            var reviewClone = family.Id == ReviewClone;
            RunnerWorkspaceNoFollowDelete.LinuxLeaf? leaf = null;
            if (OperatingSystem.IsLinux())
            {
                try { leaf = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(path, ReadMountId); }
                catch (RunnerWorkspaceNoFollowDelete.Refusal denied)
                {
                    Keep(new TempSweepCandidate(name, family.Id, TempSweepCodes.Kept, denied.Reason, Root: root));
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    Keep(new TempSweepCandidate(name, family.Id, TempSweepCodes.Kept, TempSweepCodes.UnprovenContent,
                        Detail: ex.GetType().Name, Root: root));
                    return;
                }
            }
            var walk = Walk(path, evidence is not null, reviewClone, family.InventoryCeiling);
            if (walk.Reason is not null)
            {
                Keep(new TempSweepCandidate(name, family.Id, TempSweepCodes.Kept, walk.Reason, walk.Bytes, walk.Newest, Detail: walk.Detail, Root: root));
                return;
            }
            if (family.Id == DotnetSdkEmpty)
            {
                var sdk = SdkEmptyRefusal(path, walk);
                if (sdk is not null)
                {
                    Keep(new TempSweepCandidate(name, family.Id, TempSweepCodes.Kept, sdk.Value.Reason, walk.Bytes, walk.Newest, Detail: sdk.Value.Detail, Root: root));
                    return;
                }
            }
            if (family.FilesOnly && !walk.IsFile)
            {
                Keep(new TempSweepCandidate(name, family.Id, TempSweepCodes.Kept, TempSweepCodes.UnprovenContent, Root: root));
                return;
            }
            if (walk.Newest is not { } newest)
            {
                Keep(new TempSweepCandidate(name, family.Id, TempSweepCodes.Kept, TempSweepCodes.AgeUnknown, walk.Bytes, Root: root));
                return;
            }
            var familyFloor = evidence is not null && family.Id == ReviewClone ? 24 : family.MinAgeHours;
            if (newest > now - TimeSpan.FromHours(Math.Max(request.MinAgeHours, familyFloor)))
            {
                Keep(new TempSweepCandidate(name, family.Id, TempSweepCodes.Kept, TempSweepCodes.TooYoung, walk.Bytes, newest, Root: root));
                return;
            }
            eligible.Add(new Facts(name, path, family, walk.IsFile, walk.Bytes, newest, root, leaf));
        }

        // Each family gets one turn per round. Large entries lead each round and each
        // family's queue; age/name break ties deterministically. Refusals never spend a slot.
        var removedBytes = 0L;
        var ordered = eligible.GroupBy(f => f.Family.Id, StringComparer.Ordinal)
            .SelectMany(group => group.OrderByDescending(f => f.Bytes).ThenBy(f => f.Newest)
                .ThenBy(f => f.Name, StringComparer.Ordinal).Select((facts, round) => (facts, round)))
            .OrderBy(item => item.round).ThenByDescending(item => item.facts.Bytes)
            .ThenBy(item => item.facts.Newest).ThenBy(item => item.facts.Name, StringComparer.Ordinal);
        var authorityLost = false;
        foreach (var (facts, _) in ordered)
        {
            ct.ThrowIfCancellationRequested();
            // A historical clone with an unknown or matching live owner is refused before the tick
            // budget, and that refusal does not spend a removal slot.
            if (KeptForLiveOwner(facts, evidence))
            {
                Keep(Candidate(facts, TempSweepCodes.Kept, "owner_not_terminal"));
                continue;
            }
            if (Stopwatch.GetElapsedTime(started) > _limits.TimeBudget)
            {
                Keep(Candidate(facts, TempSweepCodes.Kept, TempSweepCodes.TickBudget));
                continue;
            }
            if (acted.Count >= maxEntries || facts.Bytes > maxBytes - removedBytes)
            {
                Keep(Candidate(facts, TempSweepCodes.Kept, TempSweepCodes.TickBound));
                continue;
            }

            var scan = holderSnapshot.Value(facts.Path);
            if (!scan.Complete)
            {
                Keep(Candidate(facts, TempSweepCodes.Kept, TempSweepCodes.HolderScanUnknown));
                continue;
            }
            if (scan.Holders.Count > 0)
            {
                Keep(Candidate(facts, TempSweepCodes.Kept, TempSweepCodes.LiveProcess) with
                {
                    Holders = scan.Holders.Select(h => new WorkspaceRetainHolder(h.Pid, h.Argv0, h.Kind)).ToList(),
                });
                continue;
            }

            string? special;
            try { special = await SpecialRefusalAsync(facts, evidence, ct); }
            catch (RetentionAuthorityUnavailableException) { authorityLost = true; break; }
            if (special is not null)
            {
                Keep(Candidate(facts, TempSweepCodes.Kept, special));
                continue;
            }

            if (!execute)
            {
                acted.Add(Candidate(facts, TempSweepCodes.WouldRemove, null));
                removedBytes += facts.Bytes;
                continue;
            }

            (string Reason, string? Detail)? failure;
            try
            {
                failure = await DeleteAsync(facts, request, CheckExecutionAsync is null ? null : AuthorizeUnlinkAsync, ct);
            }
            catch (RetentionAuthorityUnavailableException) { authorityLost = true; break; }
            if (failure is not null)
            {
                Keep(Candidate(facts, TempSweepCodes.Kept, failure.Value.Reason) with { Detail = failure.Value.Detail });
                continue;
            }
            acted.Add(Candidate(facts, TempSweepCodes.Removed, null));
            removedBytes += facts.Bytes;
        }

        return new PhoneHomeTempSweepResponse(
            request.Mode,
            [.. evidenceResult.Rows, .. acted, .. kept],
            unregistered.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new TempSweepUnregistered(pair.Key, pair.Value.Count, pair.Value.Bytes, pair.Value.Complete)).ToList(),
            Complete: !authorityLost,
            Truncated: evidenceResult.Truncated || keptCount > kept.Count,
            Removed: evidenceResult.Count + acted.Count,
            RemovedBytes: evidenceResult.Bytes + removedBytes,
            Reason: authorityLost ? "retention_authority_unavailable" : null,
            Root: _tempRoot);
    }

    public static bool ValidExemption(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !HasControl(path)
        && string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal) && path.Length > 1 && !path.EndsWith('/');

    private bool MirrorPresent(string name)
    {
        var leaf = "task-" + name[^8..];
        return _mirrorPresent(Path.Combine(Path.GetDirectoryName(_retiringRoot)!, "worktrees", leaf).Replace('\\', '/'))
            || _mirrorPresent(_retiringRoot + "/" + leaf + ".*");
    }

    private static TempSweepCandidate Candidate(Facts facts, string verdict, string? reason) =>
        new(facts.Name, facts.Family.Id, verdict, reason, facts.Bytes, facts.Newest, Root: facts.Root);

    private static bool KeptForLiveOwner(Facts facts, EvidenceRetentionRequest? evidence)
    {
        if (facts.Family.Id is not (LandClone or MasterClone or RcCheckout or CardWt))
            return false;
        var live = evidence?.LiveOwners;
        if (live is null)
            return true;
        if (facts.Family.Id == CardWt)
            return false;
        var prefix = EightHex.Match(facts.Name);
        if (!prefix.Success)
            return true;
        foreach (var id in live)
        {
            if (id.ToString("N").StartsWith(prefix.Value, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private async Task<string?> SpecialRefusalAsync(Facts facts, EvidenceRetentionRequest? evidence, CancellationToken ct)
    {
        if (facts.Family.Id == SessionAnsi && _sessionKnown?.Invoke(Guid.ParseExact(facts.Name[..32], "N")) == true)
            return TempSweepCodes.LiveProcess;
        if (evidence is not null && facts.Family.Id is ReviewClone or ClaudeScratch)
        {
            var owners = evidence.Owners.Where(id => facts.Name.Contains(id.ToString("N")[..8], StringComparison.Ordinal))
                .Distinct().Take(2).ToArray();
            if (owners is not [var owner] || !await VerifyTerminalAsync(owner, ct))
                return "owner_not_terminal";
            if (facts.Family.RequiresMirrorAbsent && MirrorPresent(facts.Name))
                return TempSweepCodes.MirrorPresent;
        }
        if (facts.Family.Id != ReviewClone)
            return null;
        if (!File.Exists(Path.Combine(facts.Path, RunnerScratchClonePolicy.OwnerFile)))
            return "scratch_registration_missing";
        return _scratchPolicy is null ? "scratch_audit_unknown" : await _scratchPolicy.CheckAsync(facts.Path, ct);
    }

    /// <summary>
    /// A matching socket is admitted only as a socket owned by this runner, whose named process is dead or
    /// reused, with no listener in this network namespace. Anything else is kept. A name that does not parse
    /// falls through to the prefix deny. <c>/proc/net/unix</c> is this namespace; a same-uid listener in another
    /// namespace is not in that table.
    /// </summary>
    private bool TryAdmitDiagnosticSocket(string name, DateTime now, PhoneHomeTempSweepRequest request,
        Func<string?> bootId, Func<string, bool?> listener, Action<TempSweepCandidate> keep, List<Facts> eligible)
    {
        if (!OperatingSystem.IsLinux())
            return false;
        var match = DiagnosticSocketFamily.Regex.Match(name);
        if (!match.Success
            || !int.TryParse(match.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            || !long.TryParse(match.Groups["start"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            return false;

        var path = _tempRoot + "/" + name;
        void Kept(string reason, long bytes = 0, DateTime? newest = null, string? detail = null) =>
            keep(new TempSweepCandidate(name, DiagnosticSocket, TempSweepCodes.Kept, reason, bytes, newest, Detail: detail));

        if (request.Evidence is { } evidence && RunnerEvidenceRetention.IsExempt(path, evidence.Exemptions))
        {
            Kept("exempt");
            return true;
        }

        RunnerWorkspaceNoFollowDelete.LinuxLeaf leaf;
        try { leaf = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(path, ReadMountId); }
        catch (Exception ex) when (ex is RunnerWorkspaceNoFollowDelete.Refusal or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Kept(TempSweepCodes.UnprovenContent, detail: ex.GetType().Name);
            return true;
        }
        if (leaf.Kind != 0xC000)
        {
            Kept(TempSweepCodes.UnprovenContent, detail: "not-a-socket");
            return true;
        }

        var owner = _ownerUid(path);
        if (owner is null)
        {
            Kept(TempSweepCodes.OwnerUnknown, leaf.Size, leaf.ModifiedUtc);
            return true;
        }
        if (owner != _runnerUid)
        {
            Kept(TempSweepCodes.ForeignOwner, leaf.Size, leaf.ModifiedUtc);
            return true;
        }

        var state = DiagnosticProcess?.Invoke(pid, start) ?? ObserveDiagnosticProcess(pid, start, bootId());
        if (state == LinuxChildState.Alive)
        {
            Kept(TempSweepCodes.LiveProcess, leaf.Size, leaf.ModifiedUtc);
            return true;
        }
        if (state != LinuxChildState.Dead && state != LinuxChildState.Reused)
        {
            Kept(TempSweepCodes.UnprovenContent, leaf.Size, leaf.ModifiedUtc, state.ToString());
            return true;
        }

        var listening = listener(path);
        if (listening is null)
        {
            Kept(TempSweepCodes.UnprovenContent, leaf.Size, leaf.ModifiedUtc, "listener-table");
            return true;
        }
        if (listening.Value)
        {
            Kept(TempSweepCodes.LiveProcess, leaf.Size, leaf.ModifiedUtc);
            return true;
        }

        if (leaf.ModifiedUtc > now - TimeSpan.FromHours(request.MinAgeHours))
        {
            Kept(TempSweepCodes.TooYoung, leaf.Size, leaf.ModifiedUtc);
            return true;
        }

        eligible.Add(new Facts(name, path, DiagnosticSocketFamily, true, leaf.Size, leaf.ModifiedUtc, null, leaf));
        return true;
    }

    private static LinuxChildState ObserveDiagnosticProcess(int pid, long start, string? boot)
    {
        if (boot is null)
            return LinuxChildState.Unknown;
        return LinuxProcessIdentity.ObserveJournal(pid, FormattableString.Invariant($"{boot}/{start}"));
    }

    private static string? ReadDiagnosticBootId()
    {
        try
        {
            var text = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
            return Guid.TryParseExact(text, "D", out _) ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // One read per sweep. A path is the remainder after Num, RefCount, Protocol, Flags, Type, St, and Inode.
    private static HashSet<string>? ReadUnixListenerPaths()
    {
        try
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines("/proc/net/unix"))
            {
                var parts = line.Split(' ', 8, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 8 || parts[0] == "Num")
                    continue;
                var socketPath = parts[7];
                if (socketPath.Length == 0 || socketPath[0] is '@' or '\0')
                    continue;
                paths.Add(socketPath);
            }
            return paths;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool IsDenied(string name) =>
        DeniedExact.Contains(name, StringComparer.OrdinalIgnoreCase)
        || DeniedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    internal static bool HasControl(string name) => name.Any(char.IsControl);

    /// <summary>The reported prefix: hex and digit runs folded, then each control character escaped as <c>\xNN</c>.</summary>
    internal static string Normalize(string name)
    {
        if (name.StartsWith(ClaudeContainer + "/", StringComparison.Ordinal))
            return ClaudeContainer + "/" + Normalize(name[(ClaudeContainer.Length + 1)..]);
        if (RandomName.IsMatch(name))
            return name.StartsWith("MSBuildTemp", StringComparison.Ordinal) ? "MSBuildTemp<random>" : "<random>";
        var value = DigitRun.Replace(HexRun.Replace(name, "<hex>"), "<n>");
        if (HasControl(value))
            value = string.Concat(value.Select(c => char.IsControl(c) ? "\\x" + ((int)c).ToString("x2", System.Globalization.CultureInfo.InvariantCulture) : c.ToString()));
        return value.Length <= 120 ? value : value[..120];
    }

    private string? ContainerRefusal(string path)
    {
        FileSystemInfo info = new DirectoryInfo(path);
        try
        {
            if (IsLink(info))
                return TempSweepCodes.Symlink;
            if (!info.Attributes.HasFlag(FileAttributes.Directory))
                return TempSweepCodes.UnprovenContent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TempSweepCodes.UnprovenContent;
        }
        var owner = _ownerUid(path);
        return owner is null ? TempSweepCodes.OwnerUnknown : owner != _runnerUid ? TempSweepCodes.ForeignOwner : null;
    }

    private (string Reason, string Detail)? SdkEmptyRefusal(string path, WalkResult walk)
    {
        if (walk.IsFile)
            return (TempSweepCodes.UnprovenContent, "not-a-directory");
        if (!OperatingSystem.IsLinux())
            return (TempSweepCodes.UnprovenContent, "mode");
        try
        {
            var mode = File.GetUnixFileMode(path);
            if (((int)mode & 0x1FF) != 0x1C0)
                return (TempSweepCodes.UnprovenContent, "mode");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return (TempSweepCodes.UnprovenContent, "mode");
        }
        if (_ownerUid(path) != DotnetSdkEmptyUid)
            return (TempSweepCodes.ForeignOwner, "uid");
        try
        {
            if (Directory.EnumerateFileSystemEntries(path).Any())
                return (TempSweepCodes.UnprovenContent, "not-empty");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (TempSweepCodes.UnprovenContent, "not-empty");
        }
        return null;
    }

    private sealed record WalkResult(string? Reason, long Bytes, DateTime? Newest, bool IsFile, string? Detail = null);

    /// <summary>
    /// The bounded, no-follow walk: owner of the entry and every descendant, entry and byte limits, and the
    /// newest regular-file write (the newest directory write only when there is no regular file at all).
    /// A link is never descended; a socket, FIFO or device keeps the entry.
    /// </summary>
    private WalkResult Walk(string path, bool protectedContent = false, bool reviewClone = false, long? inventoryCeiling = null)
    {
        var cloneGitDepth = reviewClone && Directory.Exists(Path.Combine(path, ".git")) ? 1 : 2;
        FileSystemInfo root;
        try
        {
            var attributes = File.GetAttributes(path);
            root = attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint)
                ? new DirectoryInfo(path) : new FileInfo(path);
            if (IsLink(root))
                return new WalkResult(TempSweepCodes.Symlink, 0, null, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new WalkResult(TempSweepCodes.UnprovenContent, 0, null, false, ex.GetType().Name);
        }

        var entries = 0;
        long bytes = 0;
        DateTime? newestFile = null;
        DateTime? newestDirectory = null;
        var stack = new Stack<(FileSystemInfo Info, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            var (info, depth) = stack.Pop();
            if (++entries > _limits.InventoryEntries)
                return new WalkResult(TempSweepCodes.InventoryLimit, bytes, null, false, "entries");
            if (depth > 0 && (info.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                    || protectedContent && RunnerEvidenceRetention.IsProtectedName(info.Name))
                && !(reviewClone && info.Name == ".git" && depth == cloneGitDepth))
                return new WalkResult("protected_content", bytes, null, false, Relative(path, info.FullName));
            var owner = _ownerUid(info.FullName);
            if (owner is null)
                return new WalkResult(TempSweepCodes.OwnerUnknown, bytes, null, false, Relative(path, info.FullName));
            if (owner != _runnerUid)
                return new WalkResult(TempSweepCodes.ForeignOwner, bytes, null, false, Relative(path, info.FullName));
            try
            {
                if (OperatingSystem.IsLinux() && depth > 0)
                    RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(info.FullName, ReadMountId);
                if (IsLink(info))
                    continue;
                if (info is DirectoryInfo directory)
                {
                    newestDirectory = Max(newestDirectory, directory.LastWriteTimeUtc);
                    if (depth >= 128)
                        return new WalkResult(TempSweepCodes.UnprovenContent, bytes, null, false, "depth");
                    foreach (var child in directory.EnumerateFileSystemInfos())
                        stack.Push((child, depth + 1));
                    continue;
                }
                var file = (FileInfo)info;
                if (IsRegular(file) != true)
                    return new WalkResult(TempSweepCodes.UnprovenContent, bytes, null, false, "non-regular " + Relative(path, info.FullName));
                bytes += file.Length;
                var byteLimit = _limits.InventoryBytes;
                if (protectedContent && inventoryCeiling is long ceiling)
                    byteLimit = Math.Max(byteLimit, ceiling);
                else if (protectedContent && reviewClone)
                    byteLimit = Math.Max(byteLimit, 20L << 30);
                if (bytes > byteLimit)
                    return new WalkResult(TempSweepCodes.InventoryLimit, bytes, null, false, "bytes");
                newestFile = Max(newestFile, file.LastWriteTimeUtc);
            }
            catch (RunnerWorkspaceNoFollowDelete.Refusal refused)
            {
                return new WalkResult(refused.Reason, bytes, null, false, Relative(path, info.FullName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new WalkResult(TempSweepCodes.UnprovenContent, bytes, null, false, ex.GetType().Name);
            }
        }

        return new WalkResult(null, bytes, newestFile ?? newestDirectory, root is FileInfo);
    }

    internal static readonly Regex TaskScratch = new(@"^antiphon-[0-9a-f]{8}-(?:master|s1-[A-Za-z0-9]{8})\z",
        RegexOptions.CultureInvariant);

    internal static bool Descend(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    internal static (long Bytes, bool Complete) MeasureUnregistered(string path, ref int budget,
        Func<string, FileAttributes>? attributes = null)
    {
        long bytes = 0;
        var complete = true;
        if (budget <= 0) return (0, false);
        var directories = new Stack<string>();
        void Count(string entry)
        {
            var kind = (attributes ?? File.GetAttributes)(entry);
            if (Descend(kind))
                directories.Push(entry);
            else if (!kind.HasFlag(FileAttributes.ReparsePoint))
            {
                var file = new FileInfo(entry);
                if (IsRegular(file) is not { } regular) complete = false;
                else if (regular) bytes = checked(bytes + file.Length);
            }
        }

        try
        {
            budget--;
            Count(path);
            while (directories.TryPop(out var directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (budget == 0) return (bytes, false);
                    budget--;
                    Count(entry);
                }
            }
            return (bytes, complete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return (bytes, false);
        }
    }

    private async Task<(string Reason, string? Detail)?> DeleteAsync(Facts facts, PhoneHomeTempSweepRequest request,
        Func<Guid?, string, CancellationToken, Task>? authorize, CancellationToken ct)
    {
        var evidence = request.Evidence;
        Guid? owner = null;
        if (authorize is not null && facts.Family.Id is ReviewClone or ClaudeScratch)
        {
            var owners = evidence?.Owners.Where(id => facts.Name.Contains(id.ToString("N")[..8], StringComparison.Ordinal))
                .Distinct().Take(2).ToArray() ?? [];
            if (owners is not [var unique])
                return ("owner_not_terminal", null);
            owner = unique;
        }

        void ConfirmHolders(bool forUnlink = false)
        {
            var scan = forUnlink ? _holders.ScanForUnlink(facts.Path, ct) : _holders.Scan(facts.Path, ct);
            if (!scan.Complete || scan.Holders.Count != 0)
                throw new RunnerWorkspaceNoFollowDelete.Refusal(
                    scan.Complete ? TempSweepCodes.LiveProcess : TempSweepCodes.HolderScanUnknown, facts.Path);
        }

        Task DisposeAsync(Func<Task> remove) =>
            Dispositions is { } journal && facts.LinuxLeaf is { } leaf
                ? journal.RemoveAsync(request, facts.Path, facts.Family.Id, leaf, facts.Bytes, remove, ct)
                : remove();

        try
        {
            if (facts.IsFile)
            {
                if (await SpecialRefusalAsync(facts, evidence, ct) is { } refusal)
                    return (refusal, null);
                (string Reason, string? Detail)? fileFailure = null;
                async Task DeleteFileAsync()
                {
                    if (facts.LinuxLeaf is { } leaf)
                    {
                        var expectedKind = facts.Family.Id == DiagnosticSocket ? 0xC000 : 0x8000;
                        if (leaf.Kind != expectedKind || leaf.Size != facts.Bytes || leaf.ModifiedUtc != facts.Newest)
                            throw new RunnerWorkspaceNoFollowDelete.Refusal(TempSweepCodes.ChangedSinceInventory, facts.Path);
                        await DisposeAsync(async () =>
                        {
                            ConfirmHolders();
                            if (authorize is not null)
                                await authorize(owner, facts.Path, ct);
                            RunnerWorkspaceNoFollowDelete.DeleteLinuxLeaf(facts.Path, leaf, ReadMountId,
                                confirmBeforeUnlink: () => ConfirmHolders(forUnlink: true));
                        });
                        return;
                    }
                    ConfirmHolders();
                    // Portable sweep fixtures use the existing Windows branch.
                    var file = new FileInfo(facts.Path);
                    if (IsLink(file) || IsRegular(file) != true || file.Length != facts.Bytes || file.LastWriteTimeUtc != facts.Newest)
                        fileFailure = (TempSweepCodes.ChangedSinceInventory, null);
                    else
                        File.Delete(facts.Path);
                }
                if (facts.Family.Id == SessionAnsi && _withUntrackedSession is not null)
                {
                    if (!_withUntrackedSession(Guid.ParseExact(facts.Name[..32], "N"),
                            () => DeleteFileAsync().GetAwaiter().GetResult()))
                        return (TempSweepCodes.LiveProcess, null);
                }
                else await DeleteFileAsync();
                if (fileFailure is not null) return fileFailure;
            }
            else
            {
                var identity = facts.LinuxLeaf?.Identity ?? RunnerWorkspaceNoFollowDelete.Identity(facts.Path);
                var metadataOnly = evidence is not null && facts.Family.Id == ReviewClone;
                var cloneGitDepth = Directory.Exists(Path.Combine(facts.Path, ".git")) ? 0 : 1;
                bool RefuseEntry(string path) => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase)
                    && !(facts.Family.Id == ReviewClone && path.Count(ch => ch == '/') == cloneGitDepth);
                var entries = await RunnerWorkspaceNoFollowDelete.InventoryAsync(facts.Path, identity, ct,
                    allowLinks: true, metadataOnly, readMount: ReadMountId, refuseEntry: RefuseEntry);
                // Bind the publication/ownership audit to the exact inventory the delete
                // revalidates; an edit during that audit cannot be silently deleted.
                if (await SpecialRefusalAsync(facts, evidence, ct) is { } refusal)
                    return (refusal, null);
                AfterDeleteInventory?.Invoke(facts.Path);
                if (evidence is not null)
                {
                    if (!RunnerCompletedCardWorkspaceRemoval.UnlinkedPath(facts.Path))
                        return (TempSweepCodes.Symlink, null);
                    var latest = Walk(facts.Path, protectedContent: true, reviewClone: facts.Family.Id == ReviewClone,
                        inventoryCeiling: facts.Family.InventoryCeiling);
                    if (latest.Reason is not null || latest.Newest != facts.Newest || latest.Bytes != facts.Bytes)
                        return (TempSweepCodes.ChangedSinceInventory, null);
                }
                await DisposeAsync(() => RunnerWorkspaceNoFollowDelete.DeleteOwnedAsync(facts.Path, identity, entries, null, null, ct,
                    allowLinks: true, metadataOnly, beforeDisposition: _ =>
                    {
                        ConfirmHolders();
                        return Task.CompletedTask;
                    }, expectedLeaf: facts.LinuxLeaf, readMount: ReadMountId, refuseEntry: RefuseEntry,
                    authorizeUnlink: authorize is null ? null : token => authorize(owner, facts.Path, token),
                    confirmBeforeUnlink: () => ConfirmHolders(forUnlink: true)));
            }
        }
        catch (RunnerWorkspaceNoFollowDelete.Refusal refusal)
        {
            var reason = refusal.Message.Contains("(inventory limit)", StringComparison.Ordinal)
                ? TempSweepCodes.InventoryLimit
                : refusal.Reason is TempSweepCodes.ChangedSinceInventory or TempSweepCodes.LiveProcess or TempSweepCodes.HolderScanUnknown or "owner_not_terminal"
                    ? refusal.Reason : TempSweepCodes.UnprovenContent;
            return (reason, Tail(refusal.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return (TempSweepCodes.DeleteFailed, ex.GetType().Name + ": " + Tail(ex.Message));
        }

        return Exists(facts.Path) ? (TempSweepCodes.DeleteFailed, "entry still present") : null;
    }

    private static string Relative(string root, string path) =>
        path.Length > root.Length ? path[(root.Length + 1)..] : ".";

    private static string Tail(string text) => text.Length <= 300 ? text : text[^300..];

    private static DateTime Max(DateTime? current, DateTime value) => current is { } c && c >= value ? c : value;

    private static bool IsLink(FileSystemInfo info) =>
        info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null;

    private static bool? IsRegular(FileInfo file)
    {
        if (OperatingSystem.IsWindows())
            return !file.Attributes.HasFlag(FileAttributes.Device);
        var mode = TempSweepNative.LstatKind(file.FullName);
        return mode < 0 ? null : mode == 0x8000;
    }

    private static bool Exists(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// A path is present unless it is proven absent; a <c>&lt;dir&gt;/&lt;leaf&gt;.*</c> probe asks whether any entry
    /// of that leaf exists in the directory (a retiring copy). Any error counts as present (fail closed).
    /// </summary>
    internal static bool DefaultMirrorPresent(string path)
    {
        try
        {
            if (path.EndsWith(".*", StringComparison.Ordinal))
            {
                var directory = Path.GetDirectoryName(path)!;
                var prefix = Path.GetFileName(path)[..^1];
                if (!Directory.Exists(directory))
                    return Exists(directory);
                return Directory.EnumerateFileSystemEntries(directory)
                    .Any(entry => Path.GetFileName(entry).StartsWith(prefix, StringComparison.Ordinal));
            }
            return Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
