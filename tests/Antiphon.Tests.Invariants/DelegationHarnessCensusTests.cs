using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-0244/CARD-0475: hand-built dispatcher and reply harnesses go through DelegationTestServices. The compiler checks the
/// harnesses (DelegationHarnessAnalyzer, ANT1030, unit-tested in tests/Antiphon.Tests/Analyzers): a dispatcher harness
/// calls AddDelegationWorktreeGraph or constructs LandingSafetyHarness or LandingProtocolHarness. This class checks that
/// those two recognized owners still exist and register the graph themselves.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class DelegationHarnessCensusTests
{
    [Test]
    public void C475_RecognizedOwnersActuallyRegisterTheGraph()
    {
        foreach (var file in new[] { "LandingSafetyHarness.cs", "LandingProtocolHarness.cs" })
        {
            var path = Path.Combine(RepoRoot, "tests", "Antiphon.Tests.Support", "TestHelpers", file);
            File.Exists(path).ShouldBeTrue(file + " must exist as a recognized graph owner");
            // Syntax, so a comment or a string naming the helper is not a call.
            CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Any(call => call.Expression switch
                {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    SimpleNameSyntax name => name.Identifier.ValueText,
                    _ => null,
                } == "AddDelegationWorktreeGraph")
                .ShouldBeTrue(file + " must call AddDelegationWorktreeGraph(, not merely mention it");
        }
    }

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
                dir = dir.Parent;

            return dir?.FullName
                ?? throw new DirectoryNotFoundException(
                    "Could not locate repo root (Antiphon.sln) from test base dir.");
        }
    }
}
