namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// One row per session, updated in the same commit as each transcript insert. The auto-compact
/// sweep reads this instead of the transcript. Queue housekeeping rows move
/// <see cref="NewestActivityAt"/> only.
/// </summary>
public sealed class SessionCompactionFacts
{
    public Guid AgentSessionId { get; set; }

    /// <summary>Max of <c>Timestamp ?? CreatedAt</c> across every stored row, including queue rows.</summary>
    public DateTime? NewestActivityAt { get; set; }

    /// <summary>Max activity time of a CompactBoundary or a /compact user prompt. The cooldown window is applied at read time.</summary>
    public DateTime? CooldownSignalAt { get; set; }

    /// <summary>Highest sequence folded into this snapshot, including queue rows.</summary>
    public long CoveredThroughSequence { get; set; }

    public long? AdditiveSequence { get; set; }
    public DateTime? AdditiveTimestamp { get; set; }
    public string? AdditiveKind { get; set; }
    public int? AdditiveInputTokens { get; set; }
    public int? AdditiveOutputTokens { get; set; }
    public int? AdditiveCacheReadTokens { get; set; }
    public int? AdditiveCacheCreationTokens { get; set; }
    public string? AdditiveModel { get; set; }
    public bool? AdditiveIsApiError { get; set; }
    public int? AdditiveModelCalls { get; set; }

    public long? TurnSumSequence { get; set; }
    public DateTime? TurnSumTimestamp { get; set; }
    public string? TurnSumKind { get; set; }
    public int? TurnSumInputTokens { get; set; }
    public int? TurnSumOutputTokens { get; set; }
    public int? TurnSumCacheReadTokens { get; set; }
    public int? TurnSumCacheCreationTokens { get; set; }
    public string? TurnSumModel { get; set; }
    public bool? TurnSumIsApiError { get; set; }
    public int? TurnSumModelCalls { get; set; }

    public long? SequenceInvalidatorSequence { get; set; }
    public DateTime? SequenceInvalidatorTimestamp { get; set; }
    public string? SequenceInvalidatorKind { get; set; }
    public bool SequenceInvalidatorIsClear { get; set; }

    public long? TimeInvalidatorSequence { get; set; }
    public DateTime? TimeInvalidatorTimestamp { get; set; }
    public string? TimeInvalidatorKind { get; set; }
    public bool TimeInvalidatorIsClear { get; set; }

    /// <summary>Newest <c>(auto)</c> CompactBoundary by sequence. Warning fidelity only; the bool follows the invalidator.</summary>
    public long? AutoBySequence { get; set; }
    public DateTime? AutoBySequenceAt { get; set; }

    /// <summary>Newest <c>(auto)</c> CompactBoundary by timestamp, then sequence.</summary>
    public long? AutoByTimeSequence { get; set; }
    public DateTime? AutoByTimeAt { get; set; }
}
