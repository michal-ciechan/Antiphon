using System.Text.Json;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class ScriptProjectDependencyTests
{
    [Test]
    public async Task Scripts_build_without_the_land_graph_auditor()
    {
        var assembly = typeof(ScriptProjectDependencyTests).Assembly;
        var ct = TestContext.Current!.Execution.CancellationToken;
        var bytes = await TestTrace.SpanAsync("read test dependencies",
            () => File.ReadAllBytesAsync(Path.ChangeExtension(assembly.Location, ".deps.json"), ct));
        using var deps = JsonDocument.Parse(bytes);
        var projects = deps.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(p => p.Value.GetProperty("type").GetString() == "project")
            .Select(p => p.Name.Split('/')[0]).ToHashSet(StringComparer.Ordinal);

        var differences = new List<string>();
        foreach (var name in new[] { "Antiphon.Tests.Scripts", "Antiphon.Tests.Support.Core", "Antiphon.Nightly" })
            if (!projects.Contains(name))
                differences.Add($"missing project library {name}");
        if (projects.Contains("Antiphon.LandGraphAudit.Core"))
            differences.Add("unexpected project library Antiphon.LandGraphAudit.Core");

        string.Join(Environment.NewLine, differences.Order(StringComparer.Ordinal)).ShouldBe("", "scripts-dependencies");
    }
}
