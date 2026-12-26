using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>This project builds no server project (<see cref="ServerFreeProjectRules"/>) and not the script commands.</summary>
[Category("Unit")]
public sealed class AnalyzerIsolationTests
{
    [Test]
    public void No_project_reference_leads_to_the_server() =>
        ServerFreeProjectRules.ShouldReferenceNoServerProject("tests/Antiphon.Analyzers.Tests/Antiphon.Analyzers.Tests.csproj",
            "src/Antiphon.Analyzers/Antiphon.Analyzers.csproj");

    [Test]
    public Task The_built_assembly_depends_on_no_server_project() =>
        ServerFreeProjectRules.ShouldDependOnNoServerProjectAsync(typeof(AnalyzerIsolationTests).Assembly,
            TestContext.Current!.Execution.CancellationToken, "Antiphon.Analyzers");
}
