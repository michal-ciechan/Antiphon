using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Tails an agent's Claude Code JSONL session transcript, normalizes each appended line into
/// structured <see cref="RunnerTranscriptEvent"/>s, and publishes them on the session-runner event hub.
/// Reading always starts at offset 0 of the append-only file, so per-session sequence numbers are stable
/// across re-tails and consumers can de-duplicate on (SessionId, Sequence).
///
/// The transcript file <em>should</em> be <c>~/.claude/projects/&lt;enc-cwd&gt;/&lt;sessionId&gt;.jsonl</c>
/// (the id we pass via <c>--session-id</c>), but interactive Claude does not reliably honour
/// <c>--session-id</c> — it can write the conversation to a self-chosen <c>&lt;uuid&gt;.jsonl</c>
/// instead (observed 2026-07-22). So the tailer also discovers the real file. What it may NOT do is
/// guess: Claude's transcript root is per-cwd, several agents and the human operator share one
/// checkout, and on 2026-08-09 "same cwd, written recently" bound an agent to the operator's own
/// conversation — 65 of the operator's file edits were reported as the agent's work, and a
/// channel-bound agent in that state relays a stranger's turns to Telegram (CARD-0006).
///
/// So every non-exact binding must carry positive evidence that the file belongs to THIS session:
/// <list type="bullet">
/// <item><b>C1</b> — no other live session has claimed it (<see cref="TranscriptClaimRegistry"/>).</item>
/// <item><b>C2</b> — its recorded <c>cwd</c> is this session's cwd.</item>
/// <item><b>C2b</b> — it carries no CONFLICTING <c>agentName</c> record (absence stays neutral).</item>
/// <item><b>C3</b> — its first timestamped record is not older than the child process
///   (waived on a <c>--resume</c> launch, whose copied history legitimately predates the relaunch).</item>
/// <item><b>C4</b> — some user prompt in it is text this session actually received
///   (<see cref="SessionInputLog"/>). This is the only positive identification available, and it is
///   mandatory for every heuristic bind.</item>
/// </list>
/// Nothing qualifying means the session runs WITHOUT a transcript and raises a visible fault —
/// never a bind on cwd and recency alone.
/// </summary>
internal sealed class TranscriptTailer : ITranscriptTailer
{
    // CARD-1756: a bound session polls at <see cref="PollInterval"/> while bytes or input are
    // arriving, and backs off to <see cref="QuietPollCap"/> once the file is quiet (or the child
    // has exited and completion has settled). The identity handle opens only when length or
    // mtime changed, or when <see cref="IdentityRecheckInterval"/> has elapsed.
    // Maximum staleness for a replacement that keeps both length and mtime is
    // <see cref="IdentityStaleness"/>: the recheck interval, plus one quiet poll waiting to run it.
    // A length or mtime change is visible on the next poll, which is at most <see cref="QuietPollCap"/>
    // once the tailer has backed off. Readiness snapshots still identify the file themselves.
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(300);
    internal static readonly TimeSpan QuietPollCap = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan IdentityRecheckInterval = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan IdentityStaleness = IdentityRecheckInterval + QuietPollCap;
    private static readonly TimeSpan LocatePollInterval = TimeSpan.FromMilliseconds(250);
    // CARD-1624: the FULL discovery scan (every transcript under the root) backs off from one
    // poll to this cap while nothing relevant changes. The per-poll watch (our input log, the
    // cwd's project dir, the directories and files that could still become ours) brings it back
    // to one poll the moment something does, so a new transcript in a watched place still binds
    // within one poll and anywhere else within the cap.
    internal static readonly TimeSpan MaxFullScanInterval = TimeSpan.FromSeconds(5);
    // Beyond this many still-undecided candidates the per-poll watch stops stat-ing files one by
    // one and leaves them to the backed-off full scan.
    private const int MaxWatchedFiles = 64;

    // ~30s of consecutive faults before the first report, then roughly every 2 minutes.
    private const int LocateFaultFirstReportPolls = 120;
    private const int LocateFaultRepeatPolls = 480;
    private static readonly TimeSpan DefaultForkScanInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultRefusalFaultDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultRefusalFaultRepeat = TimeSpan.FromMinutes(5);
    // A dead child writes no more transcript; give the last flush a moment, then stop looking.
    private static readonly TimeSpan ChildExitSettle = TimeSpan.FromSeconds(3);
    // CARD-2738: how long the transcript of an exited session must stay quiet before the bound loop
    // stops polling it. Long enough for a late flush and for two or more fork scans.
    private static readonly TimeSpan DefaultExitedSleepAfter = TimeSpan.FromSeconds(30);
    private const int MaxReadChunkBytes = 1 << 20; // 1 MiB per poll
    // Slack on rule C3 for clock skew between the process-start stamp and Claude's own timestamps.
    private static readonly TimeSpan EpochSkewSlack = TimeSpan.FromSeconds(2);

    private readonly Guid _sessionId;
    private readonly string _cwd;
    private readonly SessionRunnerEventHub _events;
    private readonly ILogger _logger;
    // How long to wait for the exact <session-id>.jsonl before falling back to cwd-based discovery.
    private readonly TimeSpan _exactIdGrace;

    private readonly TimeSpan _refusalFaultDelay;
    // CARD-0101: injectable purely so a test can observe the SECOND and THIRD report of one
    // continuous fault (the repeat counter and the growing unbound clock are what the server
    // escalates on). Production stays on the measured 5-minute cadence.
    private readonly TimeSpan _refusalFaultRepeat;
    private readonly TranscriptClaimRegistry? _claims;
    private readonly SessionInputLog? _inputLog;
    private readonly DateTime? _firstInputUtc;
    private readonly DateTime? _childStartUtc;
    private readonly string? _agentName;
    private readonly bool _resumeLaunch;
    private string? _knownTranscriptPath;
    private readonly Action<string, string>? _onBound;
    private readonly Action? _onUnbound;
    private readonly IKnownSessionProbe? _knownSessions;
    private readonly string? _projectsRoot;
    private readonly CancellationTokenSource _cts = new();
    private volatile bool _claimRevoked;
    private int _bindGeneration;
    private Guid _claimRevokedBy;
    private Guid? _lastExactLossHolder;
    private DateTime? _lastExactLossReport;
    private readonly object _gate = new();
    private readonly List<RunnerTranscriptEvent> _entries = new();
    private readonly TimeProvider _time;
    private readonly DateTime _startedAtUtc;
    private readonly Dictionary<string, TranscriptCandidateProbe> _probes = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _lastScanFiles;
    private TranscriptWorkingState.WorkingAccumulator _working;
    private int _snapshots;
    private Task? _loop;
    private long _seq;
    private DateTime? _childExitedAtUtc;
    private readonly TerminalTranscriptCompletion _completion = new();
    private TimeSpan _boundPollDelay = PollInterval;
    private int _boundIdentityDrift;
    private long _boundInputVersion;
    private bool _boundStatSeen;
    private bool _boundStatExists;
    private long _boundStatLength;
    private DateTime _boundStatWriteUtc;
    private DateTime _lastIdentityCheckUtc;
    private bool _identityCurrent;
    private string? _boundStatPath;
    private DateTime _lastBoundChangeUtc;
    // CARD-2738: both set while the bound loop sleeps, and guarded by _gate.
    private TaskCompletionSource? _wake;
    private RunnerTranscriptReadiness? _asleepAt;
    // CARD-2745: _entries from this index on, numbered after _fileSeqBase, were parsed from the bound
    // file, whose first bytes up to _parsedThrough the loop hashed into _fileHash (loop thread only).
    // While the loop sleeps those entries are dropped and _releasedHash holds that hash; a read parses
    // them again from the file and later reads share that parse (_releasedRead) for ReleasedReadHold.
    // If the file is gone or no longer gives the same bytes they are lost for good: _entriesLost then
    // keeps every answer Unknown and incomplete. Any other IO fault keeps them released, to be tried
    // again. All but _fileHash are guarded by _gate.
    private int _fileEntryStart;
    private long _fileSeqBase;
    private readonly IncrementalHash _fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private byte[]? _releasedHash;
    private List<RunnerTranscriptEvent>? _releasedRead;
    private ITimer? _releasedReadDrop;
    private bool _entriesLost;

    /// <summary>CARD-2738: how long after the exit, and after the last change, the bound loop falls asleep.</summary>
    internal TimeSpan ExitedSleepAfter { get; init; } = DefaultExitedSleepAfter;

    /// <summary>CARD-2738: the bound loop of an exited session is waiting to be woken instead of polling.</summary>
    internal bool IsAsleep { get { lock (_gate) return _wake is not null; } }

    /// <summary>CARD-2745 test seams: how often released entries were parsed again from the file, and a
    /// fault thrown inside that read.</summary>
    internal int ReleasedParses => Volatile.Read(ref _releasedParses);
    private int _releasedParses;
    internal Action? ReleasedReadFault { get; set; }

