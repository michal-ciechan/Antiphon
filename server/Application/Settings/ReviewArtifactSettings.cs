namespace Antiphon.Server.Application.Settings;

public sealed class ReviewArtifactSettings
{
    public const string Section = "Review:Artifacts";

    public string Store { get; set; } = "File";
    public bool ExcludePullRequestText { get; set; }
    public bool SweepEnabled { get; set; }
    public string? Path { get; set; }
    public int MaxBytes { get; set; } = 1024 * 1024;
    public int RetentionDays { get; set; } = 30;
    public ReviewArtifactS3Settings S3 { get; set; } = new();

    public int EffectiveMaxBytes => Math.Clamp(MaxBytes, 1024, 16 * 1024 * 1024);
    public int EffectiveRetentionDays => Math.Clamp(RetentionDays, 1, 3650);
}

public sealed class ReviewArtifactS3Settings
{
    public string? Bucket { get; set; }
    public string Prefix { get; set; } = "review-artifacts";
    public string Region { get; set; } = "us-east-1";
    public string? ServiceUrl { get; set; }
    public bool ForcePathStyle { get; set; }
    public string? AccessKeyId { get; set; }
    public string? SecretAccessKey { get; set; }
    public string? SessionToken { get; set; }
    public string? ServerSideEncryption { get; set; }
}
