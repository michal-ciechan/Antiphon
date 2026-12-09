using System.Text;
using System.Text.Json.Serialization;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #197: what a layer entry says about itself: a short <see cref="Name"/>, the <see cref="Reason"/> it exists and a
/// <see cref="Ref"/> (a link to a doc or ticket). Each <c>policyPaths</c> entry (the repo file and a bundle's <c>policy.yaml</c>) may
/// carry one; GitHub #196's risk tiers and #198's approval rationale reuse the shape. It travels with the layer to the effective
/// config view and the Policy tab, the run summary and the approval comment, and the eval and trace records. It describes a layer
/// and never changes one, so it is not part of any policy hash.
/// </summary>
public sealed record ReviewLayerLabel(string? Name = null, string? Reason = null, string? Ref = null)
{
    public const int MaxName = 120;
    public const int MaxReason = 1000;
    public const int MaxRef = 500;

    /// <summary>The label's own keys in a YAML entry.</summary>
    public static readonly IReadOnlyList<string> Keys = ["name", "reason", "ref"];

    /// <summary>
    /// The label in <paramref name="mapping"/>'s <c>name</c>, <c>reason</c> and <c>ref</c> keys; null when it sets none. A value that
    /// is not a scalar, or is longer than its limit, is a <see cref="FormatException"/> naming <paramref name="where"/>.
    /// </summary>
    public static ReviewLayerLabel? Read(YamlMappingNode mapping, string where)
    {
        var label = new ReviewLayerLabel(Text("name", MaxName), Text("reason", MaxReason), Text("ref", MaxRef));
        return label.IsEmpty ? null : label;

        string? Text(string key, int max)
        {
            if (!mapping.Children.TryGetValue(new YamlScalarNode(key), out var node))
                return null;
            if (node is not YamlScalarNode scalar)
                throw new FormatException($"{where}.{key} must be a string.");
            var text = scalar.Value?.Trim();
            if (text is { Length: > 0 } && text.Length > max)
                throw new FormatException($"{where}.{key} is at most {max} characters.");
            return string.IsNullOrEmpty(text) ? null : text;
        }
    }

    [JsonIgnore]
    public bool IsEmpty => Name is null && Reason is null && Ref is null;

    /// <summary>
    /// One sentence for a layer that applied: <c>Path policy 'example-simulator' applied: Majors and Minors are advice (ref)</c>.
    /// <paramref name="fallback"/> names the layer when the label has no name. <paramref name="text"/> escapes the name and reason
    /// (for Markdown) and <paramref name="link"/> renders the ref; both default to the plain text.
    /// </summary>
    public string Applied(string noun, string fallback, Func<string, string>? text = null, Func<string, string>? link = null)
    {
        text ??= static s => s;
        var sentence = new StringBuilder(noun).Append(" '").Append(text(Name ?? fallback)).Append("' applied");
        if (Reason is { } reason)
            sentence.Append(": ").Append(text(reason));
        if (Ref is { } reference)
            sentence.Append(" (").Append((link ?? text)(reference)).Append(')');
        return sentence.ToString();
    }

    /// <summary>The ref as an absolute http(s) link, or null when it is not one (a ticket key, a repo path).</summary>
    public static string? HttpLink(string reference) =>
        Uri.TryCreate(reference, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.AbsoluteUri.Replace("(", "%28", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal)
            : null;
}
