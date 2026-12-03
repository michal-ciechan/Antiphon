namespace Antiphon.Review.Extensions.Mcp;

public sealed class McpReviewExtensionSettings
{
    public string[] McpAllowedHosts { get; set; } = [];
    public Dictionary<string, string> McpServers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, McpReviewToolSettings> Extensions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class McpReviewToolSettings
{
    public string? Server { get; set; }
    public string? Tool { get; set; }
    public string? TimeoutSeconds { get; set; }
}
