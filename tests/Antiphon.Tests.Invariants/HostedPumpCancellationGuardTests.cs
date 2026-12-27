using System.Collections.Immutable;
using System.Globalization;
using Antiphon.Analyzers;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-0277: a hosted pump does not end on a cancellation its owning token did not request. The compiler checks the pumps
/// (ANT1021/ANT1022, HostedPumpCancellationAnalyzer, unit-tested with this class's former vectors in
/// tests/Antiphon.Tests/Analyzers) in every project that references the analyzers. This guard runs the same analyzer over
/// the production projects (server/, src/, Antiphon.AppHost/) that do not and that can hold a pump at all: their project
/// files reach a hosting SDK, framework or package, or Antiphon.Messaging (IChannelAdapter), directly or through a
/// project reference (<see cref="UnanalyzedProjects"/>). Today those are the published Antiphon.Messaging* packages and
/// the service image built from their directories alone, which cannot carry a project reference to the repository
/// analyzers, and a few hosting-capable libraries. Only those projects' sources are read, not the checkout.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class HostedPumpCancellationGuardTests
{
    private const string MessagingProject = "src/Antiphon.Messaging/Antiphon.Messaging.csproj";

    // The base names the analyzer treats as a pump owner; a project that declares one names it.
    private static readonly string[] OwnerTokens = ["BackgroundService", "IHostedService", "IHostedLifecycleService", "IChannelAdapter"];
    private static readonly string[] ProductionTrees = ["server/", "src/", "Antiphon.AppHost/"];

    [Test]
    public void Repository_has_no_unexplained_pump_exit()
    {
        var projects = UnanalyzedProjects.Open();
        var covered = projects.Unanalyzed.Where(project => ProductionTrees.Any(tree => project.Path.StartsWith(tree, StringComparison.Ordinal))
            && projects.Reaches(project, CanHoldAPump)).ToArray();
        covered.Select(project => project.Path).ShouldContain(MessagingProject, "the Messaging packages run no analyzers; the guard covers them");

        var faults = new List<string>();
        foreach (var project in covered)
        {
            var paths = projects.Sources(project).Where(path => !path.Split('/').Contains("Migrations")).ToArray();
            var text = paths.Zip(CheckoutText.ReadAll(paths.Select(path => Path.Combine(projects.Root, path))))
                .ToDictionary(file => file.First, file => file.Second, StringComparer.Ordinal);
            if (!text.Values.Any(NamesOwner)) continue;
            // A partial declaration elsewhere in the project can hold the pump, as in the compiler.
            faults.AddRange(Analyze(paths.Where(path => NamesOwner(text[path]) || text[path].Contains("partial", StringComparison.Ordinal)), text));
        }

        faults.ShouldBeEmpty("Leave a hosted pump only when its owning token is cancelled.\n" + string.Join('\n', faults));
    }

    /// <summary>
    /// A project whose own file can bring in BackgroundService, IHostedService or IChannelAdapter: a web or worker SDK, the
    /// ASP.NET Core framework, a hosting, ASP.NET Core or Aspire package, or Antiphon.Messaging itself.
    /// </summary>
    internal static bool CanHoldAPump(UnanalyzedProjects.Project project) =>
        project.Sdk is "Microsoft.NET.Sdk.Web" or "Microsoft.NET.Sdk.Worker"
        || project.Frameworks.Contains("Microsoft.AspNetCore.App")
        || project.Packages.Any(package => package.Contains("Hosting", StringComparison.OrdinalIgnoreCase)
            || package.Contains("AspNetCore", StringComparison.OrdinalIgnoreCase) || package.StartsWith("Aspire", StringComparison.OrdinalIgnoreCase))
        || project.Path == MessagingProject;

    private static bool NamesOwner(string source) => OwnerTokens.Any(token => source.Contains(token, StringComparison.Ordinal));

    /// <summary>The analyzer's diagnostics for one project's sources, compiled without references: the rule is syntactic.</summary>
    private static IEnumerable<string> Analyze(IEnumerable<string> paths, IReadOnlyDictionary<string, string> text)
    {
        var trees = paths.Select(path => CSharpSyntaxTree.ParseText(text[path], new CSharpParseOptions(LanguageVersion.Preview), path)).ToArray();
        var compilation = CSharpCompilation.Create("HostedPumpCheck", trees, [], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new HostedPumpCancellationAnalyzer()))
            .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
            .Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }
}
