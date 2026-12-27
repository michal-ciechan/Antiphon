using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// The repository analyzers (src/Antiphon.Analyzers) replace checkout scans that compiled or parsed the code a second
/// time. They hold only if every build of the analysed projects runs them as errors: each project references them as an
/// analyzer, unconditionally, no build setting turns analyzers off for it, and nothing suppresses a diagnostic (ANT then
/// four digits): no #pragma, SuppressMessage or dotnet_diagnostic line names one, and no build or analyzer configuration
/// file mentions one at all. Checkpoint inner-loop rows pass RunAnalyzers=false on the command line by design
/// (docs/testing-and-build.md); the Merge solution compile and the rc-cut rows run them.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class RepositoryAnalyzerWiringGuardTests
{
    private const string AnalyzerProject = "src/Antiphon.Analyzers/Antiphon.Analyzers.csproj";

    /// <summary>
    /// The projects whose builds run the repository analyzers: the server and every project that compiles server/ sources
    /// by link. Antiphon.Server.Git (src/Antiphon.Server.GitOperations) is the git probe boundary's anchor.
    /// </summary>
    internal static readonly string[] AnalyzedProjects =
    [
        "server/Antiphon.Server.csproj",
        "Antiphon.AppHost/Antiphon.AppHost.csproj",
        "src/Antiphon.Server.Codex/Antiphon.Server.Codex.csproj",
        "src/Antiphon.Server.Core/Antiphon.Server.Core.csproj",
        "src/Antiphon.Server.GitOperations/Antiphon.Server.GitOperations.csproj",
        "src/Antiphon.Server.Herdr/Antiphon.Server.Herdr.csproj",
        "src/Antiphon.Server.Integrations/Antiphon.Server.Integrations.csproj",
        "src/Antiphon.Server.Migrations/Antiphon.Server.Migrations.csproj",
        "src/Antiphon.Server.Persistence/Antiphon.Server.Persistence.csproj",
        "src/Antiphon.Server.Review/Antiphon.Server.Review.csproj",
        "src/Antiphon.Server.Runners/Antiphon.Server.Runners.csproj",
        "src/Antiphon.Review.Artifacts.Postgres/Antiphon.Review.Artifacts.Postgres.csproj",
        "src/Antiphon.SessionRunner/Antiphon.SessionRunner.csproj",
        "src/Antiphon.SessionRunner.Abstractions/Antiphon.SessionRunner.Abstractions.csproj",
        "src/Antiphon.SessionRunner.Codex/Antiphon.SessionRunner.Codex.csproj",
        "src/Antiphon.SessionRunner.Herdr/Antiphon.SessionRunner.Herdr.csproj",
    ];

    /// <summary>Where a suppression may be spelled out: the analyzers, their tests, the docs and this guard.</summary>
    private static readonly string[] IdHomes = ["src/Antiphon.Analyzers/", "tests/Antiphon.Tests/Analyzers/", "docs/"];

    private static readonly Regex Id = new(@"\bANT[0-9]{4}\b", RegexOptions.CultureInvariant);

    private static readonly Regex SuppressionSyntax = new(@"#pragma\s+warning|SuppressMessage|dotnet_diagnostic\.|NoWarn|WarningsNotAsErrors",
        RegexOptions.CultureInvariant);

    private static readonly string[] ConfigurationFiles = [".editorconfig", ".globalconfig", ".props", ".targets", ".csproj", ".rsp", ".ruleset"];

    [Test]
    public void Analyzed_projects_reference_the_repository_analyzers_as_analyzers()
    {
        var root = DockerStackDocuments.RepoRoot;
        foreach (var project in AnalyzedProjects)
        {
            var path = Path.Combine(root, project);
            var references = XDocument.Load(path).Descendants("ProjectReference")
                .Where(item => Normal(Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!,
                    Normal(item.Attribute("Include")?.Value ?? ""))))) == AnalyzerProject)
                .ToArray();
            var reference = references.ShouldHaveSingleItem(project + " references " + AnalyzerProject + " once");
            reference.Attribute("OutputItemType")?.Value.ShouldBe("Analyzer", project);
            reference.Attribute("ReferenceOutputAssembly")?.Value.ShouldBe("false", project);
            reference.AncestorsAndSelf().Where(element => element.Attribute("Condition") is not null).ShouldBeEmpty(
                project + ": the analyzer reference applies to every build");
        }
    }

    [Test]
    public void No_build_setting_turns_the_analyzers_off()
    {
        var root = DockerStackDocuments.RepoRoot;
        foreach (var file in AnalyzedProjects.Concat(["Directory.Build.props", "Directory.Build.targets"]))
        {
            var settings = XDocument.Load(Path.Combine(root, file)).Descendants()
                .Where(element => element.Name.LocalName is "RunAnalyzers" or "RunAnalyzersDuringBuild")
                .Select(element => element.Name.LocalName + "=" + element.Value).ToArray();
            settings.ShouldBeEmpty(file + " must not set when analyzers run");
        }
    }

    [Test]
    public void No_source_or_config_suppresses_a_repository_analyzer_diagnostic()
    {
        var self = "tests/Antiphon.Tests.Invariants/" + nameof(RepositoryAnalyzerWiringGuardTests) + ".cs";
        var hits = Mentions(DockerStackDocuments.RepoRoot);
        hits.ShouldContain(hit => hit.Path.StartsWith("src/Antiphon.Analyzers/", StringComparison.Ordinal), "git grep found the analyzers' own ids");
        var offenders = hits
            .Where(hit => hit.Path != self && !IdHomes.Any(home => hit.Path.StartsWith(home, StringComparison.Ordinal)))
            .Where(hit => Suppresses(hit.Path, hit.Text))
            .Select(hit => hit.Path + ":" + hit.Line + ": " + hit.Text.Trim()).ToArray();
        offenders.ShouldBeEmpty("a repository analyzer diagnostic is suppressed (#pragma, SuppressMessage, NoWarn, "
            + "dotnet_diagnostic, or a build or analyzer configuration file); fix the code instead:\n" + string.Join('\n', offenders));
    }

    [Test]
    [Arguments("server/A.cs", "#pragma warning disable ANT1001", true)]
    [Arguments("server/A.cs", "[SuppressMessage(\"Antiphon.Boundaries\", \"ANT1001\")]", true)]
    [Arguments(".editorconfig", "dotnet_diagnostic.ANT1001.severity = none", true)]
    [Arguments("server/.globalconfig", "ANT1001 = none", true)]
    [Arguments("server/Antiphon.Server.csproj", "<NoWarn>$(NoWarn);ANT1001</NoWarn>", true)]
    [Arguments("Directory.Build.props", "<WarningsNotAsErrors>ANT1001</WarningsNotAsErrors>", true)]
    [Arguments("server/A.cs", "// the build reports any other (ANT1001).", false)]
    [Arguments("scripts/x.ps1", "Write-Host 'ANT1002 means a renamed type'", false)]
    public void A_suppression_is_told_from_a_mention(string path, string line, bool suppresses) =>
        Suppresses(path, line).ShouldBe(suppresses, path + ": " + line);

    /// <summary>A line that names a diagnostic id and suppresses it, or any mention in a build or analyzer configuration file.</summary>
    internal static bool Suppresses(string path, string text) =>
        Id.IsMatch(text) && (SuppressionSyntax.IsMatch(text)
            || ConfigurationFiles.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Tracked text lines that name a diagnostic id, by git grep (one process over the index).</summary>
    private static List<(string Path, int Line, string Text)> Mentions(string root)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "-c", "core.fsmonitor=false", "-c", "grep.lineNumber=false", "-c", "grep.column=false",
                     "-c", "color.grep=never", "grep", "-z", "-n", "-I", "-w", "-E", "ANT[0-9]{4}" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start git grep.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5_000);
            throw new TimeoutException("git grep exceeded 30 seconds.");
        }
        var text = output.GetAwaiter().GetResult();
        var diagnostic = error.GetAwaiter().GetResult();
        // git grep exits 1 when nothing matches.
        if (process.ExitCode is not (0 or 1)) throw new InvalidOperationException("git grep failed: " + diagnostic);

        // -z: path NUL line NUL text, one match per line.
        var hits = new List<(string, int, string)>();
        foreach (var record in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = record.Split('\0', 3);
            if (parts.Length == 3) hits.Add((Normal(parts[0]), int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), parts[2]));
        }
        return hits;
    }

    private static string Normal(string path) => path.Replace('\\', '/');
}
