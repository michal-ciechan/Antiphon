using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

internal sealed record NativeArmReceiptBinding(Guid SessionId, DateTime AcceptedStartedAt, Guid RuntimeEpoch,
    RunnerAutomaticArmInput Claim, string NativeFileIdentity);

internal sealed record NativeArmReceipt(NativeArmReceiptBinding Binding, long CommandOrdinal, long StdoutOrdinal);

internal sealed record NativeArmTranscriptObservation(Guid SessionId, long RawOrdinal,
    NativeArmReceipt? Receipt, RunnerTranscriptReadiness Readiness);

/// <summary>
/// What <c>RunnerSession</c> needs from a transcript tailer, whatever the format: Claude's per-cwd
/// JSONL (<see cref="TranscriptTailer"/>, discovery + adoption rules), Grok's deterministic ACP
/// <c>updates.jsonl</c> (<see cref="GrokTranscriptTailer"/>, no discovery), or Codex's rollout
/// JSONL (<see cref="CodexTranscriptTailer"/>, discovery under the same CARD-0006 rules as Claude
/// because Codex honours no session-id flag). All publish <c>SessionTranscript</c> events on the
/// shared hub; everything downstream is format-agnostic.
/// </summary>
internal interface ITranscriptTailer : IAsyncDisposable
{
    void Start();

    /// <summary>The child process is gone — stop looking for/reading the transcript after a settle window.</summary>
    void NotifyChildExited();

    /// <summary>
    /// CARD-0181: this session's claim on <paramref name="path"/> was displaced by the file's
    /// namesake. If we were tailing it, drop it and resume discovery; if we were not yet bound,
    /// the registry already refuses the path from here on.
    /// </summary>
    void NotifyClaimRevoked(string path, Guid newOwner);

    /// <summary>Full ordered snapshot of everything parsed so far (for catch-up after a missed stream).</summary>
    RunnerTranscriptDto Snapshot();

    /// <summary>The last ingested sequence, without reading or copying transcript rows.</summary>
    long LastSequence { get; }

    /// <summary>Read receipt metadata, optionally pinning the arm and floor on a matching Ready file.</summary>
    NativeArmTranscriptObservation? ObserveNativeArmTranscript(NativeArmReceiptBinding? enterBinding = null) => null;

    /// <summary>
    /// CARD-1764. <see cref="Snapshot"/> with only the entries after <paramref name="since"/>; the
    /// rest of the body is the same observation. The production tailers take it under their lock.
    /// </summary>
    RunnerTranscriptDto SnapshotAfter(long since)
    {
        var full = Snapshot();
        return full with { Entries = TranscriptEntries.After(full.Entries, since) };
    }

    /// <summary>Copies only the bounded page and observes its stream end under the same lock.</summary>
    RunnerTranscriptDto SnapshotPage(long since, TranscriptPageFormat format);

    /// <summary>
    /// <see cref="TranscriptWorkingState.Classify"/> over <see cref="Snapshot"/>'s entries. A tailer
    /// that folds it per entry overrides this so callers polling it skip the snapshot copy (CARD-1624).
    /// </summary>
    TranscriptWorkingState.WorkingVerdict WorkingVerdict => TranscriptWorkingState.Classify(Snapshot().Entries);

    /// <summary>Fresh bounded read of the bound native file, without publishing or advancing ingestion.</summary>
    Task<TerminalTranscriptObservation> ObserveTerminalSeatAsync(CancellationToken ct) =>
        Task.FromResult(new TerminalTranscriptObservation(
            TerminalTranscriptReadStatus.Unavailable, TerminalTranscriptVerdict.Unknown));

    /// <summary>
    /// CARD-0079 read-to-end of the bound file. Non-Claude tailers cannot certify silence.
    /// </summary>
    Task<CompactionTailObservation> ObserveCompactionSilenceAsync(CancellationToken ct) =>
        Task.FromResult(CompactionTailObservation.Unsupported());

    /// <summary>The transcript currently being tailed, or null while unbound.</summary>
    string? BoundTranscriptPath { get; }

    /// <summary>Opaque current native file/conversation identity; unsupported tailers return null.</summary>
    string? NativeBindingIdentity => null;

    /// <summary>
    /// How the current bind was made (<see cref="TranscriptBindMethods"/>), or null while unbound.
    /// CARD-0180 S4 / CARD-0181: Exact vs Heuristic is derived at claim time; this is the
    /// tailer's own bind method (<c>exact</c>/<c>sidecar</c>/<c>discovery</c>/<c>fork</c>/
    /// <c>deterministic</c>).
    /// </summary>
    string? BindHow { get; }

    /// <summary>
    /// CARD-0190: why no transcript is currently bound. Null once bound and for deterministic
    /// tailers; otherwise one of awaiting-input, locating, refused, or missing.
    /// </summary>
    string? UnboundReason { get; }
}
