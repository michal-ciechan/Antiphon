namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #330: a reviewer answer the CLI returned, saved as soon as it is in (before the call's transcripts and records are written), so
/// that a restart before the walk takes it does not run, and pay for, the reviewer again. Keyed by the call's handle, which the reviewer
/// node keeps across passes; a poll that finds the handle gone from memory reads the answer here. Rows go with their run, and rows older
/// than a week are pruned when a new answer is saved.
/// </summary>
public sealed class ReviewAgentAnswer
{
    /// <summary>The call's handle (<c>cli:</c> and a GUID).</summary>
    public string Handle { get; set; } = "";
    public Guid RunId { get; set; }
    public Guid? NodeExecutionId { get; set; }
    public string GroupKey { get; set; } = "";

    /// <summary>The answer text (a capped call's partial output).</summary>
    public string Text { get; set; } = "";

    /// <summary>The call's usage (<c>ReviewAgentUsage</c>) as JSON.</summary>
    public string UsageJson { get; set; } = "";

    /// <summary>The cap that stopped the call (<c>ReviewCallCap</c>) as JSON; null for a call that finished.</summary>
    public string? CapJson { get; set; }
    public DateTime CreatedAt { get; set; }
}
