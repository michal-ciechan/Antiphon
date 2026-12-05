namespace Antiphon.SessionRunner.Contracts;

/// <summary>The shared admission threshold and machine-readable refusal.</summary>
public sealed record RunnerDiskFloor(string RunnerId, long FreeBytes, int FloorGiB)
{
    public const string Code = "disk_floor_below";
    public const int EmergencyGiB = 2;
    public const long BytesPerGiB = 1L << 30;

    public string Detail => FormattableString.Invariant(
        $"{Code}: runner={RunnerId} free={FreeBytes / BytesPerGiB} floor={FloorGiB}");

    public static bool IsBelow(long freeBytes, long totalBytes, int floorGiB) =>
        floorGiB > 0 && totalBytes > 0 && freeBytes >= 0 && freeBytes <= totalBytes
        && freeBytes < floorGiB * BytesPerGiB;
}
