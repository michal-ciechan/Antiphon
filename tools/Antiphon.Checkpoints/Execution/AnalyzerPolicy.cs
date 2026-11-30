namespace Antiphon.Checkpoints;

/// <summary>
/// Whether a checkpoint build runs Roslyn analyzers. Inner-loop rows (Code, Debug, Custom and Review) build with
/// <c>RunAnalyzers=false</c> by default: analyzers cost 41 s of a 231 s Antiphon.Tests rebuild
/// (docs/investigations/2026-11-30-dev-loop-speed.md). Source generators still run, so the binaries are the same. A build
/// keeps analyzers when the caller passes <c>--analyzers</c>, names <c>RunAnalyzers</c> itself (its value wins), or selects a
/// Merge or rc-cut final-tree row (<c>CP-merge-subset-*</c>, docs/orchestration-loop.md). The receipt's <c>analyzers</c>
/// field records the outcome, so an analyzer-free receipt cannot pass for a full build. Directory.Build.props is unchanged:
/// a plain <c>dotnet build</c>, including the Merge's one solution compile, still runs them.
/// </summary>
public static class AnalyzerPolicy
{
    public const string Property = "RunAnalyzers";
    public const string Flag = "analyzers";
    public const string MergeRowPrefix = "CP-merge-subset-";
    public const string On = "on";
    public const string Off = "off";

    public static KeyValuePair<string, string> Default => new(Property, "false");

    public static bool IsMergeRow(string id) => id.StartsWith(MergeRowPrefix, StringComparison.Ordinal);

    /// <summary>True when the default applies: no --analyzers, no RunAnalyzers named, no Merge/rc-cut row.</summary>
    public static bool Defaults(IEnumerable<KeyValuePair<string, string>> properties, bool analyzersFlag, IEnumerable<string> rowIds) =>
        !analyzersFlag && !properties.Any(pair => pair.Key.Equals(Property, StringComparison.OrdinalIgnoreCase))
        && !rowIds.Any(IsMergeRow);

    /// <summary>
    /// The run/start verbs: adds RunAnalyzers=false to the manifest's build properties when the default applies to the
    /// selected rows (every row when none are selected). True when the builds run analyzers.
    /// </summary>
    public static bool Apply(CheckpointManifest manifest, bool analyzersFlag, IReadOnlyCollection<string> selectedRows)
    {
        var rows = manifest.Checkpoints.Select(row => row.Id).Where(id => selectedRows.Count == 0 || selectedRows.Contains(id));
        if (Defaults(manifest.Build.Properties, analyzersFlag, rows))
            manifest.Build.Properties[Property] = "false";
        return State(manifest.Build.Properties) == On;
    }

    /// <summary>
    /// "off" when the build skips analyzers, else "on", by the SDK's rule (Microsoft.Managed.Core.targets): RunAnalyzers
    /// false, or RunAnalyzers unset and RunAnalyzersDuringBuild false.
    /// </summary>
    public static string State(IEnumerable<KeyValuePair<string, string>> properties)
    {
        string? Value(string name) => properties.LastOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value?.Trim();
        var run = Value(Property);
        var skip = string.IsNullOrEmpty(run)
            ? string.Equals(Value("RunAnalyzersDuringBuild"), "false", StringComparison.OrdinalIgnoreCase)
            : string.Equals(run, "false", StringComparison.OrdinalIgnoreCase);
        return skip ? Off : On;
    }

    /// <summary>The console line a row or run prints so the operator sees which build it was.</summary>
    public static string Line(string state) => "ANALYZERS " + state
        + (state == Off ? " (inner-loop default: RunAnalyzers=false; --analyzers keeps them)" : "");
}
