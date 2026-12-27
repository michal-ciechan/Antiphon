#nullable enable
using System;

namespace Antiphon;

// The TUnit DebugTrace contract shared by the checkpoint and nightly readers.
internal static class PlatformSkip
{
    private const string Prefix = "Skipped: ";
    private const string Marker = " [requires:";
    private const string Linux = " [requires:linux]";
    private const string Windows = " [requires:windows]";

    internal static bool IsMarked(string? trace) => trace?.Contains(Marker, StringComparison.Ordinal) == true;

    internal static bool ForOtherHost(string? trace, bool windows)
    {
        var suffix = windows ? Linux : Windows;
        return trace != null && trace.StartsWith(Prefix, StringComparison.Ordinal)
            && trace.Length > Prefix.Length + suffix.Length
            && trace.EndsWith(suffix, StringComparison.Ordinal)
            && trace.IndexOf(Marker, StringComparison.Ordinal) == trace.Length - suffix.Length;
    }

    // The release roster still requires the exact identity and reason. Only the gate's suffix is optional.
    internal static bool MatchesRoster(string trace, string reason, string platform, string reasonClass)
    {
        var expected = Prefix + reason;
        return trace == expected || (reasonClass == "platform" && platform is "windows" or "linux"
            && trace == expected + (platform == "windows" ? Linux : Windows));
    }
}
