using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-0110 S7′: every test class is tagged Unit xor Integration so the category-filter fast
/// lane cannot silently rot. A class with neither or both fails this census by name.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class TestLaneCategoryGuardTests
{
    [Test]
    public void every_test_class_is_tagged_unit_xor_integration()
    {
        var testsRoot = Path.Combine(RepoRoot, "tests", typeof(TestLaneCategoryGuardTests).Assembly.GetName().Name!);
        Directory.Exists(testsRoot).ShouldBeTrue("lane-guard-root-exists");
        // CARD-1729 phase 4: the server-free scripts classes moved to their own project keep this census.
        var scriptsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Tests.Scripts");
        Directory.Exists(scriptsRoot).ShouldBeTrue("lane-guard-scripts-root-exists");
        // CARD-2082 follow-up: so do the server-free repository invariants.
        var invariantsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Tests.Invariants");
        Directory.Exists(invariantsRoot).ShouldBeTrue("lane-guard-invariants-root-exists");
        // CARD-1729 phase 6: so do the agent TUI and adapter classes carved into Antiphon.Tests.Tui.
        var tuiRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Tests.Tui");
        Directory.Exists(tuiRoot).ShouldBeTrue("lane-guard-tui-root-exists");
        // CARD-1729 phase 7: so do the Git-layer classes carved into Antiphon.Server.Git.Tests.
        var gitRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Git.Tests");
        Directory.Exists(gitRoot).ShouldBeTrue("lane-guard-git-root-exists");
        // Smaller builds step 2: so do the review engine classes carved into Antiphon.Server.Review.Tests.
        var reviewRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Review.Tests");
        Directory.Exists(reviewRoot).ShouldBeTrue("lane-guard-review-root-exists");
        var cleanupRoot = Path.Combine(RepoRoot, "tests", "Antiphon.HostCleanup.Tests");
        Directory.Exists(cleanupRoot).ShouldBeTrue("lane-guard-host-cleanup-root-exists");
        var byoaRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Byoa.Tests");
        var teamHomeRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.TeamHome.Tests");
        var apiSettingsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.ApiSettings.Tests");
        var apiKeysRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.ApiKeys.Tests");
        var agentTuiRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.AgentTui.Tests");
        var hostingRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Hosting.Tests");
        var phonehomeRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.PhoneHome.Tests");
        var sessionqueueRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.SessionQueue.Tests");
        var reviewwebRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.ReviewWeb.Tests");
        var routingRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Routing.Tests");
        var channelsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Channels.Tests");
        var distillationRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Distillation.Tests");
        var quotasRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Quotas.Tests");
        var bootRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Boot.Tests");
        var worktreeCleanupRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.WorktreeCleanup.Tests");
        var heldEventsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.HeldEvents.Tests");
        var workspacePathsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.WorkspacePaths.Tests");
        Directory.Exists(byoaRoot).ShouldBeTrue("lane-guard-byoa-root-exists");
        Directory.Exists(teamHomeRoot).ShouldBeTrue("lane-guard-teamhome-root-exists");
        Directory.Exists(apiSettingsRoot).ShouldBeTrue("lane-guard-apisettings-root-exists");
        Directory.Exists(apiKeysRoot).ShouldBeTrue("lane-guard-apikeys-root-exists");
        Directory.Exists(agentTuiRoot).ShouldBeTrue("lane-guard-agenttui-root-exists");
        Directory.Exists(hostingRoot).ShouldBeTrue("lane-guard-hosting-root-exists");
        Directory.Exists(phonehomeRoot).ShouldBeTrue("lane-guard-phonehome-root-exists");
        Directory.Exists(sessionqueueRoot).ShouldBeTrue("lane-guard-sessionqueue-root-exists");
        Directory.Exists(reviewwebRoot).ShouldBeTrue("lane-guard-reviewweb-root-exists");
        Directory.Exists(routingRoot).ShouldBeTrue("lane-guard-routing-root-exists");
        Directory.Exists(channelsRoot).ShouldBeTrue("lane-guard-channels-root-exists");
        Directory.Exists(distillationRoot).ShouldBeTrue("lane-guard-distillation-root-exists");
        Directory.Exists(quotasRoot).ShouldBeTrue("lane-guard-quotas-root-exists");
        Directory.Exists(bootRoot).ShouldBeTrue("lane-guard-boot-root-exists");
        Directory.Exists(worktreeCleanupRoot).ShouldBeTrue("lane-guard-worktree-cleanup-root-exists");
        Directory.Exists(heldEventsRoot).ShouldBeTrue("lane-guard-held-events-root-exists");
        Directory.Exists(workspacePathsRoot).ShouldBeTrue("lane-guard-workspace-paths-root-exists");
        var sourceFiles = new[] { testsRoot, scriptsRoot, invariantsRoot, tuiRoot, gitRoot, reviewRoot, cleanupRoot, byoaRoot, teamHomeRoot, apiSettingsRoot, apiKeysRoot, agentTuiRoot, hostingRoot, phonehomeRoot, sessionqueueRoot, reviewwebRoot, routingRoot, channelsRoot, distillationRoot, quotasRoot, bootRoot, worktreeCleanupRoot, heldEventsRoot, workspacePathsRoot }
            .SelectMany(root => Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(path)).ToArray();
        sourceFiles.ShouldNotBeEmpty("root-has-files");

        AssertLanes(sourceFiles.Select(path =>
            (Path.GetRelativePath(RepoRoot, path).Replace('\\', '/'), File.ReadAllText(path))));
    }

    [Test]
    public void source_census_reports_the_real_untagged_class_among_fixture_text()
    {
        const string source = """"
            public class Fixtures
            {
                private const string Raw = """
                    public class RawFixture
                    {
                        [Test]
                        public void Case() { }
                    }
                    """;
                private const string Verbatim = @"
                    public class VerbatimFixture
                    {
                        [Test]
                        public void Case() { }
                    }";
            }
            /*
            public class CommentFixture
            {
                [Test]
                public void Case() { }
            }
            */
            public sealed class UntaggedTests
            {
                public sealed class Fixture { }

                [Test]
                public void Case() { }

                public sealed class NestedTests
                {
                    [Test]
                    public void NestedCase() { }
                }
            }
            """";

        Should.Throw<ShouldAssertException>(() => AssertLanes([("example.cs", source)]))
            .Message.ShouldEndWith("untagged test classes: example.cs::UntaggedTests, example.cs::NestedTests");
    }

    private static void AssertLanes(IEnumerable<(string Path, string Source)> sources)
    {
        var missing = new List<string>();
        var both = new List<string>();
        var methodBoth = new List<string>();

        foreach (var (path, source) in sources)
        {
            var lines = SourceLines(source);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!TryClassName(lines[i], out var name))
                    continue;

                var attrs = PrecedingAttributes(lines, i);
                var classUnit = attrs.Any(a => a.Contains("Category(\"Unit\")", StringComparison.Ordinal));
                var classInteg = attrs.Any(a => a.Contains("Category(\"Integration\")", StringComparison.Ordinal));
                var (hasTest, methodUnit, methodInteg) = ScanBody(lines, i + 1);
                if (!hasTest)
                    continue;

                var id = path + "::" + name;
                if (!classUnit && !classInteg)
                    missing.Add(id);
                if (classUnit && classInteg)
                    both.Add(id);
                if (classUnit && methodInteg)
                    methodBoth.Add(id + " (Unit class has an Integration method)");
                if (classInteg && methodUnit)
                    methodBoth.Add(id + " (Integration class has a Unit method)");
            }
        }

        missing.ShouldBeEmpty("untagged test classes: " + Format(missing));
        both.ShouldBeEmpty("classes tagged both Unit and Integration: " + Format(both));
        methodBoth.ShouldBeEmpty("methods that inherit one lane and declare the other: " + Format(methodBoth));
    }

    private static string[] SourceLines(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var comments = root.DescendantTrivia()
            .Where(trivia => trivia.Kind() is SyntaxKind.MultiLineCommentTrivia
                or SyntaxKind.MultiLineDocumentationCommentTrivia or SyntaxKind.DisabledTextTrivia)
            .Select(trivia => trivia.Span);
        var multilineStrings = root.DescendantNodes(node => node is not InterpolatedStringExpressionSyntax)
            .Where(node => node is InterpolatedStringExpressionSyntax
                || node.Kind() is SyntaxKind.StringLiteralExpression or SyntaxKind.Utf8StringLiteralExpression)
            .Select(node => node.Span)
            .Where(span => source.AsSpan(span.Start, span.Length).IndexOfAny('\r', '\n') >= 0);

        // Mask text that can resemble source lines, keeping line breaks and single-line attributes.
        var code = source.ToCharArray();
        foreach (var span in comments.Concat(multilineStrings))
        {
            for (var i = span.Start; i < span.End; i++)
            {
                if (code[i] is not ('\r' or '\n'))
                    code[i] = ' ';
            }
        }

        return SourceText.From(new string(code)).Lines.Select(line => line.ToString()).ToArray();
    }

    private static bool TryClassName(string line, out string name)
    {
        name = "";
        var trimmed = line.TrimStart();
        const string pub = "public ";
        if (!trimmed.StartsWith(pub, StringComparison.Ordinal))
            return false;
        trimmed = trimmed[pub.Length..];
        if (trimmed.StartsWith("sealed class ", StringComparison.Ordinal))
            trimmed = trimmed["sealed class ".Length..];
        else if (trimmed.StartsWith("class ", StringComparison.Ordinal))
            trimmed = trimmed["class ".Length..];
        else
            return false;
        var end = 0;
        while (end < trimmed.Length && (char.IsLetterOrDigit(trimmed[end]) || trimmed[end] == '_'))
            end++;
        if (end == 0)
            return false;
        name = trimmed[..end];
        return true;
    }

    private static List<string> PrecedingAttributes(string[] lines, int classLine)
    {
        var attrs = new List<string>();
        for (var j = classLine - 1; j >= 0; j--)
        {
            var t = lines[j].Trim();
            if (t.Length == 0 || t.StartsWith("///", StringComparison.Ordinal) || t.StartsWith("//", StringComparison.Ordinal))
                continue;
            if (t.StartsWith('[') && t.Contains(']'))
            {
                attrs.Add(t);
                continue;
            }
            break;
        }
        return attrs;
    }

    private static (bool HasTest, bool MethodUnit, bool MethodInteg) ScanBody(string[] lines, int start)
    {
        var hasTest = false;
        var methodUnit = false;
        var methodInteg = false;
        var pending = new List<string>();
        for (var k = start; k < lines.Length; k++)
        {
            if (TryClassName(lines[k], out _))
                break;
            var t = lines[k].Trim();
            if (t.StartsWith('[') && t.Contains(']'))
            {
                pending.Add(t);
                if (t.Contains("[Test]", StringComparison.Ordinal))
                    hasTest = true;
                continue;
            }
            if (t.StartsWith("public ", StringComparison.Ordinal))
            {
                if (pending.Any(a => a.Contains("[Test]", StringComparison.Ordinal)))
                {
                    hasTest = true;
                    if (pending.Any(a => a.Contains("Category(\"Unit\")", StringComparison.Ordinal)))
                        methodUnit = true;
                    if (pending.Any(a => a.Contains("Category(\"Integration\")", StringComparison.Ordinal)))
                        methodInteg = true;
                }
                pending.Clear();
            }
        }
        return (hasTest, methodUnit, methodInteg);
    }

    private static string Format(IReadOnlyList<string> hits) =>
        hits.Count == 0 ? "(none)" : string.Join(", ", hits);

    private static bool IsBuildOutput(string path)
    {
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p =>
            p.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || p.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("bin-", StringComparison.OrdinalIgnoreCase));
    }

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
                dir = dir.Parent;
            return dir?.FullName
                ?? throw new DirectoryNotFoundException("Could not locate repo root (Antiphon.sln).");
        }
    }
}
