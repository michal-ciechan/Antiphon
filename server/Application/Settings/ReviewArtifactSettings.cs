using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

public sealed class ReviewArtifactSettings
{
    public const string SectionName = "Review:Artifacts";
    public const string Section = SectionName;

    public string Store { get; set; } = "File";
    public bool ExcludePullRequestText { get; set; }
    public bool SweepEnabled { get; set; }
    public string? Path { get; set; }
    public int MaxBytes { get; set; } = 1024 * 1024;
    public int RetentionDays { get; set; } = 30;

    /// <summary>
    /// GitHub #134: the most the store may hold, in bytes as stored (compressed). Above it the pruner deletes the
    /// oldest finished runs first until the store is back under the cap. 0 (the default): no cap.
    /// </summary>
    public long MaxTotalBytes { get; set; }

    /// <summary>GitHub #134: the status reports <c>lowSpace</c> when the store's volume has less free space than this. Default 1 GiB.</summary>
    public long LowSpaceFreeBytes { get; set; } = 1024L * 1024 * 1024;

    /// <summary>GitHub #134: the run-aware background pruner.</summary>
    public ReviewArtifactPruneSettings Prune { get; set; } = new();

    public ReviewArtifactS3Settings S3 { get; set; } = new();

    public int EffectiveMaxBytes => Math.Clamp(MaxBytes, 1024, 16 * 1024 * 1024);
    public int EffectiveRetentionDays => Math.Clamp(RetentionDays, 1, 3650);

    /// <summary>GitHub #134: an explicit <c>Prune:Enabled</c> wins; unset, the pruner runs when <c>Path</c> is set.</summary>
    public bool PruneEnabled => Prune.Enabled ?? !string.IsNullOrWhiteSpace(Path);
}

/// <summary>GitHub #134: <c>Review:Artifacts:Prune</c>.</summary>
public sealed class ReviewArtifactPruneSettings
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxInterval = TimeSpan.FromDays(7);

    /// <summary>Null (the default): on when <c>Review:Artifacts:Path</c> is set.</summary>
    public bool? Enabled { get; set; }

    /// <summary>Time between background prunes; the first runs at startup. Default one hour.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);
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

/// <summary>GitHub #134: a bad prune interval, size cap or low-space threshold stops startup with its key.</summary>
public sealed class ReviewArtifactSettingsValidator : IValidateOptions<ReviewArtifactSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewArtifactSettings options)
    {
        var problems = new List<string>();
        if (options.MaxTotalBytes < 0)
            problems.Add($"{ReviewArtifactSettings.Section}:MaxTotalBytes must be 0 (no cap) or more.");
        if (options.LowSpaceFreeBytes < 0)
            problems.Add($"{ReviewArtifactSettings.Section}:LowSpaceFreeBytes must be 0 or more.");
        var interval = options.Prune.Interval;
        if (interval < ReviewArtifactPruneSettings.MinInterval || interval > ReviewArtifactPruneSettings.MaxInterval)
            problems.Add($"{ReviewArtifactSettings.Section}:Prune:Interval must be between 00:01:00 and 7.00:00:00 (got '{interval}').");
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
