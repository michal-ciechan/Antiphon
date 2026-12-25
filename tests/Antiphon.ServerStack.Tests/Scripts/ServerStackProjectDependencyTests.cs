using System.Text.Json;
using System.Xml.Linq;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// This project builds no server project, so a server edit neither rebuilds nor reruns it. A test that needs a server type
/// belongs in Antiphon.Tests or in a project of its area.
/// </summary>
[Category("Unit")]
public sealed class ServerStackProjectDependencyTests
{
    private const string Project = "tests/Antiphon.ServerStack.Tests/Antiphon.ServerStack.Tests.csproj";

    [Test]
    public void No_project_reference_leads_to_the_server()
    {
        var root = DockerStackDocuments.RepoRoot;
        var via = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Project] = "" };
        var pending = new Queue<string>([Project]);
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

        via.ShouldContainKey("scripts/lib/Antiphon.Nightly/Antiphon.Nightly.csproj", "the walk read the references");
        var server = via.Where(edge => IsServer(Path.GetFileNameWithoutExtension(edge.Key))).Select(edge => $"{edge.Value} -> {edge.Key}").ToArray();
        server.ShouldBeEmpty(string.Join(Environment.NewLine, server));
    }

    [Test]
    public async Task The_built_assembly_depends_on_no_server_project()
    {
        var assembly = typeof(ServerStackProjectDependencyTests).Assembly;
        var ct = TestContext.Current!.Execution.CancellationToken;
        var bytes = await TestTrace.SpanAsync("read test dependencies",
            () => File.ReadAllBytesAsync(Path.ChangeExtension(assembly.Location, ".deps.json"), ct));
        using var deps = JsonDocument.Parse(bytes);
        var projects = deps.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(library => library.Value.GetProperty("type").GetString() == "project")
            .Select(library => library.Name.Split('/')[0]).ToArray();
        projects.ShouldContain("Antiphon.Nightly");
        projects.Where(IsServer).ShouldBeEmpty();
    }

    private static bool IsServer(string project) =>
        project == "Antiphon.Server" || project.StartsWith("Antiphon.Server.", StringComparison.Ordinal);
}
