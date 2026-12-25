using System.Text.RegularExpressions;

namespace Antiphon.Checkpoints;

// The bin-<name> that names a build in the manifest, the logs and the receipt. It is never a path: every build writes the
// project's default bin/ and obj/ (BuildStep). A plan row or a command line without one gets a name from its project.
public static class BuildLabel
{
    public static string For(string? project)
    {
        var text = RunScheduler.NormalizeProject(project ?? "");
        var leaf = text[(text.LastIndexOf('/') + 1)..];
        if (leaf.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            leaf = leaf[..^".csproj".Length];
        leaf = Regex.Replace(leaf, "[^A-Za-z0-9_-]+", ".", RegexOptions.CultureInvariant).Trim('.').ToLowerInvariant();
        return "bin-" + (leaf.Length == 0 ? "project" : leaf);
    }

    // The project's default output folder, as a receipt records it.
    public static string? DefaultOutput(string? project)
    {
        if (string.IsNullOrWhiteSpace(project))
            return null;
        var text = RunScheduler.NormalizeProject(project);
        if (text.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            text = text[..Math.Max(0, text.LastIndexOf('/'))];
        return text.Length == 0 ? "bin/" : text + "/bin/";
    }

    public static string For(string? project, Func<string, bool> taken)
    {
        var first = For(project);
        var name = first;
        for (var next = 2; taken(name); next++)
            name = first + "-" + next;
        return name;
    }
}
