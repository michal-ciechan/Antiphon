using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
        var sourceFiles = new[] { testsRoot, scriptsRoot, invariantsRoot, tuiRoot, gitRoot }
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
                [Test]
                public void Case() { }
            }
            """";

        Should.Throw<ShouldAssertException>(() => AssertLanes([("example.cs", source)]))
            .Message.ShouldEndWith("untagged test classes: example.cs::UntaggedTests");
    }

    private static void AssertLanes(IEnumerable<(string Path, string Source)> sources)
    {
        var missing = new List<string>();
        var both = new List<string>();
        var methodBoth = new List<string>();

        foreach (var (path, source) in sources)
        {
            var root = CSharpSyntaxTree.ParseText(source, path: path).GetCompilationUnitRoot();
            foreach (var declaration in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                // Keep the census of public and public sealed classes.
                if (!declaration.Modifiers.Any(SyntaxKind.PublicKeyword)
                    || declaration.Modifiers.Any(modifier =>
                        !modifier.IsKind(SyntaxKind.PublicKeyword) && !modifier.IsKind(SyntaxKind.SealedKeyword)))
                    continue;

                var testMethods = declaration.Members.OfType<MethodDeclarationSyntax>()
                    .Where(method => method.AttributeLists.SelectMany(list => list.Attributes).Any(IsTest))
                    .ToArray();
                if (testMethods.Length == 0)
                    continue;

                var classUnit = HasCategory(declaration.AttributeLists, "Unit");
                var classInteg = HasCategory(declaration.AttributeLists, "Integration");
                var id = path + "::" + declaration.Identifier.ValueText;
                if (!classUnit && !classInteg)
                    missing.Add(id);
                if (classUnit && classInteg)
                    both.Add(id);
                if (classUnit && testMethods.Any(method => HasCategory(method.AttributeLists, "Integration")))
                    methodBoth.Add(id + " (Unit class has an Integration method)");
                if (classInteg && testMethods.Any(method => HasCategory(method.AttributeLists, "Unit")))
                    methodBoth.Add(id + " (Integration class has a Unit method)");
            }
        }

        missing.ShouldBeEmpty("untagged test classes: " + Format(missing));
        both.ShouldBeEmpty("classes tagged both Unit and Integration: " + Format(both));
        methodBoth.ShouldBeEmpty("methods that inherit one lane and declare the other: " + Format(methodBoth));
    }

    private static bool IsTest(AttributeSyntax attribute) =>
        AttributeName(attribute) is "Test" or "TestAttribute";

    private static bool HasCategory(SyntaxList<AttributeListSyntax> lists, string category) =>
        lists.SelectMany(list => list.Attributes).Any(attribute =>
            AttributeName(attribute) is "Category" or "CategoryAttribute"
            && attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax value
            && value.Token.ValueText == category);

    private static string AttributeName(AttributeSyntax attribute) => attribute.Name switch
    {
        SimpleNameSyntax name => name.Identifier.ValueText,
        QualifiedNameSyntax name => name.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax name => name.Name.Identifier.ValueText,
        _ => "",
    };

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
