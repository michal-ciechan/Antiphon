namespace Antiphon.SessionRunner.Contracts;

public sealed record BuildSlotHistoryEvent(
    DateTimeOffset AtUtc, string Kind, Guid RequestId, Guid? LeaseId, string Label,
    double? WaitSeconds = null, double? HeldSeconds = null);

public sealed record BuildSlotHostMinute(
    DateTimeOffset AtUtc, double? Load1, double? CpuPercent, long? MemoryAvailableMiB,
    double? DiskBusyPercent, string? DiskDevice);

public sealed record BuildSlotHistoryPage(
    DateTimeOffset StartedAtUtc, DateTimeOffset RetainedFromUtc, bool EventsTruncated,
    IReadOnlyList<BuildSlotHistoryEvent> Events, IReadOnlyList<BuildSlotHostMinute> Samples);
