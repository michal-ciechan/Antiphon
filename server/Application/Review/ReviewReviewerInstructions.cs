using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

/// <summary>The reviewer instructions in force for a run: the section added to every pack, its layers and their hash (GitHub #72).</summary>
public sealed record ReviewerInstructions(string Section, IReadOnlyList<string> Layers, string? Hash)
{
    public static readonly ReviewerInstructions None = new("", [], null);
}

/// <summary>
/// GitHub #72: a reviewer instructions layer for global rules that would otherwise be copied into every check:
/// "do not flag" rules, the comment shape, severity wording and writing style. The instance layer is the file at
/// <c>Review:ReviewerInstructionsPath</c>; the repo layer is <c>.antiphon/review/prompts/reviewer.md</c> at the base
/// SHA. Both are added, instance first, as one section at the end of every reviewer pack, so every runner sees them.
/// </summary>
public static class ReviewReviewerInstructions
{
    public const string RepoPath = ".antiphon/review/prompts/reviewer.md";
    public const string Heading = "# Reviewer instructions";

    public static async Task<ReviewerInstructions> LoadAsync(string? instancePath, ICodeHost host, CodeHostTarget target, string baseSha,
        CancellationToken ct, IReadOnlyList<(string Name, string Text)>? sourceLayers = null)
    {
        // GitHub #67: instructions from pinned external sources come first, under the instance and repo layers.
        var layers = new List<(string Name, string Text)>(sourceLayers ?? []);
        if (!string.IsNullOrWhiteSpace(instancePath) && File.Exists(instancePath))
        {
            var text = await File.ReadAllTextAsync(instancePath, ct);
            if (!string.IsNullOrWhiteSpace(text))
                layers.Add(("instance", text));
        }

        if (host.Capabilities.CanReadFiles && baseSha.Length > 0)
        {
            try
            {
                if (await host.ReadFileAsync(target, baseSha, RepoPath, ct) is { } repo && !string.IsNullOrWhiteSpace(repo))
                    layers.Add(("repo", repo));
            }
            catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Unsupported)
            {
                // No repo layer.
            }
        }

        return Compose(layers);
    }

    public static ReviewerInstructions Compose(IReadOnlyList<(string Name, string Text)> layers)
    {
        if (layers.Count == 0)
            return ReviewerInstructions.None;
        var section = new StringBuilder().Append('\n').AppendLine(Heading)
            .AppendLine("These apply to every check above. Where they conflict, the repo layer wins over the instance layer.");
        foreach (var (name, text) in layers)
            section.AppendLine().Append("## ").Append(name == "repo" ? $"Repo ({RepoPath})" : name == "instance" ? "Instance" : name).AppendLine().AppendLine(text.Trim());
        var content = section.ToString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        return new ReviewerInstructions(content, layers.Select(l => l.Name).ToList(), hash);
    }
}
