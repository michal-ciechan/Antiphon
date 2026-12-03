namespace Antiphon.Server.Application.Settings;

public sealed class ReviewArtifactSettings
{
    public const string Section = "Review:Artifacts";

    public string? Path { get; set; }
    public int MaxBytes { get; set; } = 1024 * 1024;
    public int RetentionDays { get; set; } = 30;
}
