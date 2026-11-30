namespace Antiphon.Checkpoints;

/// <summary>Whether a checkpoint build runs Roslyn analyzers (stub; behaviour follows).</summary>
public static class AnalyzerPolicy
{
    public const string Property = "RunAnalyzers";
    public const string Flag = "analyzers";
    public const string MergeRowPrefix = "CP-merge-subset-";

    public static bool Apply(CheckpointManifest manifest, bool analyzersFlag, IReadOnlyCollection<string> selectedRows) => true;

    public static string State(IEnumerable<KeyValuePair<string, string>> properties) => "on";
}
