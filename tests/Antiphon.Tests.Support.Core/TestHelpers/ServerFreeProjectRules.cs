using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Antiphon.Tests.Infrastructure;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// A test project that builds no server project is neither rebuilt nor rerun by a server edit. Each such project has a class that
/// checks it with these rules. A test that needs a server type belongs in Antiphon.Tests or in a project of its area.
/// </summary>
internal static class ServerFreeProjectRules
{
    private const string Commands = "scripts/lib/Antiphon.Nightly/Antiphon.Nightly.csproj";

    /// <summary>
    /// Follows the project references, helper programs included, and fails when one leads to the server.
    /// <paramref name="known"/> is a project that the walk must reach, which proves that it read the references.
    /// </summary>
    internal static void ShouldReferenceNoServerProject(string project, string known = Commands)
    {
        var root = DockerStackDocuments.RepoRoot;
        var via = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [project] = "" };
        var pending = new Queue<string>([project]);
        while (pending.TryDequeue(out var from))
        {
            var directory = Path.GetDirectoryName(Path.Combine(root, from))!;
            var includes = XDocument.Load(Path.Combine(root, from)).Descendants()
                .Where(element => element.Name.LocalName is "ProjectReference" or "StagedHelper")
                .SelectMany(element => ((string?)element.Attribute("Include") ?? "")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            foreach (var include in includes)
            {
                var path = Path.GetFullPath(Path.Combine(directory,
                    include.Replace("$(MSBuildThisFileDirectory)", "", StringComparison.Ordinal).Replace('\\', '/')));
                File.Exists(path).ShouldBeTrue($"{from} names {include}, which was not found");
                var to = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (via.TryAdd(to, from))
                    pending.Enqueue(to);
            }
        }

        via.ShouldContainKey(known, "the walk read the references");
        var server = via.Where(edge => IsServer(Path.GetFileNameWithoutExtension(edge.Key))).Select(edge => $"{edge.Value} -> {edge.Key}").ToArray();
        server.ShouldBeEmpty(string.Join(Environment.NewLine, server));
    }

    /// <summary>Reads the dependency file of the built assembly, so a reference that a build file adds counts too.</summary>
    internal static async Task ShouldDependOnNoServerProjectAsync(Assembly assembly, CancellationToken cancellationToken,
        string known = "Antiphon.Nightly")
    {
        var bytes = await TestTrace.SpanAsync("read test dependencies",
            () => File.ReadAllBytesAsync(Path.ChangeExtension(assembly.Location, ".deps.json"), cancellationToken));
        using var deps = JsonDocument.Parse(bytes);
        var projects = deps.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(library => library.Value.GetProperty("type").GetString() == "project")
            .Select(library => library.Name.Split('/')[0]).ToArray();
        projects.ShouldContain(known);
        projects.Where(IsServer).ShouldBeEmpty();
    }

    private static bool IsServer(string project) =>
        project == "Antiphon.Server" || project.StartsWith("Antiphon.Server.", StringComparison.Ordinal);
}
