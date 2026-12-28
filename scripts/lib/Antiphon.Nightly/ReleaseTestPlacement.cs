#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Antiphon.Nightly;

internal sealed record PlacementMethod(string Name, int Cases, bool LinuxOnly = false, bool WindowsOnly = false);

internal sealed record PlacementClass(string Name, PlacementMethod[] Methods, string? WindowsSignal = null);

internal sealed record PlacementRow(string Suite, string Class, string Platform, string Reason, int Cases,
    string? WindowsSignal, bool Compiled, double? KnownMinutes, double? PricedMinutes);

internal static class ReleaseTestPlacement
{
    internal static PlacementRow Place(string suite, PlacementClass test, ProfileExclusion[] exclusions,
        bool inRelease, bool compiled, bool linuxPassed, double? knownMinutes = null, double? pricedMinutes = null)
    {
        return new PlacementRow(suite, test.Name, "windows", "unclear", test.Methods.Sum(method => method.Cases),
            test.WindowsSignal, compiled, knownMinutes, pricedMinutes);
    }
}
