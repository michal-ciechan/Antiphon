namespace Antiphon.SessionRunner.Contracts;

public sealed record BuildSlotHistoryEvent(
    DateTimeOffset AtUtc, string Kind, Guid RequestId, Guid? LeaseId, string Label,
    double? WaitSeconds = null, double? HeldSeconds = null)
{
    public string Label { get; } = BuildSlotLabels.Category(Label);
}

public static class BuildSlotLabels
{
    // Older clients used command arguments as labels. Only fixed categories belong in logs and history.
    public static string Category(string? label) => label?.Trim() switch
    {
        "build" or "dotnet build" => "build",
        "test" or "dotnet test" => "test",
        "index" or "regenerate-derived-impact-index" => "index",
        "checkpoint row" => "checkpoint row",
        string value when value.StartsWith("build:", StringComparison.Ordinal) => "build",
        string value when value.StartsWith("CP-", StringComparison.Ordinal) && value.Contains('@') => "checkpoint row",
        _ => "other",
    };
}

public sealed record BuildSlotHostMinute(
    DateTimeOffset AtUtc, double? Load1, double? CpuPercent, long? MemoryAvailableMiB);

public sealed record BuildSlotHistoryPage(
    DateTimeOffset StartedAtUtc, DateTimeOffset RetainedFromUtc, bool EventsTruncated,
    IReadOnlyList<BuildSlotHistoryEvent> Events, IReadOnlyList<BuildSlotHostMinute> Samples,
    long DroppedEvents = 0);
