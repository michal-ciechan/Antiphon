namespace Antiphon.Server.Application.Review.Workflows;

/// <summary>CARD-2164: one stored copy of the embedded default a rebased overlay extends.</summary>
public sealed record StoredWorkflowDefault(string Name, string Hash, WorkflowDefinition Graph);

/// <summary>
/// CARD-2164: the instance overlay re-merge. The red witness forwards <see cref="Classify"/> to
/// <see cref="ReviewWorkflowOverlay.Apply"/>, which ignores the old base.
/// </summary>
public static class ReviewWorkflowOverlayReMerge
{
    public static WorkflowOverlayResult Classify(WorkflowDefinition? oldBase, WorkflowDefinition newBase, string overlayYaml) =>
        ReviewWorkflowOverlay.Apply(newBase, overlayYaml);

    /// <summary>The single unscoped default whose hash starts with a 12 to 64 hex prefix, or null when that base is not stored.</summary>
    public static WorkflowDefinition? StoredOldBase(string? prefix, string defaultName, IReadOnlyList<StoredWorkflowDefault> rows)
    {
        if (prefix is not { Length: >= 12 and <= 64 } || !prefix.All(Uri.IsHexDigit))
            return null;
        var matches = rows.Where(row => row.Name == defaultName && row.Hash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0].Graph : null;
    }
}
