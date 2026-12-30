namespace Antiphon.SessionRunner.Contracts;

public sealed record BuildSlotHistoryEvent(
    DateTimeOffset AtUtc, string Kind, Guid RequestId, Guid? LeaseId, string Label,
    double? WaitSeconds = null, double? HeldSeconds = null)
{
    // The same boundary protects broker storage and CLI deserialization from older brokers.
    public string Label { get; } = Label switch
    {
        "build" or "dotnet build" => "build",
        "test" or "dotnet test" => "test",
        "index" or "regenerate-derived-impact-index" => "index",
        "checkpoint row" => "checkpoint row",
        _ when Label?.StartsWith("build:", StringComparison.Ordinal) == true => "build",
        _ when Label?.StartsWith("CP-", StringComparison.Ordinal) == true && Label.Contains('@') => "checkpoint row",
        _ => "other",
    };
}

public sealed record BuildSlotHostMinute(
    DateTimeOffset AtUtc, double? Load1, double? CpuPercent, long? MemoryAvailableMiB,
    double? DiskBusyPercent, string? DiskDevice);

public sealed record BuildSlotHistoryPage(
    DateTimeOffset StartedAtUtc, DateTimeOffset RetainedFromUtc, bool EventsTruncated,
    IReadOnlyList<BuildSlotHistoryEvent> Events, IReadOnlyList<BuildSlotHostMinute> Samples,
    long DroppedEvents = 0);
