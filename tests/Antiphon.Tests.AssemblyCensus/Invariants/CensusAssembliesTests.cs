using System.Reflection;
using System.Xml.Linq;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>The census reads what this project builds: a listed project it does not build, or did not, fails here (TestHelperOutput).</summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CensusAssembliesTests
{
    [Test]
    public void Every_listed_project_is_built_by_this_project()
    {
        var project = XDocument.Load(Path.Combine(DockerStackDocuments.RepoRoot, "tests", CensusAssemblies.Self, CensusAssemblies.Self + ".csproj"));
        project.Descendants("ProjectReference")
            // The repository analyzers are a build-order reference every test project has, not a censused assembly.
            .Where(reference => (string?)reference.Attribute("ReferenceOutputAssembly") == "false"
                && (string?)reference.Attribute("OutputItemType") != "Analyzer")
            .Select(reference => Path.GetFileNameWithoutExtension(((string)reference.Attribute("Include")!).Replace('\\', '/')))
            .ShouldBe(CensusAssemblies.Projects, ignoreOrder: true);
        foreach (var listed in CensusAssemblies.Projects)
            File.Exists(CensusAssemblies.PathOf(listed)).ShouldBeTrue(listed);
    }

    [Test]
    public void Listing_checks_stay_on_the_reader_lane()
    {
        CheckpointLaneCensus.ClassLanes(typeof(HistoricalCheckpointCaseSelectionTests)).ShouldBe([nameof(RepositoryReaderSpawnLimit)]);
        var roster = typeof(RepositoryInvariantRosterTests).GetMethod(nameof(RepositoryInvariantRosterTests.C2082_Compiled_cases_match_the_roster),
            BindingFlags.Instance | BindingFlags.Public).ShouldNotBeNull();
        CheckpointLaneCensus.MethodLanes(roster).ShouldBe([nameof(RepositoryReaderSpawnLimit)]);
        CheckpointLaneCensus.ClassLanes(typeof(RepositoryInvariantRosterTests)).ShouldBeEmpty();
    }
}
