using System.Text.Json;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Services;

/// <summary>Test projects that own the main verification filter in the candidate worktree.</summary>
internal static class LandVerificationProjects
{
    private const string LegacyProject = "tests/Antiphon.Tests";

    internal static string[] Read(string worktree)
    {
        var catalog = Path.Combine(worktree, "tests", "test-selection-policy.json");
        if (!File.Exists(catalog)) return [LegacyProject];

        using var document = JsonDocument.Parse(File.ReadAllText(catalog));
        var remainder = document.RootElement.GetProperty("sets").EnumerateArray()
            .Single(set => set.GetProperty("id").GetString() == "main.remainder");
        var projects = remainder.GetProperty("remainderProjects").EnumerateArray()
            .Select(project => project.GetString() ?? "")
            .ToArray();
        if (projects.Length == 0 || projects.Distinct(StringComparer.OrdinalIgnoreCase).Count() != projects.Length
            || projects.Any(project => !Regex.IsMatch(project,
                @"\Atests/([A-Za-z0-9_][A-Za-z0-9_.-]*)/\1\.csproj\z", RegexOptions.CultureInvariant)
                || !File.Exists(Path.Combine(worktree, project))))
            throw new InvalidDataException("Invalid main.remainder verification projects.");

        return projects.Select(project => project[..project.LastIndexOf('/')]).ToArray();
    }

    internal static string Describe(string worktree, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return "dotnet build";
        try { return "dotnet build; " + string.Join("; ", Read(worktree).Select(project => $"dotnet run --project {project}")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException)
        {
            return "invalid verification project catalog";
        }
    }
}
