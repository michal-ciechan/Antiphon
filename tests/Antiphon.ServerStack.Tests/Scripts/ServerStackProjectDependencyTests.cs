using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>This project builds no server project (<see cref="ServerFreeProjectRules"/>).</summary>
[Category("Unit")]
public sealed class ServerStackProjectDependencyTests
{
    [Test]
    public void No_project_reference_leads_to_the_server() =>
        ServerFreeProjectRules.ShouldReferenceNoServerProject("tests/Antiphon.ServerStack.Tests/Antiphon.ServerStack.Tests.csproj");

    [Test]
    public Task The_built_assembly_depends_on_no_server_project() =>
        ServerFreeProjectRules.ShouldDependOnNoServerProjectAsync(typeof(ServerStackProjectDependencyTests).Assembly,
            TestContext.Current!.Execution.CancellationToken);
}