    /// <summary>CARD-2745: how long entries parsed again from the file stay shared by later reads.</summary>
    internal TimeSpan ReleasedReadHold { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>CARD-2745 test seam: parsed entries this tailer holds in memory.</summary>
    internal int HeldEntries { get { lock (_gate) return _entries.Count + (_releasedRead?.Count ?? 0); } }

    /// <summary>CARD-1756: delay the bound loop will wait after the poll that set it.</summary>
    internal TimeSpan CurrentBoundPollDelay => _boundPollDelay;

    /// <summary>CARD-1756: a bound poll has observed that the open file is no longer the bound inode.</summary>
    internal bool BoundIdentityDrift => Volatile.Read(ref _boundIdentityDrift) != 0;
    private DateTime? _firstInputObservedUtc;
    private string? _unboundReason;
    private string? _readinessBindingId;
    private long _parsedThrough;
    private int _pendingBytes;
    private bool _reading = true;
    private bool _readinessParseFailed;
    private bool _readinessBindingInvalidated;
    private readonly UTF8Encoding _readinessUtf8 = new(false, true);

    /// <param name="claims">Process-wide "who is tailing what" registry (rule C1). Null disables the check.</param>
    /// <param name="inputLog">What this session was sent — the evidence for rule C4. Null means no
    /// heuristic bind can ever be justified, which is the safe default for a session with no input record.</param>
    /// <param name="firstInputUtc">Persisted first delivered-input time from the sidecar after runner adoption.</param>
    /// <param name="childStartUtc">Child process start, the epoch for rule C3.</param>
    /// <param name="agentName">Launch <c>--name</c>, for the C2b reject filter.</param>
    /// <param name="resumeLaunch">True for <c>--resume</c>/<c>--continue</c>: waives C3.</param>
    /// <param name="knownTranscriptPath">Sidecar-recorded path (restart re-adopt): re-tailed directly, no discovery.</param>
    /// <param name="onBound">Called with (path, how) whenever a transcript is bound, so the sidecar can record it.</param>
    /// <param name="onUnbound">Called when a bound transcript is dropped because its namesake reclaimed it.</param>
    /// <param name="knownSessions">C0: sessions this runner launched. Null disables C0.</param>
    public TranscriptTailer(
        Guid sessionId,
        string cwd,
        SessionRunnerEventHub events,
        ILogger logger,
        TimeSpan? exactIdGrace = null,
        TimeSpan? forkScanInterval = null,
        TranscriptClaimRegistry? claims = null,
        SessionInputLog? inputLog = null,
        DateTime? firstInputUtc = null,
        DateTime? childStartUtc = null,
        string? agentName = null,
        bool resumeLaunch = false,
        string? knownTranscriptPath = null,
        Action<string, string>? onBound = null,
        Action? onUnbound = null,
        IKnownSessionProbe? knownSessions = null,
        TimeSpan? refusalFaultDelay = null,
        TimeSpan? refusalFaultRepeat = null,
        string? projectsRoot = null,
        TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _startedAtUtc = UtcNow;
        _sessionId = sessionId;
        _cwd = cwd;
        _events = events;
        _logger = logger;
        _exactIdGrace = exactIdGrace ?? TimeSpan.FromSeconds(10);
        _refusalFaultDelay = refusalFaultDelay ?? DefaultRefusalFaultDelay;
        _refusalFaultRepeat = refusalFaultRepeat ?? DefaultRefusalFaultRepeat;
        _claims = claims;
        _inputLog = inputLog;
        _boundInputVersion = inputLog?.Version ?? 0;
        _firstInputUtc = firstInputUtc;
        _childStartUtc = childStartUtc;
        _agentName = string.IsNullOrWhiteSpace(agentName) ? null : agentName;
        _resumeLaunch = resumeLaunch;
        _knownTranscriptPath = string.IsNullOrWhiteSpace(knownTranscriptPath) ? null : knownTranscriptPath;
        _onBound = onBound;
        _onUnbound = onUnbound;
        _knownSessions = knownSessions;
        _projectsRoot = string.IsNullOrWhiteSpace(projectsRoot) ? null : projectsRoot;
        ForkScanInterval = forkScanInterval ?? DefaultForkScanInterval;
        _firstInputObservedUtc = firstInputUtc;
        _unboundReason = InputDelivered ? "locating" : "awaiting-input";
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>CARD-1624: what discovery costs this tailer (tests assert on it).</summary>
    internal TranscriptLocateCounters LocateCounters { get; } = new();

    /// <summary>How many full snapshots were taken (CARD-1624: the CPU watchdog must not take any).</summary>
    internal int SnapshotCount => Volatile.Read(ref _snapshots);

    /// <summary>
    /// CARD-1624: <see cref="TranscriptWorkingState.Classify"/> over everything parsed so far, kept
    /// up to date per entry instead of recomputed from a full snapshot by every caller.
    /// </summary>
    public TranscriptWorkingState.WorkingVerdict WorkingVerdict
    {
        get { lock (_gate) return _working.Verdict; }
    }

    /// <summary>How often the tailer looks for a mid-session conversation fork (see RunAsync).</summary>
    private TimeSpan ForkScanInterval { get; }

    /// <summary>The transcript currently being tailed, or null while unbound (tests/diagnostics).</summary>
    public string? BoundTranscriptPath { get; private set; }

    /// <inheritdoc />
    public string? BindHow { get; private set; }

    /// <inheritdoc />
    public string? UnboundReason => BoundTranscriptPath is null
        ? (!InputDelivered ? "awaiting-input" : _unboundReason == "awaiting-input" ? "locating" : _unboundReason)
        : null;

    private bool InputDelivered => _firstInputUtc is not null || _inputLog is { IsEmpty: false };

    public void Start() => _loop = Task.Run(() => RunAsync(_cts.Token));

    /// <summary>
    /// The child process is gone. A dead child writes no further transcript, so adoption attempts
    /// stop — and if input WAS delivered and nothing ever bound, that is reported now rather than
    /// polling silently for the rest of the runner's life.
    /// </summary>
    public void NotifyChildExited() => _childExitedAtUtc ??= UtcNow;

    public void NotifyClaimRevoked(string path, Guid newOwner)
    {
        if (BoundTranscriptPath is not { } bound)
            return;
        try
        {
            if (!string.Equals(Path.GetFullPath(bound), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                return;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        _claimRevokedBy = newOwner;
        _claimRevoked = true;
        lock (_gate) Wake();
    }

    /// <summary>Full ordered snapshot of everything parsed so far (for catch-up after a missed stream).</summary>
    public RunnerTranscriptDto Snapshot() => SnapshotAfter(0);

    public RunnerTranscriptDto SnapshotAfter(long since) => ReadSnapshot(since, paged: false);

    public RunnerTranscriptDto SnapshotPage(long since, TranscriptPageFormat format) =>
        ReadSnapshot(since, paged: true, format: format);

    private RunnerTranscriptDto ReadSnapshot(long since, bool paged, TranscriptPageFormat format = default)
    {
        Interlocked.Increment(ref _snapshots);
        lock (_gate)
        {
            // Before completion is read: a sleeping loop has not looked at the file since it fell asleep.
            var readiness = ObserveReadiness();
            IReadOnlyList<RunnerTranscriptEvent> entries = _entries;
            // CARD-2745: released entries are parsed again only when the read wants some of them.
            if (_releasedHash is not null && since < _seq)
            {
                if (ReleasedEntries(out _) is { } released)
                    entries = _entries.Count == 0 ? released : [.. _entries, .. released];
                else
                    readiness = readiness with { Status = "Unknown", Reason = "released_entries_unavailable" };
            }
            WakeIfChanged(readiness);
            var metadata = new RunnerTranscriptDto(_sessionId, [], _seq,
                _completion.IsComplete && !_claimRevoked && !_entriesLost, Readiness: readiness);
            return paged ? TranscriptEntries.Page(metadata, entries, since, format)
                : metadata with { Entries = TranscriptEntries.After(entries, since) };
        }
    }

    // Called under the same boundary as the entry snapshot. This observes live ingestion,
    // independently of the exit/settle and terminal-seat release protocols.
    private RunnerTranscriptReadiness ObserveReadiness()
    {
        RunnerTranscriptReadiness Result(string status, long length, string reason) =>
            new(status, _readinessBindingId, _parsedThrough, length, reason);
        var path = BoundTranscriptPath;
        if (path is null || _claimRevoked
            || (_claims is not null && _claims.OwnerOf(path)?.Owner != _sessionId))
            return Result("Unknown", 0, "unbound_or_revoked");
        if (_entriesLost)
            return Result("Unknown", 0, "released_entries_unavailable");
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || !TerminalObservation.IsCurrentFile(path))
                return Result("Unknown", 0, "file_identity_changed");
            var length = file.Length;
            if (length < _parsedThrough) _readinessBindingInvalidated = true;
            if (_readinessBindingInvalidated) return Result("Unknown", length, "file_shortened");
            if (_reading) return Result("Behind", length, "read_in_flight");
            if (length > _parsedThrough) return Result("Behind", length, "unread_suffix");
            if (_readinessParseFailed) return Result("Unknown", length, "parse_failed");
            if (_pendingBytes != 0) return Result("Unknown", length, "partial_record");
            return Result("Ready", length, "complete_current_file");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result("Unknown", 0, "file_unavailable");
        }
    }

    internal Func<CancellationToken, Task>? ReadinessAfterRead { get; set; }

    /// <summary>Invoked after a read-to-end and before the binding is accepted. Production leaves it unset.</summary>
    internal Func<CancellationToken, Task>? CompactionObserveAfterRead { get; set; }

    internal string? BindingIdentity => CaptureBinding()?.Identity;
    string? ITranscriptTailer.NativeBindingIdentity => !_claimRevoked
        && (_claims is null || BoundTranscriptPath is { } path && _claims.OwnerOf(path)?.Owner == _sessionId)
            ? BindingIdentity : null;

    public async Task<CompactionTailObservation> ObserveCompactionSilenceAsync(CancellationToken ct)
    {
        var before = CaptureBinding();
        if (before is null)
            return CompactionTailObservation.Unbound();

        try
        {
            var parsed = await ReadBoundFileAsync(before.Path, ct);
            if (parsed.Failure is not null)
                return parsed.Failure;

            if (CompactionObserveAfterRead is { } afterRead)
                await afterRead(ct);

            var after = CaptureBinding();
            if (after is null || after.Identity != before.Identity)
                return CompactionTailObservation.Stale(before.Identity);

            var grown = new FileInfo(before.Path);
            if (grown.Exists && grown.Length != parsed.Consumed)
            {
                var reread = await ReadBoundFileAsync(before.Path, ct);
                if (reread.Failure is not null)
                    return reread.Failure;
                parsed = reread;
                after = CaptureBinding();
                if (after is null || after.Identity != before.Identity)
                    return CompactionTailObservation.Stale(before.Identity);
            }

            return new CompactionTailObservation(
                CompactionObservationStatuses.Success,
                true,
                parsed.Consumed,
                before.Identity,
                parsed.TranscriptRevision,
                parsed.OutputRevision,
                parsed.NativeBoundaryId,
                parsed.NativeContinuationId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CompactionTailObservation.Unavailable();
        }
    }

    private async Task<(CompactionTailObservation? Failure, long Consumed, long TranscriptRevision, long OutputRevision, string? NativeBoundaryId, string? NativeContinuationId)> ReadBoundFileAsync(
        string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            return (CompactionTailObservation.Unavailable(), 0, 0, 0, null, null);

        var length = info.Length;
        var pending = new List<byte>();
        long offset = 0;
        long transcript = 0;
        long output = 0;
        string? boundaryId = null;
        string? continuationId = null;
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        while (offset < length)
        {
            var chunk = (int)Math.Min(length - offset, MaxReadChunkBytes);
            var buffer = new byte[chunk];
            int read;
            await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                read = await fs.ReadAsync(buffer.AsMemory(0, chunk), ct);
            }

            if (read <= 0)
                break;
            offset += read;
            pending.AddRange(read == buffer.Length ? buffer : buffer.AsSpan(0, read).ToArray());
            var consumed = TakeCompleteLines(pending, utf8, ref transcript, ref output, ref boundaryId, ref continuationId);
            if (consumed is not null)
                return (consumed, offset, transcript, output, boundaryId, continuationId);
        }

        if (pending.Count > 0)
            return (CompactionTailObservation.Partial(CaptureBinding()?.Identity), offset, transcript, output, boundaryId, continuationId);

        return (null, offset, transcript, output, boundaryId, continuationId);
    }

    private static CompactionTailObservation? TakeCompleteLines(
        List<byte> pending,
        UTF8Encoding utf8,
        ref long transcript,
        ref long output,
        ref string? boundaryId,
        ref string? continuationId)
    {
        var start = 0;
        for (var i = 0; i < pending.Count; i++)
        {
            if (pending[i] != (byte)'\n')
                continue;
            var count = i - start;
            if (count > 0)
            {
                string line;
                try { line = utf8.GetString(pending.GetRange(start, count).ToArray()).TrimEnd('\r'); }
                catch (DecoderFallbackException) { return CompactionTailObservation.Unparsed(null); }
                if (!string.IsNullOrWhiteSpace(line))
                {
                    try { using var _ = JsonDocument.Parse(line); }
                    catch (JsonException) { return CompactionTailObservation.Unparsed(null); }
                    foreach (var part in TranscriptNormalizer.Normalize(line))
                    {
                        transcript++;
                        if (part.Kind is TranscriptKinds.AssistantText or TranscriptKinds.Thinking or TranscriptKinds.ToolCall or TranscriptKinds.ToolResult)
                            output++;
                        if (TranscriptKinds.IsAutoCompactBoundary(part.Kind, part.Text))
                            boundaryId = part.Uuid;
                        if (TranscriptKinds.IsCompactionContinuationPrompt(part.Kind, part.Text))
                            continuationId = part.Uuid;
                    }
                }
            }

            start = i + 1;
        }

        if (start > 0)
            pending.RemoveRange(0, start);
        return null;
    }

    private BindingCapture? CaptureBinding()
    {
        var path = BoundTranscriptPath;
        if (string.IsNullOrEmpty(path))
            return null;
        return new BindingCapture(path, $"{path}|{BindHow}|{_bindGeneration}");
    }

    private sealed record BindingCapture(string Path, string Identity);

    internal TerminalSeatReleaseObservation TerminalObservation { get; } = new();

    public Task<TerminalTranscriptObservation> ObserveTerminalSeatAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_asleepAt is not null)
                WakeIfChanged(ObserveReadiness());
        }
        return TerminalObservation.ObserveAsync(
            () => BoundTranscriptPath is { } path && !_claimRevoked
                && (_claims is null || _claims.OwnerOf(path)?.Owner == _sessionId)
                ? (path, $"{path}|{BindHow}|{_bindGeneration}") : null,
            TranscriptNormalizer.Normalize, null, ct);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var path = await LocateAsync(ct);
                if (path is null)
                    return; // cancelled, or the session ended without ever producing a transcript

                _logger.LogInformation("Tailing transcript {Path} for session {SessionId}", path, _sessionId);

                long offset = 0;
                var pending = new List<byte>();
                var lastForkScan = UtcNow;
                var dropped = false;
                while (!ct.IsCancellationRequested)
                {
                    // CARD-2745: the released entries come back before anything is appended after them.
                    bool restored;
                    lock (_gate) restored = RestoreReleasedEntries();
                    if (!restored)
                    {
                        await Task.Delay(_boundPollDelay, _time, ct);
                        continue;
                    }
                    if (TerminalObservation.BeforePoll is { } beforePoll)
                        await beforePoll(ct);
                    await TerminalObservation.ReadGate.WaitAsync(ct);
                    Task? sleep = null;
                    try
                    {
                        lock (_gate) _reading = true;
                        _completion.Invalidate();
                        if (_claimRevoked)
                        {
                            HandleClaimRevoked(path);
                            dropped = true;
                            break;
                        }
                        // Mid-session fork watch: /clear forks the conversation to a FRESH file (canary:
                        // ClaudeLocalCommandCanaryTests) — the current file goes quiet and all further
                        // activity lands in the fork. Without following it, transcript ingestion (and with
                        // it working/idle + channel reply dispatch) silently dies for the rest of the
                        // session (live miss 2026-07-31: the AZ Care reply after a /clear never reached
                        // Telegram). Sequences stay monotonic across the switch; re-reading the fork from
                        // offset 0 is safe — the server dedupes by line uuid.
                        if (UtcNow - lastForkScan >= ForkScanInterval)
                        {
                            lastForkScan = UtcNow;
                            if (TryFindNewerFork(path) is { } fork && TryBind(fork, TranscriptBindMethods.Fork))
                            {
                                _logger.LogWarning(
                                    "Session {SessionId}: conversation forked mid-session (e.g. /clear); "
                                    + "switching tail {Old} -> {New}", _sessionId, path, fork);
                                path = fork;
                                offset = 0;
                                pending.Clear();
                                _lastBoundChangeUtc = UtcNow;
                            }
                        }

                        try
                        {
                            // One stat for the read, the identity decision and completion.
                            var info = new FileInfo(path);
                            var exists = info.Exists;
                            var length = exists ? info.Length : 0L;
                            var writeUtc = exists ? info.LastWriteTimeUtc : default;
                            var grew = false;
                            if (exists && length < offset)
                                lock (_gate) _readinessBindingInvalidated = true;
                            if (exists && length > offset)
                            {
                                byte[] buffer;
                                int read;
                                await using (var fs = new FileStream(
                                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                                {
                                    fs.Seek(offset, SeekOrigin.Begin);
                                    var len = (int)Math.Min(length - offset, MaxReadChunkBytes);
                                    buffer = new byte[len];
                                    read = await fs.ReadAsync(buffer.AsMemory(0, len), ct);
                                }

                                if (read > 0)
                                {
                                    grew = true;
                                    if (ReadinessAfterRead is { } afterRead) await afterRead(ct);
                                    _fileHash.AppendData(buffer, 0, read);
                                    offset += read;
                                    TerminalObservation.RecordConsumed(offset);
                                    pending.AddRange(read == buffer.Length ? buffer : buffer[..read]);
                                    ProcessPending(pending);
                                }
                            }
                            lock (_gate)
                            {
                                _parsedThrough = offset;
                                _pendingBytes = pending.Count;
                                _reading = false;
                            }
                            var currentFile = ResolveBoundIdentity(path, exists, length, writeUtc);
                            _completion.Observe(path, offset, pending.Count, _childExitedAtUtc, ChildExitSettle,
                                currentFile, exists, length);
                            _boundPollDelay = NextBoundPollDelay(grew);
                            if (grew)
                                _lastBoundChangeUtc = UtcNow;
                            sleep = FallAsleepIfFinished();
                        }
                        catch (IOException)
                        {
                            // File is mid-write / transiently locked — retry on the next poll.
                        }

                    }
                    finally { TerminalObservation.ReadGate.Release(); }

                    if (sleep is null)
                    {
                        await Task.Delay(_boundPollDelay, _time, ct);
                        continue;
                    }
                    await sleep.WaitAsync(ct);
                    _lastBoundChangeUtc = UtcNow;
                }

                if (!dropped)
                    return;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Transcript tailer failed for session {SessionId}", _sessionId);
        }
        finally { lock (_gate) _reading = true; }
    }

    // Opens the identity handle only when this poll's stat differs from the last successful
    // check, or when IdentityRecheckInterval has elapsed. An IO fault does not move that
    // snapshot, so the next poll tries again, and it does not stick as an inode change.
    private bool ResolveBoundIdentity(string path, bool exists, long length, DateTime writeUtc)
    {
        var statChanged = !_boundStatSeen
            || !string.Equals(_boundStatPath, path, StringComparison.OrdinalIgnoreCase)
            || exists != _boundStatExists
            || length != _boundStatLength
            || writeUtc != _boundStatWriteUtc;
        var intervalDue = _lastIdentityCheckUtc == default
            || UtcNow - _lastIdentityCheckUtc >= IdentityRecheckInterval;
        if (!statChanged && !intervalDue)
            return _identityCurrent;

        var match = TerminalObservation.MatchBoundFile(path);
        if (match == TerminalSeatReleaseObservation.BoundIdentityMatch.Unavailable)
            return false;

        _identityCurrent = match == TerminalSeatReleaseObservation.BoundIdentityMatch.Current;
        if (!_identityCurrent)
            Interlocked.Exchange(ref _boundIdentityDrift, 1);
        _lastIdentityCheckUtc = UtcNow;
        _boundStatSeen = true;
        _boundStatPath = path;
        _boundStatExists = exists;
        _boundStatLength = length;
        _boundStatWriteUtc = writeUtc;
        return _identityCurrent;
    }

    /// <summary>
    /// CARD-2738: an exited session keeps its tailer until its slot is released, often for days, and
    /// this loop went on polling its file and scanning for forks all that time. Once the file has been
    /// quiet for <see cref="ExitedSleepAfter"/> it waits instead, and drops the candidates it kept for
    /// the fork scan. A revoked claim wakes it, and so does a reader that finds the file different from
    /// what the loop last saw. Returns the wait, or null to go on polling.
    /// </summary>
    private Task? FallAsleepIfFinished()
    {
        if (_childExitedAtUtc is not { } exited
            || UtcNow - exited < ExitedSleepAfter || UtcNow - _lastBoundChangeUtc < ExitedSleepAfter)
            return null;
        Task wake;
        lock (_gate)
        {
            if (_claimRevoked)
                return null;
            var readiness = ObserveReadiness();
            // Never sleep on an answer that another poll would change: unread bytes, or a whole file
            // this poll could not certify (its identity check failed on a transient fault).
            if (readiness.Status == "Behind" || (readiness.Status == "Ready" && !_completion.IsComplete))
                return null;
            _asleepAt = readiness;
            _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wake = _wake.Task;
            // CARD-2745: only a whole, current, complete file can give its entries back.
            if (readiness.Status == "Ready" && _entries.Count > _fileEntryStart)
            {
                _releasedHash = _fileHash.GetCurrentHash();
                _entries.RemoveRange(_fileEntryStart, _entries.Count - _fileEntryStart);
                _entries.TrimExcess();
            }
        }
        _probes.Clear();
        _probes.TrimExcess();
        return wake;
    }

    // Caller must hold _gate. Puts the released entries back for the woken loop to append to. False
    // while a passing IO fault keeps them unreadable: they stay released and the next poll tries again.
    private bool RestoreReleasedEntries()
    {
        if (_releasedHash is null)
            return true;
        var released = ReleasedEntries(out var lost);
        if (released is null && !lost)
            return false;
        _releasedHash = null;
        _releasedRead = null;
        if (released is null)
        {
            _entriesLost = true;
            _logger.LogWarning("Session {SessionId}: transcript {Path} changed or went away while its entries were "
                + "released; they cannot be read again", _sessionId, BoundTranscriptPath);
            return true;
        }
        _entries.AddRange(released);
        return true;
    }

    // Caller must hold _gate. The released entries, parsed again at most once per ReleasedReadHold, so
    // a page walk or readers at once share one parse and nobody keeps it for long.
    private List<RunnerTranscriptEvent>? ReleasedEntries(out bool lost)
    {
        lost = false;
        if (_releasedRead is { } shared)
            return shared;
        if (ReadReleasedEntries(out lost) is not { } read)
            return null;
        _releasedRead = read;
        _releasedReadDrop ??= _time.CreateTimer(_ => { lock (_gate) _releasedRead = null; },
            null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _releasedReadDrop.Change(ReleasedReadHold, Timeout.InfiniteTimeSpan);
        return read;
    }

    /// <summary>
    /// CARD-2745. Caller must hold _gate. Parses the released entries again from the first
    /// <see cref="_parsedThrough"/> bytes of the bound file, split and numbered as
    /// <see cref="ProcessPending"/> and <see cref="EmitLine"/> did. Null unless those bytes hash to what
    /// the loop read, so a read never shows other entries under these numbers. <paramref name="lost"/>
    /// says the file proved them gone: it is missing, shorter, or hashes differently. Any other IO
    /// fault returns null with <paramref name="lost"/> false.
    /// </summary>
    private List<RunnerTranscriptEvent>? ReadReleasedEntries(out bool lost)
    {
        lost = true;
        if (BoundTranscriptPath is not { } path || _releasedHash is null)
            return null;
        Interlocked.Increment(ref _releasedParses);
        var entries = new List<RunnerTranscriptEvent>((int)(_seq - _fileSeqBase));
        var seq = _fileSeqBase;
        try
        {
            ReleasedReadFault?.Invoke();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[64 * 1024];
            var line = new MemoryStream();
            for (var remaining = _parsedThrough; remaining > 0;)
            {
                var read = fs.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read <= 0)
                    return null;
                hash.AppendData(buffer, 0, read);
                remaining -= read;
                var start = 0;
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)'\n')
                        continue;
                    line.Write(buffer, start, i - start);
                    start = i + 1;
                    if (line.Length == 0)
                        continue;
                    var text = Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
                    line.SetLength(0);
                    IReadOnlyList<TranscriptPart> parts;
                    try { parts = TranscriptNormalizer.Normalize(text); }
                    catch (Exception) { continue; }
                    foreach (var p in parts)
                        entries.Add(ToEvent(p, ++seq));
                }
                line.Write(buffer, start, read - start);
            }
            return hash.GetCurrentHash().AsSpan().SequenceEqual(_releasedHash) ? entries : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Session {SessionId}: released transcript entries unreadable for now", _sessionId);
            lost = false;
            return null;
        }
    }

    // Caller must hold _gate. Completion is withdrawn until the woken loop has read the file again.
    private void WakeIfChanged(RunnerTranscriptReadiness readiness)
    {
        if (_asleepAt is not null && readiness != _asleepAt)
            Wake();
    }

    // Caller must hold _gate.
    private void Wake()
    {
        if (_wake is not { } wake)
            return;
        _wake = null;
        _asleepAt = null;
        _completion.Invalidate();
        wake.TrySetResult();
    }

    private TimeSpan NextBoundPollDelay(bool grew)
    {
        var inputVersion = _inputLog?.Version ?? 0;
        var inputChanged = inputVersion != _boundInputVersion;
        _boundInputVersion = inputVersion;
        if (grew || inputChanged)
            return PollInterval;
        // The child is gone but the last flush has not settled: stay fast.
        if (_childExitedAtUtc is not null && !_completion.IsComplete)
            return PollInterval;
        if (_childExitedAtUtc is not null && _completion.IsComplete)
            return QuietPollCap;
        return TimeSpan.FromTicks(Math.Min(_boundPollDelay.Ticks * 2, QuietPollCap.Ticks));
    }

    private void HandleClaimRevoked(string path)
    {
        var newOwner = _claimRevokedBy;
        lock (_gate)
        {
            BoundTranscriptPath = null;
            BindHow = null;
            _readinessBindingId = null;
            _reading = true;
            _bindGeneration++;
            _claimRevoked = false;
        }
        _knownTranscriptPath = null;
        _logger.LogWarning(
            "Session {SessionId}: transcript {Path} was reclaimed by its namesake session {NewOwner}; "
            + "it was never ours. Dropping it and resuming discovery.",
            _sessionId, path, newOwner);
        _events.Publish(
            SessionRunnerEventNames.SessionTranscriptFault,
            new RunnerTranscriptFaultEvent(
                _sessionId,
                TranscriptFaultKinds.ClaimRevoked,
                $"Reclaimed by namesake session {newOwner:D}",
                CandidatePath: path,
                UnboundSeconds: 0,
                Repeat: 1));
        try { _onUnbound?.Invoke(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Clearing the transcript binding for session {SessionId} failed", _sessionId); }
    }

    // Split the accumulated bytes on '\n' (never part of a UTF-8 multi-byte sequence), decode and
    // emit each complete line, and keep the trailing partial line for the next read.
    private void ProcessPending(List<byte> pending)
    {
        var start = 0;
        for (var i = 0; i < pending.Count; i++)
        {
            if (pending[i] != (byte)'\n')
                continue;

            var count = i - start;
            if (count > 0)
            {
                var bytes = pending.GetRange(start, count).ToArray();
                // Preserve legacy normalization, but replacement decoding cannot certify live
                // receipt readiness. A malformed byte invalidates this binding's observation.
                try { _readinessUtf8.GetCharCount(bytes); }
                catch (DecoderFallbackException) { lock (_gate) _readinessParseFailed = true; }
                var line = Encoding.UTF8.GetString(bytes).TrimEnd('\r');
                EmitLine(line);
            }
            start = i + 1;
        }

        if (start > 0)
            pending.RemoveRange(0, start);
        // CARD-2738: this loop outlives the child, and RemoveRange keeps the largest read's capacity.
        pending.TrimExcess();
    }

    private RunnerTranscriptEvent ToEvent(TranscriptPart p, long seq) => new(
        _sessionId, seq, p.Kind, p.Uuid, p.ParentUuid, p.Timestamp,
        p.Role, p.Text, p.ToolName, p.ToolInput, p.ToolUseId, p.ToolIsError, p.StopReason,
        p.ApiCallId, p.InputTokens, p.OutputTokens, p.CacheReadTokens, p.CacheCreationTokens,
        p.IsApiError, p.ApiErrorClass, p.ApiErrorStatus, p.Model, p.ModelCalls,
        p.ApiErrorTimeZoneId);

    private void EmitLine(string line)
    {
        _completion.ObserveLine(line);
        if (!string.IsNullOrWhiteSpace(line))
        {
            try
            {
                using var parsed = JsonDocument.Parse(line);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                    lock (_gate) _readinessParseFailed = true;
            }
            catch (JsonException) { lock (_gate) _readinessParseFailed = true; }
        }
        IReadOnlyList<TranscriptPart> parts;
        try { parts = TranscriptNormalizer.Normalize(line); }
        catch (Exception ex)
        {
            _completion.ParseFailed();
            lock (_gate) _readinessParseFailed = true;
            _logger.LogDebug(ex, "Failed to normalize transcript line for session {SessionId}", _sessionId);
            return;
        }

        foreach (var p in parts)
        {
            RunnerTranscriptEvent evt;
            lock (_gate)
            {
                evt = ToEvent(p, ++_seq);
                _entries.Add(evt);
                _working.Observe(evt);
            }
            _events.Publish(SessionRunnerEventNames.SessionTranscript, evt);
        }
    }

    /// <summary>
    /// Finds the session's JSONL, or returns null when the session ends without one. Claude creates
    /// the file lazily — for an interactive session not until the first prompt is submitted — so a
    /// missing transcript is normal and this polls for the session's lifetime. The order below is
    /// the decision procedure; each step is a positive identification, never a guess.
    /// </summary>
    private async Task<string?> LocateAsync(CancellationToken ct)
    {
        // CARD-2738: an exited session keeps its tailer until its slot is released, so whatever a
        // finished search leaves here stays for days. A bound tailer keeps the candidates of its own
        // cwd, which TryFindNewerFork goes on reading; the rest is every other transcript on the
        // machine. A revoked claim comes back through here and builds them again.
        string? found = null;
        try { return found = await SearchAsync(ct); }
        finally
        {
            foreach (var file in _probes.Where(p => found is null || !CwdMatches(p.Value.Cwd)).Select(p => p.Key).ToList())
                _probes.Remove(file);
            _probes.TrimExcess();
            _lastObservations.Clear();
            _lastObservations.TrimExcess();
            _lastScanFiles = null;
        }
    }

    /// <summary>Test seam: candidate probes held, and the bytes they hold of what they read.</summary>
    internal (int Probes, long Bytes) HeldCandidates =>
        (_probes.Count, _probes.Values.ToArray().Sum(p => (long)p.HeldBytes));

    private async Task<string?> SearchAsync(CancellationToken ct)
    {
        var fileName = _sessionId.ToString("D") + ".jsonl";
        var projectsRoot = _projectsRoot ?? ResolveProjectsRoot(null);

        // Consecutive polls that could not even look. A transcript that simply has not been written
        // yet is normal and stays silent; a root that is missing or unreadable is a fault, and
        // without this the session would spend its entire life failing to ingest with NOTHING in
        // the log to say so.
        var faultPolls = 0;
        DateTime? refusingSince = null;
        DateTime? emptySince = null;
        DateTime? lastRefusalFault = null;
        // CARD-0101: how many times this CONTINUOUS fault has been reported. Reset with the fault
        // itself (below), so it is a measure of this episode and never of the session's lifetime.
        var refusalRepeat = 0;
        // CARD-1624: the full scan is the expensive part (every transcript on the machine); it
        // runs when due by the backoff clock or when the per-poll watch saw something move.
        var scanInterval = LocatePollInterval;
        DateTime? nextScanAt = null;
        CandidateVerdict? lastVerdict = null;
        LocateWatch? watch = null;
        var cwdProjectDir = ClaudeProjectDirName(_cwd) is { } dirName ? Path.Combine(projectsRoot, dirName) : null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 1. Sidecar: this runner already knew which file this session reads. A restart
                //    re-tails it directly — no discovery, so a busier stranger in the same cwd is
                //    never even considered (this REPLACES the old active-pre-existing heuristic).
                if (_knownTranscriptPath is { } known
                    && File.Exists(known)
                    && TryBind(known, TranscriptBindMethods.Sidecar))
                {
                    return known;
                }

                if (!Directory.Exists(projectsRoot))
                {
                    ReportRootFault(++faultPolls, projectsRoot, "the transcript root does not exist", null);
                }
                else
                {
                    faultPolls = 0;

                    // 2. Claude honoured --session-id: the filename IS the positive identification.
                    //    Claude names the project dir after the cwd, so that one is looked at on
                    //    every poll; every other dir is part of the full scan below.
                    if (cwdProjectDir is not null)
                    {
                        var expected = Path.Combine(cwdProjectDir, fileName);
                        if (File.Exists(expected) && TryBind(expected, TranscriptBindMethods.Exact))
                            return expected;
                    }

                    var pastGrace = UtcNow - _startedAtUtc >= _exactIdGrace;
                    var watchFired = watch is not null && watch.Changed(_inputLog, LocateCounters);
                    if (nextScanAt is null || UtcNow >= nextScanAt || watchFired || (pastGrace && lastVerdict is null))
                    {
                        LocateCounters.CountFullScan();
                        var relevantChange = watchFired;
                        foreach (var dir in Directory.EnumerateDirectories(projectsRoot))
                        {
                            var candidate = Path.Combine(dir, fileName);
                            if (File.Exists(candidate) && TryBind(candidate, TranscriptBindMethods.Exact))
                                return candidate;
                        }

                        // 3. Claude forked to a self-chosen id. Discover by evidence, once the exact
                        //    file has had a fair chance to appear.
                        if (pastGrace)
                        {
                            var verdict = EvaluateCandidates(projectsRoot);
                            if (verdict.Winner is { } winner && TryBind(winner, verdict.How))
                            {
                                _logger.LogWarning(
                                    "Session {SessionId}: <session-id>.jsonl never appeared (Claude forked the id); "
                                    + "adopting {Path} ({How}) — cwd {Cwd}",
                                    _sessionId, winner, verdict.How, _cwd);
                                return winner;
                            }

                            lastVerdict = verdict;
                            relevantChange |= verdict.RelevantChange;
                        }

                        watch = LocateWatch.Capture(projectsRoot, cwdProjectDir, lastVerdict, _inputLog, LocateCounters);
                        scanInterval = relevantChange
                            ? LocatePollInterval
                            : TimeSpan.FromTicks(Math.Min(scanInterval.Ticks * 2, MaxFullScanInterval.Ticks));
                        nextScanAt = UtcNow + scanInterval;
                    }

                    // Fault judgement runs every poll on the latest verdict, so its clocks keep
                    // the poll's resolution however far the full scan has backed off.
                    if (pastGrace && lastVerdict is { } current)
                    {
                        var inputDelivered = InputDelivered;
                        refusingSince = current.ExactFileHeldBy is not null
                            || (inputDelivered && current.Refusals.Count > 0)
                            ? refusingSince ?? UtcNow
                            : null;
                        MaybeReportRefusal(current, ref refusingSince, ref lastRefusalFault, ref refusalRepeat);

                        // CARD-0073 S1: C2 itself found nothing, so Refusals is empty and the
                        // refusal path stays silent. A live child that has already been typed at
                        // and still has zero cwd-matching candidates is the 10e30ff7 shape — it
                        // must not run unbound forever with nothing on the wire.
                        emptySince = inputDelivered && IsEmptyCensus(current)
                            ? emptySince ?? UtcNow
                            : null;
                        MaybeReportNoCandidates(current, ref emptySince, ref lastRefusalFault, ref refusalRepeat);
                        UpdateUnboundReason(current);

                        // The repeat counter belongs to the EPISODE, not the session: once neither
                        // shape is live any more the next fault starts again at 1, so an escalation
                        // can never be inherited from a fault that has already cleared.
                        if (refusingSince is null && emptySince is null)
                        {
                            refusalRepeat = 0;
                            lastRefusalFault = null;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Retry — a directory being written to can throw transiently. But a fault that
                // never clears used to be invisible, so it is reported once it persists.
                ReportRootFault(++faultPolls, projectsRoot, ex.Message, ex);
            }

            if (_childExitedAtUtc is { } exitedAt && UtcNow - exitedAt >= ChildExitSettle)
            {
                ReportMissingAfterChildExit();
                return null;
            }

            LocateCounters.CountTick();
            try { await Task.Delay(LocatePollInterval, _time, ct); }
            catch (OperationCanceledException) { return null; }
        }

        return null;
    }

    /// <summary>
    /// Takes ownership of a transcript and records the binding. The claim (rule C1) is the atomic
    /// arbiter: candidates are evaluated without side effects, and only the winner is claimed, so
    /// two tailers that both judge one file eligible cannot both adopt it — exactly one
    /// <see cref="TranscriptClaimRegistry.TryClaim"/> succeeds and the loser simply keeps looking.
    /// </summary>
    private bool TryBind(string path, string how)
    {
        if (_claims is not null)
        {
            var claim = _claims.TryClaim(path, _sessionId);
            if (!claim.Claimed)
            {
                if (how == TranscriptBindMethods.Exact)
                {
                    var holder = _claims.OwnerOf(path);
                    _lastExactLossHolder = holder?.Owner;
                    if (_lastExactLossReport is null
                        || UtcNow - _lastExactLossReport.Value >= _refusalFaultRepeat)
                    {
                        _lastExactLossReport = UtcNow;
                        _logger.LogWarning(
                            "Session {SessionId}: its own transcript {Path} is held by session {Holder} ({Strength}); not adopting.",
                            _sessionId, path, holder?.Owner, holder?.Strength);
                    }
                }
                else
                {
                    _logger.LogDebug(
                        "Session {SessionId}: transcript {Path} is already claimed by another session; not adopting",
                        _sessionId, path);
                }

                return false;
            }
        }

        lock (_gate)
        {
            TerminalObservation.Bind(path);
            BoundTranscriptPath = path;
            BindHow = how;
            _bindGeneration++;
            _readinessBindingId = Guid.NewGuid().ToString("N");
            _parsedThrough = 0;
            _pendingBytes = 0;
            _readinessParseFailed = false;
            _readinessBindingInvalidated = false;
            _reading = true;
            // CARD-2745: the loop reads a newly bound file from offset 0. Bound only while it runs, so
            // nothing is released here.
            _fileEntryStart = _entries.Count;
            _fileSeqBase = _seq;
            _fileHash.GetHashAndReset();
        }
        try { _onBound?.Invoke(path, how); }
        catch (Exception ex) { _logger.LogDebug(ex, "Recording the transcript binding for session {SessionId} failed", _sessionId); }

        // Exact-id and sidecar binds are self-evidently this session's file; the heuristic ones are
        // the interesting audit trail (which file is an agent actually reading, and on what basis).
        if (how is not TranscriptBindMethods.Exact and not TranscriptBindMethods.Sidecar)
        {
            _events.Publish(
                SessionRunnerEventNames.SessionTranscriptBound,
                new RunnerTranscriptBoundEvent(_sessionId, path, how));
        }

        return true;
    }

    private readonly record struct CandidateRefusal(string Detail, bool IsC3, DateTime LastWriteUtc);

    private readonly record struct CandidateVerdict(
        string? Winner,
        string How,
        IReadOnlyList<CandidateRefusal> Refusals,
        int FilesUnderRoot,
        int CwdMatched,
        int PostStartCandidates,
        string? ExactFileHeldBy = null)
    {
        /// <summary>CARD-1624: a file appeared, vanished, or an undecided candidate changed.</summary>
        public bool RelevantChange { get; init; }

        /// <summary>Candidates that could still become ours (cwd unknown, or C4 not yet proven), with what was seen.</summary>
        public IReadOnlyList<(string Path, long Length, DateTime WriteUtc)> Undecided { get; init; } = [];

        /// <summary>Directories holding a cwd-matched candidate: where this session's file would appear.</summary>
        public IReadOnlyCollection<string> CandidateDirs { get; init; } = [];
    }

    /// <summary>
    /// Applies C1–C4 to every transcript under the projects root and returns the best qualifying
    /// candidate (newest mtime as a TIEBREAK only — recency is never evidence), plus the reasons
    /// any near-miss was refused, for the fault report.
    /// </summary>
    private CandidateVerdict EvaluateCandidates(string projectsRoot)
    {
        var qualified = new List<(string Path, DateTime Mtime)>();
        var refusals = new List<CandidateRefusal>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filesUnderRoot = 0;
        var cwdMatched = 0;
        var postStartCandidates = 0;
        var undecided = new List<(string Path, long Length, DateTime WriteUtc)>();
        var candidateDirs = new HashSet<string>(StringComparer.Ordinal);
        var previous = _lastScanFiles;
        var relevantChange = previous is null;

        foreach (var file in Directory.EnumerateFiles(projectsRoot, "*.jsonl", SearchOption.AllDirectories))
        {
            seen.Add(file);
            filesUnderRoot++;
            if (previous is not null && !previous.Contains(file))
                relevantChange = true;

            if (Path.GetFileNameWithoutExtension(file).Equals(_sessionId.ToString("D"), StringComparison.OrdinalIgnoreCase))
                continue; // the exact file is handled by the fast path

            // C0 — CARD-0181. A transcript whose basename is another session's id is that session's
            // by name, and this runner knows the session exists because it wrote a sidecar for it.
            // No amount of content evidence makes it ours: two incarnations of one always-on agent
            // share cwd, --name and a templated launch note, so C2/C2b/C4 all pass — and C3 only
            // rejects OLDER files.
            if (TranscriptClaimRegistry.TryReadNamesake(file) is { } namesake
                && namesake != _sessionId
                && _knownSessions?.Exists(namesake) == true)
            {
                refusals.Add(new($"{file}: named for session {namesake:D}, which this runner launched", IsC3: false, DateTime.MinValue));
                continue;
            }

            // C1 — someone else's transcript, definitively.
            if (_claims?.IsClaimedByOther(file, _sessionId) == true)
                continue;

            // CARD-1624: a file whose recorded cwd is already known to be someone else's is
            // rejected below without reading anything, so it is not even stat-ed — that per-file
            // stat of every transcript on the machine, four times a second, was the hot path.
            var known = _probes.TryGetValue(file, out var before);
            if (known && before!.Cwd is not null && !CwdMatches(before.Cwd))
                continue;
            var undecidedBefore = !known || before!.Cwd is null || !before.ContentMatched;

            // One stat, from the file itself (a directory entry's copy can lag a writer that holds
            // the file open): the write time for C2b-C4 ordering, and with the length, whether the
            // probe has anything new to read.
            DateTime mtime;
            long length;
            try
            {
                LocateCounters.CountStat();
                var info = new FileInfo(file);
                mtime = info.LastWriteTimeUtc;
                if (!info.Exists)
                    continue; // gone: the probe would refuse to read it this pass, as before
                length = info.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            var observed = (length, mtime);

            // C2 — a different cwd is a different conversation entirely; not a near-miss worth
            // reporting. Also the cheap gate: a non-matching file is never read past its lead.
            if (ProbeCwdMatchingCandidate(file, observed) is not { } probe)
            {
                if (_probes.TryGetValue(file, out var unknown) && unknown.Cwd is null)
                {
                    undecided.Add((file, length, mtime));
                    relevantChange |= undecidedBefore && IsChangedObservation(file, observed);
                }
                continue;
            }
            cwdMatched++;
            if (Path.GetDirectoryName(file) is { } candidateDir)
                candidateDirs.Add(candidateDir);

            // C2b — a name we know is not ours. Absence is neutral: operator sessions may carry
            // their own names and older Claude versions may write none at all.
            if (_agentName is not null
                && probe.AgentName is { } candidateName
                && !string.Equals(candidateName, _agentName, StringComparison.OrdinalIgnoreCase))
            {
                refusals.Add(new($"{file}: agent-name '{candidateName}' is not '{_agentName}'", IsC3: false, mtime));
                continue;
            }

            // C3 — a transcript for this session cannot have started before the session did.
            if (!EpochOk(probe.FirstTimestamp))
            {
                refusals.Add(new(
                    $"{file}: first timestamped record {probe.FirstTimestamp:O} predates the child start {_childStartUtc:O}",
                    IsC3: true,
                    mtime));
                continue;
            }

            postStartCandidates++;

            // C4 — the only positive identification: text WE sent, recorded as a prompt in there.
            if (!probe.ContentMatched)
            {
                undecided.Add((file, length, mtime));
                relevantChange |= undecidedBefore && IsChangedObservation(file, observed);
                refusals.Add(new($"{file}: no prompt in it matches input delivered to this session", IsC3: false, mtime));
                continue;
            }

            qualified.Add((file, mtime));
        }

        PruneProbes(seen);
        if (previous is not null && previous.Any(p => !seen.Contains(p)))
            relevantChange = true;
        _lastScanFiles = seen;
        foreach (var (path, length, write) in undecided)
            _lastObservations[path] = (length, write);
        foreach (var stale in _lastObservations.Keys.Where(p => !seen.Contains(p)).ToList())
            _lastObservations.Remove(stale);

        if (qualified.Count > 0)
        {
            return new CandidateVerdict(
                qualified.OrderByDescending(c => c.Mtime).First().Path,
                TranscriptBindMethods.Discovery,
                refusals,
                filesUnderRoot,
                cwdMatched,
                postStartCandidates,
                ExactFileHeldBy: FormatHolder(_lastExactLossHolder))
            { RelevantChange = true };
        }

        return new CandidateVerdict(
            null, TranscriptBindMethods.Discovery, refusals, filesUnderRoot, cwdMatched, postStartCandidates,
            ExactFileHeldBy: FormatHolder(_lastExactLossHolder))
        {
            RelevantChange = relevantChange,
            Undecided = undecided,
            CandidateDirs = candidateDirs,
        };
    }

    private readonly Dictionary<string, (long Length, DateTime WriteUtc)> _lastObservations = new(StringComparer.OrdinalIgnoreCase);

    private bool IsChangedObservation(string file, (long Length, DateTime WriteUtc) observed) =>
        !_lastObservations.TryGetValue(file, out var last) || last != observed;

    /// <summary>
    /// Claude's project directory name for a cwd: every character that is not an ASCII letter or
    /// digit becomes '-' (<c>C:\src\Antiphon</c> -> <c>C--src-Antiphon</c>). Only a hint for where to
    /// look first — a name that does not match is still found by the full scan.
    /// </summary>
    internal static string? ClaudeProjectDirName(string? cwd) =>
        string.IsNullOrWhiteSpace(cwd) ? null : Regex.Replace(cwd, "[^a-zA-Z0-9]", "-");

    /// <summary>
    /// CARD-1624: the cheap per-poll question "could a full scan now find something new?" — our
    /// input log moved, a watched directory (the root, the cwd's project dir, any dir holding a
    /// cwd-matched candidate) gained or lost an entry, or an undecided candidate grew. A yes brings
    /// the full scan back to the next poll; a no lets it keep backing off.
    /// </summary>
    private sealed class LocateWatch
    {
        private readonly SessionInputLog? _log;
        private readonly long _logVersion;
        private readonly List<(string Path, DateTime WriteUtc)> _dirs = new();
        private readonly List<(string Path, long Length, DateTime WriteUtc)> _files;

        private LocateWatch(SessionInputLog? log, List<(string, long, DateTime)> files)
        {
            _log = log;
            _logVersion = log?.Version ?? 0;
            _files = files;
        }

        public static LocateWatch Capture(
            string projectsRoot, string? cwdProjectDir, CandidateVerdict? verdict, SessionInputLog? log, TranscriptLocateCounters counters)
        {
            var files = verdict is { } v && v.Undecided.Count <= MaxWatchedFiles ? v.Undecided.ToList() : [];
            var watch = new LocateWatch(log, files);
            var dirs = new HashSet<string>(StringComparer.Ordinal) { projectsRoot };
            if (cwdProjectDir is not null)
                dirs.Add(cwdProjectDir);
            if (verdict is { } withDirs)
                dirs.UnionWith(withDirs.CandidateDirs);
            foreach (var dir in dirs)
                watch._dirs.Add((dir, DirectoryWrite(dir, counters)));
            return watch;
        }

        public bool Changed(SessionInputLog? log, TranscriptLocateCounters counters)
        {
            if (!ReferenceEquals(log, _log) || (log?.Version ?? 0) != _logVersion)
                return true;
            foreach (var (dir, write) in _dirs)
            {
                if (DirectoryWrite(dir, counters) != write)
                    return true;
            }
            foreach (var (file, length, write) in _files)
            {
                counters.CountWatchStat();
                var info = new FileInfo(file);
                if (!info.Exists || info.Length != length || info.LastWriteTimeUtc != write)
                    return true;
            }
            return false;
        }

        // A missing directory reads as DateTime.MinValue, so appearing is a change too.
        private static DateTime DirectoryWrite(string dir, TranscriptLocateCounters counters)
        {
            counters.CountWatchStat();
            var info = new DirectoryInfo(dir);
            return info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;
        }
    }

    /// <summary>
    /// Reads a candidate in two phases, and returns it only if its recorded cwd is ours (C2).
    ///
    /// Phase one reads just enough to find the cwd — the projects root holds every project on the
    /// machine, and answering "is this even our working directory?" must not cost a full read of
    /// each one. Only a cwd match earns the deep scan that collects prompts for C4.
    /// </summary>
    private TranscriptCandidateProbe? ProbeCwdMatchingCandidate(string file, (long Length, DateTime WriteUtc)? observed = null)
    {
        if (!_probes.TryGetValue(file, out var probe))
            _probes[file] = probe = new TranscriptCandidateProbe(file, LocateCounters);

        if (probe.Cwd is null && !probe.Refresh(_inputLog, TranscriptCandidateProbe.LeadScanBytes, observed))
            return null;
        if (!CwdMatches(probe.Cwd))
        {
            if (probe.Cwd is not null)
                probe.ReleaseRead();
            return null;
        }

        return probe.Refresh(_inputLog, observed: observed) && probe.HasRecords ? probe : null;
    }

    // Candidate state is per file and the projects root is shared with every other session on the
    // box; drop probes for files that have gone away so a long-lived unbound session cannot grow
    // one entry per transcript ever written in this cwd.
    private void PruneProbes(HashSet<string> seen)
    {
        foreach (var stale in _probes.Keys.Where(p => !seen.Contains(p)).ToList())
            _probes.Remove(stale);
    }

    /// <summary>
    /// Rule C3. A candidate whose first TIMESTAMPED record predates the child process cannot be
    /// this session's transcript. Untimestamped records (the leading meta block) are not evidence
    /// either way, so a file that has produced none yet passes — C4 is what actually identifies it.
    /// Waived entirely for a resume launch: <c>--resume</c> can fork to a new file whose copied
    /// history carries the ORIGINAL timestamps, and refusing that would break resume re-adoption.
    /// </summary>
    private bool EpochOk(DateTimeOffset? firstTimestamp)
    {
        if (_resumeLaunch || _childStartUtc is not { } childStart || firstTimestamp is not { } first)
            return true;
        return first.UtcDateTime >= childStart - EpochSkewSlack;
    }

    private bool CwdMatches(string? candidateCwd)
    {
        if (string.IsNullOrWhiteSpace(candidateCwd) || string.IsNullOrWhiteSpace(_cwd))
            return false;
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.GetFullPath(candidateCwd), Path.GetFullPath(_cwd), comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// A conversation file that forked off the one being tailed: created AFTER this tailer started,
    /// written more recently than the current file, same recorded cwd — and, since CARD-0006, also
    /// unclaimed (C1) and content-matched (C4), so a sibling session's <c>/clear</c> fork in the
    /// same cwd can never be stolen. A fresh <c>/clear</c> fork holds only the command record at
    /// first, so the switch defers until this session's next real prompt lands in it: harmless, the
    /// old file is quiet, working/idle correctly reads idle, and the queued post-clear delivery is
    /// what completes the identification.
    /// </summary>
    private string? TryFindNewerFork(string currentPath)
    {
        try
        {
            var currentWrite = File.GetLastWriteTimeUtc(currentPath);
            var projectDir = Path.GetDirectoryName(currentPath);
            if (projectDir is null || !Directory.Exists(projectDir))
                return null;

            string? best = null;
            var bestWrite = DateTime.MinValue;
            foreach (var file in Directory.EnumerateFiles(projectDir, "*.jsonl"))
            {
                if (string.Equals(file, currentPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TranscriptClaimRegistry.TryReadNamesake(file) is { } forkNamesake
                    && forkNamesake != _sessionId
                    && _knownSessions?.Exists(forkNamesake) == true)
                    continue;
                if (_claims?.IsClaimedByOther(file, _sessionId) == true)
                    continue;
                DateTime created, written;
                try
                {
                    created = File.GetCreationTimeUtc(file);
                    written = File.GetLastWriteTimeUtc(file);
                }
                catch (IOException) { continue; }
                if (created < _startedAtUtc || written <= currentWrite || written <= bestWrite)
                    continue;

                if (ProbeCwdMatchingCandidate(file) is not { } probe)
                    continue;
                if (_agentName is not null
                    && probe.AgentName is { } candidateName
                    && !string.Equals(candidateName, _agentName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!probe.ContentMatched)
                    continue;

                best = file;
                bestWrite = written;
            }
            return best;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Reports a persistent inability to look for the transcript at all. Deliberately NOT called
    /// when the transcript merely has not appeared yet — Claude creates it lazily, so for an
    /// interactive session that is the normal state for as long as the user takes to type. Only a
    /// missing or unreadable root is a fault, and at four polls a second it has to be rate-limited:
    /// once it has persisted ~30s, then every ~2 minutes.
    /// </summary>
    private void ReportRootFault(int faultPolls, string projectsRoot, string reason, Exception? ex)
    {
        var firstReport = faultPolls == LocateFaultFirstReportPolls;
        var repeatReport = faultPolls > LocateFaultFirstReportPolls
            && faultPolls % LocateFaultRepeatPolls == 0;
        if (!firstReport && !repeatReport)
            return;

        _logger.LogWarning(
            ex,
            "Session {SessionId}: cannot search for a transcript under {ProjectsRoot} after {Seconds:F0}s — {Reason}. "
            + "Ingestion, working/idle and channel replies are all dead for this session until it clears.",
            _sessionId, projectsRoot, faultPolls * LocatePollInterval.TotalSeconds, reason);

        _events.Publish(
            SessionRunnerEventNames.SessionTranscriptFault,
            new RunnerTranscriptFaultEvent(
                _sessionId,
                TranscriptFaultKinds.TranscriptMissing,
                $"Cannot search for a transcript under {projectsRoot}: {reason}",
                null));
    }

    private void UpdateUnboundReason(CandidateVerdict verdict)
    {
        if (!InputDelivered)
        {
            _unboundReason = "awaiting-input";
            return;
        }

        var firstInput = _firstInputObservedUtc ??= _firstInputUtc ?? UtcNow;
        if (UtcNow - firstInput < _refusalFaultDelay)
        {
            _unboundReason = "locating";
            return;
        }

        _unboundReason = verdict.PostStartCandidates > 0 || verdict.ExactFileHeldBy is not null
            ? "refused"
            : "missing";
    }

    /// <summary>
    /// Candidates exist in this cwd but none of them proved to belong to this session. That is the
    /// SAFE outcome — the alternative is reading a stranger's conversation — but it is never
    /// silent: after <see cref="_refusalFaultDelay"/> of continuous refusal it becomes an incident,
    /// repeated at most every five minutes.
    /// </summary>
    private void MaybeReportRefusal(
        CandidateVerdict verdict,
        ref DateTime? refusingSince,
        ref DateTime? lastRefusalFault,
        ref int refusalRepeat)
    {
        if ((verdict.Refusals.Count == 0 && verdict.ExactFileHeldBy is null)
            || refusingSince is not { } since)
            return;

        var now = UtcNow;
        if (now - since < _refusalFaultDelay)
            return;
        if (lastRefusalFault is { } last && now - last < _refusalFaultRepeat)
            return;

        lastRefusalFault = now;
        var unbound = (now - since).TotalSeconds;
        var repeat = ++refusalRepeat;
        var refusals = OrderRefusals(verdict);
        var missing = verdict.PostStartCandidates == 0
            && verdict.ExactFileHeldBy is null
            && verdict.Refusals.Count > 0
            && verdict.Refusals.All(r => r.IsC3);
        var detail = missing
            ? $"No Claude transcript has been written for this session in the {unbound:F0}s since input was delivered; "
                + $"{verdict.Refusals.Count(r => r.IsC3)} cwd-matched transcript(s) older than the child were refused (C3) "
                + $"({FormatCensus(verdict)})"
            : $"{string.Join("; ", refusals.Take(5).Select(r => r.Detail))} ({FormatCensus(verdict)})";
        _logger.LogWarning(
            "Session {SessionId}: {Fault} in {Cwd} after {Seconds:F0}s "
            + "(report #{Repeat}) — {Detail}. "
            + "Running WITHOUT a transcript rather than binding to a conversation that may not be ours.",
            _sessionId, missing ? "no Claude transcript was written" : "refusing every transcript candidate",
            _cwd, unbound, repeat, detail);

        _events.Publish(
            SessionRunnerEventNames.SessionTranscriptFault,
            new RunnerTranscriptFaultEvent(
                _sessionId,
                missing ? TranscriptFaultKinds.TranscriptMissing : TranscriptFaultKinds.AdoptionRefused,
                detail,
                !missing && refusals.Count == 1 ? refusals[0].Detail : null,
                unbound,
                repeat));
    }

    private static IReadOnlyList<CandidateRefusal> OrderRefusals(CandidateVerdict verdict) =>
        verdict.Refusals
            .OrderBy(r => r.IsC3)
            .ThenByDescending(r => r.LastWriteUtc)
            .ThenBy(r => r.Detail, StringComparer.Ordinal) // ties (one coarse fs tick): by path, not enumeration order
            .ToArray();

    /// <summary>
    /// C2 found nothing at all — not "candidates existed and all were refused", which
    /// <see cref="MaybeReportRefusal"/> already reports. A live child that has been typed at
    /// and still has zero cwd-matching files after <see cref="_refusalFaultDelay"/> is the
    /// CARD-0073 hole (session 10e30ff7): nothing qualifying is the correct bind outcome, but
    /// it used to be invisible. Same delay and repeat cadence as the refusal path, one knob.
    /// </summary>
    private void MaybeReportNoCandidates(
        CandidateVerdict verdict,
        ref DateTime? emptySince,
        ref DateTime? lastRefusalFault,
        ref int refusalRepeat)
    {
        if (!IsEmptyCensus(verdict) || emptySince is not { } since)
            return;

        var now = UtcNow;
        if (now - since < _refusalFaultDelay)
            return;
        if (lastRefusalFault is { } last && now - last < _refusalFaultRepeat)
            return;

        lastRefusalFault = now;
        var unbound = (now - since).TotalSeconds;
        var repeat = ++refusalRepeat;
        var detail =
            $"No cwd-matching transcript candidates after {(now - since).TotalSeconds:F0}s "
            + $"({FormatCensus(verdict)}). Running WITHOUT a transcript.";
        _logger.LogWarning(
            "Session {SessionId}: no cwd-matching transcript candidates in {Cwd} after {Seconds:F0}s "
            + "(report #{Repeat}) — {Census}. "
            + "Running WITHOUT a transcript; ingestion, working/idle and channel replies are dead until one appears.",
            _sessionId, _cwd, unbound, repeat, FormatCensus(verdict));

        _events.Publish(
            SessionRunnerEventNames.SessionTranscriptFault,
            new RunnerTranscriptFaultEvent(
                _sessionId,
                TranscriptFaultKinds.TranscriptMissing,
                detail,
                null,
                unbound,
                repeat));
    }

    // Input must already have been delivered: Claude creates the file lazily, so an untouched
    // composer with an empty projects dir is the normal first-prompt wait, not a fault. Child
    // exit is ReportMissingAfterChildExit's job — do not steal it. Refusals belong to
    // MaybeReportRefusal so the two shapes stay distinguishable.
    private bool IsEmptyCensus(CandidateVerdict verdict) =>
        verdict.Winner is null
        && verdict.Refusals.Count == 0
        && verdict.CwdMatched == 0
        && verdict.ExactFileHeldBy is null
        && InputDelivered
        && _childExitedAtUtc is null;

    private static string FormatCensus(CandidateVerdict verdict)
    {
        var census =
            $"{verdict.FilesUnderRoot} file(s) under the transcript root, "
            + $"{verdict.CwdMatched} cwd-matched, {verdict.Refusals.Count} refused";
        if (verdict.ExactFileHeldBy is { } holder)
            census += $", exact file held by {holder}";
        return census;
    }

    private static string? FormatHolder(Guid? holder) => holder?.ToString("D");

    // The child is dead and nothing ever bound. Only a fault if input was actually delivered: a
    // session that was never typed at legitimately has no transcript to find.
    private void ReportMissingAfterChildExit()
    {
        if (!InputDelivered)
            return;

        _unboundReason = "missing";

        _logger.LogWarning(
            "Session {SessionId}: the child exited without ever producing a transcript we could identify, "
            + "although input was delivered to it. Nothing was ingested for this session.",
            _sessionId);

        _events.Publish(
            SessionRunnerEventNames.SessionTranscriptFault,
            new RunnerTranscriptFaultEvent(
                _sessionId,
                TranscriptFaultKinds.TranscriptMissing,
                "The session's child process exited without producing an identifiable transcript, "
                + "although input had been delivered to it.",
                null));
    }

    /// <summary>
    /// Claude's transcript root is <c>{CLAUDE_CONFIG_DIR}/projects</c>, else <c>~/.claude/projects</c>.
    /// The launch environment is the one the child writes into. Process environment is only the fallback.
    /// </summary>
    public static string ResolveProjectsRoot(IReadOnlyDictionary<string, string>? launchEnv) =>
        NativeSessionHomes.ResolveClaudeProjectsRoot(launchEnv);

    public async ValueTask DisposeAsync()
    {
        try { await _cts.CancelAsync(); } catch (ObjectDisposedException) { }
        if (_loop is not null)
        {
            try { await _loop; }
            catch { /* loop already logged */ }
        }
        _claims?.ReleaseAll(_sessionId);
        _cts.Dispose();
        _fileHash.Dispose();
        _releasedReadDrop?.Dispose();
    }
}
