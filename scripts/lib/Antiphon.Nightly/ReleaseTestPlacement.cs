#nullable enable
using System;
using System.Linq;

namespace Antiphon.Nightly;

internal sealed record PlacementMethod(string Name, int Cases, bool LinuxOnly = false, bool WindowsOnly = false);

internal sealed record PlacementClass(string Name, PlacementMethod[] Methods, string? WindowsSignal = null, bool HasSource = true);

internal sealed record PlacementRow(string Suite, string Class, string Platform, string Reason, int Cases,
    int ReleaseCases, string? WindowsSignal, bool Compiled, bool NeedsLinuxProof, double? KnownMinutes, double? PricedMinutes);

internal static class ReleaseTestPlacement
{
    internal static bool WindowsSuite(string suite) => suite is "session-runner" or "pty-host" or "agents-pty"
        or "desktop" or "herdr" or "tui" or "operator-cli" or "antiphon-scripts" or "scripts";

    internal static PlacementRow Place(string suite, PlacementClass test, ProfileExclusion[] exclusions,
        bool inRelease, bool compiled, bool linuxPassed, double? knownMinutes = null, double? pricedMinutes = null)
    {
        var shortName = NightlyClassNames.Simple(test.Name);
        var policy = exclusions.Where(row => Same(row.Class, test.Name) || Same(row.Class, shortName)).ToArray();
        var cases = test.Methods.Sum(method => method.Cases);
        var eligible = 0;
        var linuxOnly = 0;
        var windowsOnly = 0;
        string? linuxReason = null;
        string? windowsReason = null;

        foreach (var method in test.Methods)
        {
            var rows = policy.Where(row => row.Methods.Length == 0 || row.Methods.Contains(method.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (rows.Any(row => row.Platform is null))
                continue;
            var excludeWindows = rows.FirstOrDefault(row => row.Platform == "windows");
            var excludeLinux = rows.FirstOrDefault(row => row.Platform == "linux");
            var needsLinux = method.LinuxOnly || excludeWindows != null;
            var needsWindows = method.WindowsOnly || excludeLinux != null;
            if (needsLinux && needsWindows)
                continue;
            eligible += method.Cases;
            if (needsLinux)
            {
                linuxOnly += method.Cases;
                linuxReason ??= method.LinuxOnly ? "[NativeLinuxOnly]" : $"RC policy excludes Windows. {excludeWindows!.Reason}";
            }
            if (needsWindows)
            {
                windowsOnly += method.Cases;
                windowsReason ??= method.WindowsOnly ? "[WindowsOnly]" : $"RC policy excludes Linux. {excludeLinux!.Reason}";
            }
        }

        PlacementRow Row(string platform, string reason, bool needsProof = false) =>
            new(suite, test.Name, platform, reason.TrimEnd(), cases, inRelease ? eligible : 0,
                test.WindowsSignal, compiled, needsProof, knownMinutes, pricedMinutes);

        if (!inRelease)
            return Row("none", "suite outside the RC profile");
        if (eligible == 0)
            return Row("none", "excluded by RC policy or conflicting platform markers");
        if (linuxOnly == eligible)
            return Row("linux", linuxReason!);
        if (linuxOnly != 0)
            return Row("windows", "mixed platform requirements; split required for the Linux-only cases");
        if (windowsOnly != 0)
            return Row("windows", windowsReason!);
        if (WindowsSuite(suite))
            return Row("windows", "Windows suite");
        if (test.WindowsSignal != null)
            return Row("windows", test.WindowsSignal);
        if (!test.HasSource)
            return Row("windows", "test source unavailable");
        if (compiled && linuxPassed)
            return Row("either", "no Windows signal; all compiled release cases passed on Linux");
        return Row("windows", compiled ? "no Windows signal; complete Linux pass evidence unavailable"
            : "no Windows signal; compiled discovery and Linux pass evidence required", needsProof: true);
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
