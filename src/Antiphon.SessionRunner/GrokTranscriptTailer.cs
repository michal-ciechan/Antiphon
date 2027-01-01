using System.Text;
using Antiphon.Agents.Pty;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Tails a Grok Build session's ACP update stream
/// (<c>GROK_HOME/sessions/&lt;url-enc-cwd&gt;/&lt;session-id&gt;/updates.jsonl</c>), normalizes each
/// appended row via <see cref="GrokTranscriptNormalizer"/>, and publishes the parts on the
/// session-runner event hub — the Grok counterpart of <see cref="TranscriptTailer"/> (CARD-0080 S2).
///
/// Deliberately WITHOUT the Claude tailer's discovery, claim-registry, fork-follow and adoption
/// machinery: grok honours <c>--session-id</c> (measured 1.0.5), so the path is known before launch
/// and the CARD-0006 hazard class — heuristically binding a stranger's conversation — cannot arise.
/// The only file this tailer will ever read is the one whose directory name IS this session's id.
///
/// Measured facts the read loop leans on (CARD-0080 S1):
/// <list type="bullet">
/// <item>The file is created LAZILY at the first submit (~1.1s after Enter), so "missing" is the
/// normal state for as long as nobody types; only a child that exits after input was delivered
/// without the file ever appearing is a fault.</item>
/// <item>Grok holds <c>updates.jsonl</c> (plus a <c>.lock</c>) open for the whole session — reads
/// must share write/delete access.</item>
/// <item>Rows are line-buffered and flushed per update (turn_completed ~90ms after the screen's
/// done line) — no Claude-style 45s flush stall to design around.</item>
/// </list>
///
/// Reading always restarts at offset 0 on a re-tail, exactly like the Claude tailer: sequences are
/// deterministic per file content, so consumers de-duplicate on (SessionId, Uuid/Sequence).
/// </summary>
internal sealed class GrokTranscriptTailer : ITranscriptTailer
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(300);
    // A dead child appends no more rows; give the last line-buffered flush a moment, then stop.
    private static readonly TimeSpan ChildExitSettle = TimeSpan.FromSeconds(3);
    private const int MaxReadChunkBytes = 1 << 20; // 1 MiB per poll

    private readonly Guid _sessionId;
    private readonly string _updatesPath;
    private readonly SessionRunnerEventHub _events;
    private readonly ILogger _logger;
    private readonly TimeSpan _pollInterval;
    private readonly SessionInputLog? _inputLog;
    private readonly GrokTranscriptNormalizer _normalizer = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<RunnerTranscriptEvent> _entries = new();
    private Task? _loop;
    private long _seq;
    private DateTime? _childExitedAtUtc;
    private readonly TerminalTranscriptCompletion _completion = new();
    // File length at the first poll that sees updates.jsonl. A line whose newline is at or
    // before that offset was already on disk, so a re-tail does not log its retries.
    private long _replayThrough = -1;

    public GrokTranscriptTailer(
        Guid sessionId,
        string updatesPath,
        SessionRunnerEventHub events,
        ILogger logger,
        TimeSpan? pollInterval = null,
        SessionInputLog? inputLog = null)
    {
        _sessionId = sessionId;
        _updatesPath = updatesPath;
        _events = events;
        _logger = logger;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _inputLog = inputLog;
    }

    /// <summary>The (deterministic) file this tailer reads — for the sidecar and diagnostics.</summary>
    public string UpdatesPath => _updatesPath;

    /// <inheritdoc />
    public string? BoundTranscriptPath { get; private set; }

    /// <inheritdoc />
    public string? BindHow { get; private set; }

    /// <inheritdoc />
    public string? UnboundReason => null;

    /// <summary>
    /// Where grok will write this session's update stream:
    /// <c>{GROK_HOME}/sessions/{Uri.EscapeDataString(full-cwd)}/{sessionId:D}/updates.jsonl</c>
    /// (verified layout, grok 1.0.5). GROK_HOME resolves from the launch env first — that is the
    /// environment the CHILD actually sees — then this process's own, then <c>~/.grok</c>.
    /// </summary>
    public static string ResolveUpdatesPath(
        IReadOnlyDictionary<string, string>? launchEnv, string cwd, Guid sessionId)
    {
        string? grokHome = null;
        launchEnv?.TryGetValue("GROK_HOME", out grokHome);
        if (string.IsNullOrWhiteSpace(grokHome))
            grokHome = Environment.GetEnvironmentVariable("GROK_HOME");
        if (string.IsNullOrWhiteSpace(grokHome))
            grokHome = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");

        return Path.Combine(
            grokHome,
            "sessions",
            Uri.EscapeDataString(Path.GetFullPath(cwd)),
            sessionId.ToString("D"),
            "updates.jsonl");
    }

    /// <summary>
    /// CARD-0213 test seam: pin <see cref="ResolveGrokHome"/> for this async context without
    /// mutating process-wide <c>GROK_HOME</c> (other suites run in parallel). Lives in
    /// <see cref="NativeSessionHomes"/> (Herdr extraction slice 8) so the Herdr pane child reads the same pin.
    /// </summary>
    internal static IDisposable OverrideGrokHome(string home) => NativeSessionHomes.OverrideGrokHome(home);

    /// <summary>
    /// CARD-0213: <c>GROK_HOME</c> from the launch env, else this process, else <c>~/.grok</c>.
    /// </summary>
    public static string ResolveGrokHome(IReadOnlyDictionary<string, string>? launchEnv = null) =>
        NativeSessionHomes.ResolveGrokHome(launchEnv);

    /// <summary>
    /// CARD-0213 / CARD-0383: locate <c>{GROK_HOME}/sessions/*/{id:D}/</c> by GUID match.
    /// Forwards to <see cref="GrokNativeSessionStore.TryLocateSessionDirectory"/> so the server
    /// and the runner share one on-disk existence check.
    /// </summary>
    public static string? TryLocateSessionDirectory(string grokHome, Guid nativeId) =>
        NativeSessionHomes.TryLocateGrokSessionDirectory(grokHome, nativeId);

    /// <summary>URL-encoded cwd folder that is the parent of a located session directory.</summary>
    public static string? EncodedCwdOf(string sessionDirectory) => NativeSessionHomes.EncodedCwdOf(sessionDirectory);

    public void Start() => _loop = Task.Run(() => RunAsync(_cts.Token));

    public void NotifyChildExited() => _childExitedAtUtc ??= DateTime.UtcNow;

    public void NotifyClaimRevoked(string path, Guid newOwner)
    {
        // Grok holds no claims — its path is deterministic from --session-id.
    }

    public RunnerTranscriptDto Snapshot() => SnapshotAfter(0);

    public RunnerTranscriptDto SnapshotAfter(long since) => ReadSnapshot(since, paged: false);

    public RunnerTranscriptDto SnapshotPage(long since, TranscriptPageFormat format) =>
        ReadSnapshot(since, paged: true, format: format);

    private RunnerTranscriptDto ReadSnapshot(long since, bool paged, TranscriptPageFormat format = default)
    {
        lock (_gate)
        {
            var metadata = new RunnerTranscriptDto(_sessionId, [], _seq, _completion.IsComplete);
            return paged ? TranscriptEntries.Page(metadata, _entries, since, format)
                : metadata with { Entries = TranscriptEntries.After(_entries, since) };
        }
    }

    internal TerminalSeatReleaseObservation TerminalObservation { get; } = new();

    public Task<TerminalTranscriptObservation> ObserveTerminalSeatAsync(CancellationToken ct)
    {
        // Terminal scans call Normalize, which drops the retry observation. Only the live tail
        // logs GrokRetryObserved, and only for a line that arrived after the first poll.
        var normalizer = new GrokTranscriptNormalizer();
        return TerminalObservation.ObserveAsync(
            () => BoundTranscriptPath is { } path
                ? (path, $"{path}|{BindHow}") : null,
            normalizer.Normalize, normalizer.FlushPending, ct);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            _logger.LogInformation(
                "Tailing Grok updates {Path} for session {SessionId} (deterministic path; created lazily at first submit)",
                _updatesPath, _sessionId);

            long offset = 0;
            var pending = new List<byte>();
            var everExisted = false;

            while (!ct.IsCancellationRequested)
            {
                if (TerminalObservation.BeforePoll is { } beforePoll)
                    await beforePoll(ct);
                await TerminalObservation.ReadGate.WaitAsync(ct);
                try
                {
                    try
                    {
                        var info = new FileInfo(_updatesPath);
                        if (info.Exists)
                        {
                            everExisted = true;
                            if (BoundTranscriptPath is null)
                            {
                                TerminalObservation.Bind(_updatesPath);
                                BoundTranscriptPath = _updatesPath;
                                BindHow = TranscriptBindMethods.Deterministic;
                            }
                            if (_replayThrough < 0)
                                _replayThrough = info.Length;
                            if (info.Length > offset)
                            {
                                byte[] buffer;
                                int read;
                                // Grok keeps the file open for the session's lifetime; share everything.
                                await using (var fs = new FileStream(
                                    _updatesPath, FileMode.Open, FileAccess.Read,
                                    FileShare.ReadWrite | FileShare.Delete))
                                {
                                    fs.Seek(offset, SeekOrigin.Begin);
                                    var len = (int)Math.Min(info.Length - offset, MaxReadChunkBytes);
                                    buffer = new byte[len];
                                    read = await fs.ReadAsync(buffer.AsMemory(0, len), ct);
                                }

                                if (read > 0)
                                {
                                    offset += read;
                                    TerminalObservation.RecordConsumed(offset);
                                    pending.AddRange(read == buffer.Length ? buffer : buffer[..read]);
                                    ProcessPending(pending, offset);
                                }
                            }
                        }
                    }
                    catch (IOException)
                    {
                        // Mid-write / transiently locked — retry on the next poll.
                    }

                    lock (_gate)
                    {
                        if (_completion.Observe(_updatesPath, offset, pending.Count, _childExitedAtUtc, ChildExitSettle,
                            TerminalObservation.IsCurrentFile(_updatesPath)))
                        {
                            // Chunks whose turn_completed never arrived (child died mid-turn) are emitted
                            // rather than lost; no TurnEnd is synthesized — the relaunch path's
                            // SessionRestartBoundary is what ends a turn the process abandoned.
                            Publish(_normalizer.FlushPending());
                            if (!everExisted)
                                ReportMissingAfterChildExit();
                            return;
                        }
                    }

                }
                finally { TerminalObservation.ReadGate.Release(); }

                await Task.Delay(_pollInterval, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Grok transcript tailer failed for session {SessionId}", _sessionId);
        }
    }

    // Split the accumulated bytes on '\n' (never part of a UTF-8 multi-byte sequence), normalize
    // each complete line, and keep the trailing partial line for the next read — a half-written
    // row while grok appends is normal, not an error.
    private void ProcessPending(List<byte> pending, long fileOffset)
    {
        var start = 0;
        for (var i = 0; i < pending.Count; i++)
        {
            if (pending[i] != (byte)'\n')
                continue;

            var count = i - start;
            if (count > 0)
            {
                var lineEnd = fileOffset - pending.Count + (i + 1);
                var line = Encoding.UTF8.GetString(pending.GetRange(start, count).ToArray()).TrimEnd('\r');
                EmitLine(line, lineEnd);
            }
            start = i + 1;
        }

        if (start > 0)
            pending.RemoveRange(0, start);
    }

    private void EmitLine(string line, long lineEnd)
    {
        _completion.ObserveLine(line);
        GrokParseResult parsed;
        try { parsed = _normalizer.Parse(line); }
        catch (Exception ex)
        {
            _completion.ParseFailed();
            _logger.LogDebug(ex, "Failed to normalize Grok update row for session {SessionId}", _sessionId);
            return;
        }

        if (parsed.Retry is { } retry && lineEnd > _replayThrough)
            LogRetry(retry);
        Publish(parsed.Parts);
    }

    private void LogRetry(GrokRetryObservation retry)
    {
        if (retry.Attempt is int attempt)
        {
            _logger.LogInformation(
                "GrokRetryObserved session {SessionId} attempt {Attempt} kind {Kind}",
                _sessionId, attempt, retry.Kind);
        }
        else
        {
            _logger.LogInformation(
                "GrokRetryObserved session {SessionId} kind {Kind}",
                _sessionId, retry.Kind);
        }
    }

    private void Publish(IReadOnlyList<TranscriptPart> parts)
    {
        foreach (var p in parts)
        {
            RunnerTranscriptEvent evt;
            lock (_gate)
            {
                evt = new RunnerTranscriptEvent(
                    _sessionId, ++_seq, p.Kind, p.Uuid, p.ParentUuid, p.Timestamp,
                    p.Role, p.Text, p.ToolName, p.ToolInput, p.ToolUseId, p.ToolIsError, p.StopReason,
                    p.ApiCallId, p.InputTokens, p.OutputTokens, p.CacheReadTokens, p.CacheCreationTokens,
                    p.IsApiError, p.ApiErrorClass, p.ApiErrorStatus, p.Model, p.ModelCalls,
                    p.ApiErrorTimeZoneId);
                _entries.Add(evt);
            }
            _events.Publish(SessionRunnerEventNames.SessionTranscript, evt);
        }
    }

    // Same rule as the Claude tailer: only a fault if input was actually delivered — a session
    // nobody typed at legitimately never creates the file (lazy creation at first submit).
    private void ReportMissingAfterChildExit()
    {
        if (_inputLog is null || _inputLog.IsEmpty)
            return;

        _logger.LogWarning(
            "Session {SessionId}: the child exited without ever creating {Path}, although input was "
            + "delivered to it. Nothing was ingested for this session.",
            _sessionId, _updatesPath);

        _events.Publish(
            SessionRunnerEventNames.SessionTranscriptFault,
            new RunnerTranscriptFaultEvent(
                _sessionId,
                TranscriptFaultKinds.TranscriptMissing,
                $"The session's child process exited without creating its Grok update stream at {_updatesPath}, "
                + "although input had been delivered to it.",
                _updatesPath));
    }

    public async ValueTask DisposeAsync()
    {
        try { await _cts.CancelAsync(); } catch (ObjectDisposedException) { }
        if (_loop is not null)
        {
            try { await _loop; }
            catch { /* loop already logged */ }
        }
        _cts.Dispose();
    }
}
