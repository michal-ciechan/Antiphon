namespace Antiphon.Checkpoints;

// TUnit puts the skip reason in Output/DebugTrace. Only the final, single gate suffix counts.
internal static class PlatformSkip
{
    private const string Prefix = "Skipped: ";
    private const string Marker = " [requires:";
    private const string Linux = " [requires:linux]";
    private const string Windows = " [requires:windows]";

    internal static bool IsMarked(string? trace) => trace?.Contains(Marker, StringComparison.Ordinal) == true;

    internal static int Minimum(int minimum, int otherHost) => Math.Max(1, minimum - otherHost);

    internal static int Count(TrxParseResult trx, bool windows) => trx.Skipped > 0
        ? Math.Min(trx.Skipped, trx.Results.Count(result => ForOtherHost(result.SkipTrace, windows))) : 0;

    internal static bool ForOtherHost(string? trace, bool windows)
    {
        var suffix = windows ? Linux : Windows;
        return trace != null && trace.StartsWith(Prefix, StringComparison.Ordinal)
            && trace.Length > Prefix.Length + suffix.Length
            && trace.EndsWith(suffix, StringComparison.Ordinal)
            && trace.IndexOf(Marker, StringComparison.Ordinal) == trace.Length - suffix.Length;
    }
}
