namespace Antiphon.Server.Application.Settings;

/// <summary>The optional passing-eval requirement for review configuration activation.</summary>
public sealed class ReviewActivationEvalSettings
{
    public const string SectionName = "Review:ActivationEval";
    public const string PolicySource = "activation-policy";
    public const string ChecksSource = "activation-checks";
    public const string OverlaySource = "activation-overlay";

    public bool Enabled { get; set; }

    public string? Suite { get; set; }

    public IReadOnlyList<string> Problems() =>
        Suite is { } suite && (!ReviewLayerSettings.IsFacetName(suite) || !char.IsAsciiLetterOrDigit(suite[0]))
            ? [$"{SectionName}:Suite must be an eval suite folder name."]
            : [];
}
