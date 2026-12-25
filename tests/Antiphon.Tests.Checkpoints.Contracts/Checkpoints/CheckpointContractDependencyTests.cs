using System.Text.Json;
using System.Xml.Linq;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class CheckpointContractDependencyTests
{
    [Test]
    public async Task Contracts_keep_only_the_required_hosts()
    {
        const string owner = "Antiphon.Tests.Checkpoints.Contracts";
        var assembly = typeof(CheckpointContractDependencyTests).Assembly;
        var ct = TestContext.Current!.Execution.CancellationToken;
        var bytes = await TestTrace.SpanAsync("read test dependencies",
            () => File.ReadAllBytesAsync(Path.ChangeExtension(assembly.Location, ".deps.json"), ct));
        using var deps = JsonDocument.Parse(bytes);
        var projects = deps.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(p => p.Value.GetProperty("type").GetString() == "project")
            .Select(p => p.Name.Split('/')[0]).ToHashSet(StringComparer.Ordinal);

        var differences = new List<string>();
        foreach (var name in new[] { owner, "Antiphon.Tests.Support.Core" })
            if (!projects.Contains(name))
                differences.Add($"missing project library {name}");
        foreach (var name in new[] { "Antiphon.SessionRunner", "Antiphon.LiveLane", "Antiphon.Nightly" })
            if (projects.Contains(name))
                differences.Add($"unexpected project library {name}");

        // Build-only helpers do not appear in .deps.json, and warm outputs can retain old copies.
        var xml = await TestTrace.SpanAsync("read contracts project",
            () => File.ReadAllTextAsync(Path.Combine(CheckpointFixtures.RepoRoot, "tests", owner, owner + ".csproj"), ct));
        var items = XDocument.Parse(xml).Descendants()
            .Where(item => item.Name.LocalName is "ProjectReference" or "StagedHelper")
            .ToLookup(item => (item.Name.LocalName, ProjectFile(item)));

        foreach (var (name, folder, glob) in new[]
        {
            ("Antiphon.Checkpoints.FilterHost", "checkpoint-filter-host", "**/*"),
            ("Antiphon.Checkpoints.LifecycleHost", "checkpoint-lifecycle-host", "**/*"),
            ("Antiphon.Checkpoints.RepeatHost", "checkpoint-repeat-host", "**/*"),
            ("Antiphon.Checkpoints.GitFixture", "checkpoint-git-fixture", "*"),
            // CheckpointBoundedReaderTests launches this host through test-checkpoint-bounded-readers.mjs.
            ("Antiphon.ScriptHarnessHost", "script-harness-host", "**/*")
        })
        {
            var file = name + ".csproj";
            if (!items[("ProjectReference", file)].Any(item =>
                    (string?)item.Attribute("ReferenceOutputAssembly") == "false" && (string?)item.Attribute("Private") == "false"))
                differences.Add($"missing ProjectReference {name}");
            if (!items[("StagedHelper", file)].Any(item =>
                    (string?)item.Attribute("Folder") == folder && (string?)item.Attribute("Glob") == glob))
                differences.Add($"missing StagedHelper {name}");
        }

        string.Join(Environment.NewLine, differences.Order(StringComparer.Ordinal)).ShouldBe("", "contracts-dependencies");
    }

    private static string ProjectFile(XElement item)
    {
        var include = (string?)item.Attribute("Include") ?? "";
        return Path.GetFileName(include.Replace("$(MSBuildThisFileDirectory)", "").Replace('\\', '/'));
    }
}
