using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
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
    private const string GitAdapterProject = "tools/Antiphon.Checkpoints.GitOperations/Antiphon.Checkpoints.GitOperations.csproj";
    private const string HostCleanupProject = "src/Antiphon.HostCleanup/Antiphon.HostCleanup.csproj";
    private const string GitInProcessProject = "src/Antiphon.GitInProcess/Antiphon.GitInProcess.csproj";
    private const string GitApiProject = "src/Antiphon.GitApi/Antiphon.GitApi.csproj";

    // Group-110 round 37: CheckpointCleanupContext.AnswerTrackedPathsInThisFlow moves custody's tracked-path question
    // to a test's fake. It is internal and only tests call it: no production source under src/ or tools/ names it
    // outside its own definition.
    [Test]
    public void only_tests_move_custodys_tracked_question_to_a_flow_answerer()
    {
        const string Name = "AnswerTrackedPathsInThisFlow";
        const string Definition = "src/Antiphon.HostCleanup/Checkpoints/CheckpointCleanupContext.cs";
        var root = DockerStackDocuments.RepoRoot;
        var naming = new List<string>();
        var files = new[] { "src", "tools" }
            .SelectMany(top => Directory.EnumerateFiles(Path.Combine(root, top), "*.cs", SearchOption.AllDirectories))
            .Select(path => (Full: path, Relative: Path.GetRelativePath(root, path).Replace('\\', '/')))
            .Where(file => !file.Relative.Split('/').Any(part => part is "bin" or "obj" || part.StartsWith("bin-", StringComparison.Ordinal)))
            .ToArray();
        foreach (var (file, text) in files.Zip(CheckoutText.ReadAll(files.Select(file => file.Full))))
        {
            if (text.Contains(Name, StringComparison.Ordinal))
                naming.Add(file.Relative);
        }
        naming.ShouldBe([Definition], "only the definition may name " + Name + " under src/ and tools/");
        DockerStackDocuments.Read(Definition)
            .ShouldContain("internal static IDisposable " + Name + "(", Case.Sensitive, "the seam stays internal (tests reach it through InternalsVisibleTo)");
    }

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
            "../Antiphon.Checkpoints.GitOperations/Antiphon.Checkpoints.GitOperations.csproj",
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
    public void driver_references_no_project_and_no_packages()
    {
        // The process seams (IDriver, IProcessHandleFactory) stay a small library with no references: never the tool
        // itself, and since 2026-12-21 no HostCleanup (DriverRequest no longer carries an output-cleanup context).
        References(DriverProject, "ProjectReference").ShouldBeEmpty();
        References(DriverProject, "PackageReference").ShouldBeEmpty();
    }

    [Test]
    public void host_cleanup_references_only_git_in_process()
    {
        // The native split (16107f54c5) moved checkpoint IO behind Antiphon.HostCleanup.Native with one project per OS;
        // AntiphonNativePlatforms=all (the default) references every one of them.
        References(HostCleanupProject, "ProjectReference").ShouldBe([
            "../Antiphon.GitInProcess/Antiphon.GitInProcess.csproj",
            "../Antiphon.HostCleanup.Native.Linux/Antiphon.HostCleanup.Native.Linux.csproj",
            "../Antiphon.HostCleanup.Native.MacOS/Antiphon.HostCleanup.Native.MacOS.csproj",
            "../Antiphon.HostCleanup.Native.Windows/Antiphon.HostCleanup.Native.Windows.csproj",
            "../Antiphon.HostCleanup.Native/Antiphon.HostCleanup.Native.csproj",
        ]);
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
        DockerStackDocuments.Read("Antiphon.sln").ShouldContain("tools\\Antiphon.Checkpoints.GitOperations\\Antiphon.Checkpoints.GitOperations.csproj");
    }

    [Test]
    public void tests_project_references_the_tool()
    {
        DockerStackDocuments.Read("tests/Antiphon.Tests/Antiphon.Tests.csproj")
            .ShouldContain("tools\\Antiphon.Checkpoints\\Antiphon.Checkpoints.csproj");
    }

    [Test]
    public void no_project_name_or_directory_ends_in_dot_git()
    {
        // CARD-2506 (after CARD-2368): the Linux workspace slot clean refuses any directory whose name ends in .git,
        // and a build writes obj/<ProjectName> and checkpoint-obj/<ProjectName> directories. A project named or
        // placed under *.Git quarantines every slot its output lands in, so no project may carry that suffix.
        var offenders = ProjectFiles(DockerStackDocuments.RepoRoot, depth: 0)
            .Where(path => DotGitSuffix(Path.GetFileNameWithoutExtension(path))
                || DotGitSuffix(Path.GetFileName(Path.GetDirectoryName(path)!)))
            .Select(path => Path.GetRelativePath(DockerStackDocuments.RepoRoot, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();
        offenders.ShouldBeEmpty("projects whose name or directory ends in .git (the slot clean refuses such directories)");
    }

    private static bool DotGitSuffix(string name) => name.EndsWith(".git", StringComparison.OrdinalIgnoreCase);

    // Tracked projects sit at most four directories below the root; build output, packages and dot directories are
    // skipped so the walk stays cheap and reads only source projects.
    private static IEnumerable<string> ProjectFiles(string directory, int depth)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.csproj"))
            yield return file;
        if (depth == 4)
            yield break;
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(child);
            if (name.StartsWith('.') || name.StartsWith("bin", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("obj", StringComparison.OrdinalIgnoreCase)
                || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                || new DirectoryInfo(child).LinkTarget is not null)
                continue;
            foreach (var file in ProjectFiles(child, depth + 1))
                yield return file;
        }
    }

    private static string?[] References(string project, string itemName) =>
        XDocument.Parse(DockerStackDocuments.Read(project))
            .Descendants()
            .Where(element => element.Name.LocalName == itemName)
            .Select(element => (string?)element.Attribute("Include"))
            .Order(StringComparer.Ordinal)
            .ToArray();
}
