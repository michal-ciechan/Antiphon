using Antiphon.Tests.Infrastructure;
using System.Xml.Linq;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CheckpointToolProjectContractTests
{
    private const string ToolProject = "tools/Antiphon.Checkpoints/Antiphon.Checkpoints.csproj";
    private const string DriverProject = "tools/Antiphon.Checkpoints.Driver/Antiphon.Checkpoints.Driver.csproj";
    private const string GitAdapterProject = "tools/Antiphon.Checkpoints.Git/Antiphon.Checkpoints.Git.csproj";
    private const string HostCleanupProject = "src/Antiphon.HostCleanup/Antiphon.HostCleanup.csproj";
    private const string GitInProcessProject = "src/Antiphon.GitInProcess/Antiphon.GitInProcess.csproj";
    private const string GitApiProject = "src/Antiphon.GitApi/Antiphon.GitApi.csproj";

    [Test]
    public void csproj_packs_as_tool_named_antiphon_checkpoints()
    {
        var text = DockerStackDocuments.Read(ToolProject);
        text.ShouldContain("<PackAsTool>true</PackAsTool>");
        text.ShouldContain("<ToolCommandName>antiphon-checkpoints</ToolCommandName>");
        text.ShouldContain("<PackageId>Antiphon.Checkpoints</PackageId>");
        text.ShouldContain("<IsPackable>true</IsPackable>");
    }

    [Test]
    public void csproj_references_only_isolated_libraries()
    {
        // The tool uses HostCleanup for custody, the Driver project for the process and git seams tests replace, and
        // the Git project for the real git adapter. It reads git only through ICheckpointGit, so it has no direct
        // GitInProcess reference.
        References(ToolProject, "ProjectReference").ShouldBe([
            "../../src/Antiphon.HostCleanup/Antiphon.HostCleanup.csproj",
            "../Antiphon.Checkpoints.Driver/Antiphon.Checkpoints.Driver.csproj",
            "../Antiphon.Checkpoints.Git/Antiphon.Checkpoints.Git.csproj",
        ]);
    }

    [Test]
    public void git_adapter_references_only_the_seam_custody_and_libgit2_projects()
    {
        // The real git adapter: ICheckpointGit from the Driver project, the hardened git child from HostCleanup and
        // libgit2 from GitInProcess; never the tool itself, and no package of its own.
        References(GitAdapterProject, "ProjectReference").ShouldBe([
            "../../src/Antiphon.GitInProcess/Antiphon.GitInProcess.csproj",
            "../../src/Antiphon.HostCleanup/Antiphon.HostCleanup.csproj",
            "../Antiphon.Checkpoints.Driver/Antiphon.Checkpoints.Driver.csproj",
        ]);
        References(GitAdapterProject, "PackageReference").ShouldBeEmpty();
    }

    [Test]
    public void driver_references_only_host_cleanup_and_no_packages()
    {
        // The process seams (IDriver, IProcessHandleFactory, IProjectGraphEvaluator) stay a small library: HostCleanup
        // only for DriverRequest.OutputContext, and never the tool itself.
        References(DriverProject, "ProjectReference").ShouldBe(["../../src/Antiphon.HostCleanup/Antiphon.HostCleanup.csproj"]);
        References(DriverProject, "PackageReference").ShouldBeEmpty();
    }

    [Test]
    public void host_cleanup_references_only_git_in_process()
    {
        References(HostCleanupProject, "ProjectReference")
            .ShouldBe(["../Antiphon.GitInProcess/Antiphon.GitInProcess.csproj"]);
    }

    [Test]
    public void git_in_process_references_only_the_git_contracts()
    {
        // CARD-1729 phase 2: the git port contracts moved to Antiphon.GitApi, which references nothing.
        References(GitInProcessProject, "ProjectReference").ShouldBe(["..\\Antiphon.GitApi\\Antiphon.GitApi.csproj"]);
        References(GitApiProject, "ProjectReference").ShouldBeEmpty();
        References(GitApiProject, "PackageReference").ShouldBeEmpty();
    }

    [Test]
    public void git_in_process_references_only_libgit2sharp()
    {
        References(GitInProcessProject, "PackageReference").ShouldBe(["LibGit2Sharp"]);
    }

    [Test]
    public void solution_lists_the_tool()
    {
        DockerStackDocuments.Read("Antiphon.sln").ShouldContain("tools\\Antiphon.Checkpoints\\Antiphon.Checkpoints.csproj");
        DockerStackDocuments.Read("Antiphon.sln").ShouldContain("tools\\Antiphon.Checkpoints.Driver\\Antiphon.Checkpoints.Driver.csproj");
        DockerStackDocuments.Read("Antiphon.sln").ShouldContain("tools\\Antiphon.Checkpoints.Git\\Antiphon.Checkpoints.Git.csproj");
    }

    [Test]
    public void tests_project_references_the_tool()
    {
        DockerStackDocuments.Read("tests/Antiphon.Tests/Antiphon.Tests.csproj")
            .ShouldContain("tools\\Antiphon.Checkpoints\\Antiphon.Checkpoints.csproj");
    }

    private static string?[] References(string project, string itemName) =>
        XDocument.Parse(DockerStackDocuments.Read(project))
            .Descendants()
            .Where(element => element.Name.LocalName == itemName)
            .Select(element => (string?)element.Attribute("Include"))
            .Order(StringComparer.Ordinal)
            .ToArray();
}
