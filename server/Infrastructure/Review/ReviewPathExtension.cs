using System.Text.Json;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>Bundled pure operation over repository-relative paths supplied by the caller.</summary>
internal static class ReviewPathExtension
{
    internal const string Name = "path_check";
    internal const string InputSchema = """
        {"type":"object","required":["path"],"properties":{"path":{"type":"string"},"suffix":{"type":"string"}},"additionalProperties":false}
        """;

    internal static bool IsName(string name) => string.Equals(name, Name, StringComparison.OrdinalIgnoreCase);

    internal static ReviewExtensionResult Invoke(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var path = arguments["path"].GetString()!;
        var suffix = arguments.TryGetValue("suffix", out var supplied) ? supplied.GetString()! : ".pem";
        if (path.Length is 0 or > 1024 || path.Any(c => char.IsControl(c) || c is '\\' or ':')
            || path.Split('/').Any(part => part is "" or "." or "..")
            || suffix.Length is < 2 or > 64 || suffix[0] != '.'
            || !suffix.Skip(1).All(char.IsAsciiLetterOrDigit))
            return new("invalid-input");

        ReviewExtensionFinding[] findings = path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? [new("minor", path, 1, "Check whether this file belongs in the repository.", "path_check")]
            : [];
        return new("ok", JsonSerializer.SerializeToElement(
            new ReviewExtensionEvidence(findings, findings.Length == 0 ? "approve" : "needs-human"), JsonSerializerOptions.Web));
    }
}
