using Antiphon.Analyzers;
using Antiphon.Tests.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// The repository analyzers (src/Antiphon.Analyzers) carry their rules' file tables in C#. An analyzer sees only the files
/// its project compiles, so it cannot tell a row or an exemption whose file was deleted or moved away. This checks that every
/// file a table names still exists; it reads no source.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class RepositoryAnalyzerTableGuardTests
{
    public static IEnumerable<Func<(string Table, string Path)>> TablePaths()
    {
        foreach (var path in GitProbeBoundaryAnalyzer.DiscoverySites.Keys)
            yield return () => ("GitProbeBoundaryAnalyzer.DiscoverySites", path);
        foreach (var path in HerdrBoundaryAnalyzer.WireBoundaryFiles)
            yield return () => ("HerdrBoundaryAnalyzer.WireBoundaryFiles", path);
        foreach (var row in HerdrBoundaryAnalyzer.Allowed)
            yield return () => ("HerdrBoundaryAnalyzer.Allowed", row.Path);
        foreach (var path in CodexBoundaryAnalyzer.ExemptFiles)
            yield return () => ("CodexBoundaryAnalyzer.ExemptFiles", path);
        foreach (var file in CodexBoundaryAnalyzer.BranchExemptFiles)
            yield return () => ("CodexBoundaryAnalyzer.BranchExemptFiles", file.Path);
        foreach (var row in CodexBoundaryAnalyzer.Allowed)
            yield return () => ("CodexBoundaryAnalyzer.Allowed", row.Path);
        foreach (var path in WorkspaceAdmissionPolicyAnalyzer.EntryPointFiles)
            yield return () => ("WorkspaceAdmissionPolicyAnalyzer.EntryPointFiles", path);
        foreach (var path in TestFixtureCleanupAnalyzer.Allowed.Select(row => row.Path).Distinct(StringComparer.Ordinal))
            yield return () => ("TestFixtureCleanupAnalyzer.Allowed", path);
        yield return () => ("PostgresConnectionPolicyAnalyzer.PolicyFile", PostgresConnectionPolicyAnalyzer.PolicyFile);
        foreach (var site in PostgresConnectionPolicyAnalyzer.AllowedBuilders)
            yield return () => ("PostgresConnectionPolicyAnalyzer.AllowedBuilders", site.Path);
        foreach (var site in PostgresConnectionPolicyAnalyzer.AllowedRegistrations)
            yield return () => ("PostgresConnectionPolicyAnalyzer.AllowedRegistrations", site.Path);
        foreach (var path in HostedPumpCancellationAnalyzer.KnownSafeCatches.Select(row => row.Key.Path).Distinct(StringComparer.Ordinal))
            yield return () => ("HostedPumpCancellationAnalyzer.KnownSafeCatches", path);
        foreach (var row in RunnerBoundaryAnalyzer.CodexAllowed)
            yield return () => ("RunnerBoundaryAnalyzer.CodexAllowed", row.Path);
        foreach (var row in RunnerBoundaryAnalyzer.HerdrAllowed)
            yield return () => ("RunnerBoundaryAnalyzer.HerdrAllowed", row.Path);
        foreach (var row in DelegationHarnessAnalyzer.ExemptFiles)
            yield return () => ("DelegationHarnessAnalyzer.ExemptFiles", row.Path);
        foreach (var row in SpecialistRoleAnalyzer.Allowed)
            yield return () => ("SpecialistRoleAnalyzer.Allowed", row.Path);
        foreach (var file in WindowsShellGuardAnalyzer.Reviewed.Select(row => row.File).Distinct(StringComparer.Ordinal))
            yield return () => ("WindowsShellGuardAnalyzer.Reviewed", "tests/" + file);
    }

    [Test]
    public void Every_file_an_analyzer_table_names_exists()
    {
        var missing = TablePaths().Select(row => row()).Where(row => !File.Exists(Path.Combine(DockerStackDocuments.RepoRoot, row.Path)))
            .Select(row => row.Table + ": " + row.Path).ToArray();
        missing.ShouldBeEmpty("a file named in an analyzer table has moved or gone; update the table:\n" + string.Join("\n", missing));
    }

    [Test]
    public void Every_assembly_the_layering_analyzer_names_is_a_project()
    {
        // A server project's assembly name: its <AssemblyName>, else its file name.
        var src = Path.Combine(DockerStackDocuments.RepoRoot, "src");
        var assemblies = Directory.EnumerateDirectories(src, "Antiphon.Server.*")
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.csproj"))
            .Select(project => System.Text.RegularExpressions.Regex.Match(File.ReadAllText(project), "<AssemblyName>([^<]+)</AssemblyName>") is { Success: true } match
                ? match.Groups[1].Value : Path.GetFileNameWithoutExtension(project))
            .ToHashSet(StringComparer.Ordinal);
        LayeringAnalyzer.AssemblyLayers.Keys.Where(name => !assemblies.Contains(name)).ShouldBeEmpty(
            "LayeringAnalyzer.AssemblyLayers names an assembly no src/Antiphon.Server.* project builds");
    }
}
