using System.Reflection;
using System.Xml.Linq;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>The census reads what this project builds: a listed project it does not build, or did not, fails here.</summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CensusAssembliesTests
{
    [Test]
    public void Every_listed_project_is_built_by_this_project()
    {
        var project = XDocument.Load(Path.Combine(DockerStackDocuments.RepoRoot, "tests", CensusAssemblies.Self, CensusAssemblies.Self + ".csproj"));
        project.Descendants("ProjectReference")
            .Where(reference => (string?)reference.Attribute("ReferenceOutputAssembly") == "false")
            .Select(reference => Path.GetFileNameWithoutExtension(((string)reference.Attribute("Include")!).Replace('\\', '/')))
            .ShouldBe(CensusAssemblies.Projects, ignoreOrder: true);
        foreach (var listed in CensusAssemblies.Projects)
            File.Exists(CensusAssemblies.PathOf(listed)).ShouldBeTrue(listed);
    }

    [Test]
    public void An_unbuilt_project_is_refused_by_name()
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            string Output(string project) => Directory.CreateDirectory(Path.Combine(root, "tests", project, "bin", "Debug", "net9.0")).FullName;
            var host = Output(CensusAssemblies.Self);
            var error = Should.Throw<FileNotFoundException>(() => CensusAssemblies.PathOf(host, CensusAssemblies.Core));
            error.Message.ShouldContain(CensusAssemblies.Core + " is not built");

            var built = Path.Combine(Output(CensusAssemblies.Core), CensusAssemblies.Core + ".dll");
            File.WriteAllText(built, "");
            CensusAssemblies.PathOf(host, CensusAssemblies.Core).ShouldBe(built);
            CensusAssemblies.PathOf(host + Path.DirectorySeparatorChar, CensusAssemblies.Core).ShouldBe(built);

            // One absolute OutputPath builds every project into the host's folder.
            var shared = Path.Combine(host, CensusAssemblies.Core + ".dll");
            File.WriteAllText(shared, "");
            CensusAssemblies.PathOf(host, CensusAssemblies.Core).ShouldBe(shared);
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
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
