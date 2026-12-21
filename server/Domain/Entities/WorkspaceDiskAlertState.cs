using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>One durable threshold latch and at most one pending disk alert per watched volume and severity.</summary>
public sealed class WorkspaceDiskAlertState
{
    public const int RunnerIdMaxLength = 128;
    public const int VolumePathMaxLength = 320;

    public string RunnerId { get; set; } = string.Empty;
    public string VolumePath { get; set; } = string.Empty;
    public AlertSeverity Severity { get; set; }
    public DateTime? LastSampleAt { get; set; }
    public long Version { get; set; }
    public int Thresholds { get; set; }

    // Keep the first crossing identity through settlement until a recovery rearms this severity.
    public Guid? FirstLowAlertId { get; set; }

    // Retain the original payload for diagnosis even if a rolled-back server prunes Alerts.
    public Guid? PendingAlertId { get; set; }
    public DateTime? PendingCreatedAt { get; set; }
    public string? PendingTitle { get; set; }
    public string? PendingDetail { get; set; }
    public string? PendingDedupKey { get; set; }
    public int CoalescedCount { get; set; }
    public int Attempts { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public Guid? ClaimId { get; set; }
    public DateTime? ClaimUntil { get; set; }
}
