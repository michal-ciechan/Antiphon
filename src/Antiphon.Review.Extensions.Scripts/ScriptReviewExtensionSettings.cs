namespace Antiphon.Review.Extensions.Scripts;

public sealed class ScriptReviewExtensionSettings
{
    public string[] ScriptAllowedExecutables { get; set; } = [];
    public string[] ScriptEnvironmentAllowlist { get; set; } = [];
    public Dictionary<string, ReviewScriptSettings> Extensions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ReviewScriptSettings
{
    public string? Executable { get; set; }
    public string[] Arguments { get; set; } = [];
    public string? TimeoutSeconds { get; set; }
}
