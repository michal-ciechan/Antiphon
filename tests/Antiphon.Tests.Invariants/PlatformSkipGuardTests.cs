using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class PlatformSkipGuardTests
{
    // Count each site once in the source project, including files linked into other assemblies.
    // Reduce the ceiling when moving a site to a shared gate. New projects start at zero.
    private static readonly Dictionary<string, int> Ceilings = new(StringComparer.Ordinal)
    {
    };

    [Test]
    public void Raw_os_skips_must_not_grow()
    {
        var tests = Path.Combine(DockerStackDocuments.RepoRoot, "tests");
        var files = Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin" || part.StartsWith("bin-", StringComparison.Ordinal)))
            .ToArray();
        var texts = CheckoutText.ReadAll(files);
        var sites = new List<(string Project, string Location)>();
        for (var i = 0; i < files.Length; i++)
        {
            var path = Path.GetRelativePath(tests, files[i]).Replace('\\', '/');
            if (path is "Shared/NativeWindowsGate.cs" or "Antiphon.Tests/TestHelpers/NativeLinuxGate.cs"
                or "Shared/NativeLinuxOnlyAttribute.cs" or "Antiphon.Tests/Scripts/WindowsUnitSkipRoster.cs")
                continue;
            foreach (var line in RawSites(texts[i]))
                sites.Add((path.Split('/')[0], $"tests/{path}:{line}"));
        }

        var problems = new List<string>();
        foreach (var group in sites.GroupBy(site => site.Project).OrderBy(group => group.Key))
        {
            var limit = Ceilings.GetValueOrDefault(group.Key);
            if (group.Count() <= limit) continue;
            problems.Add($"{group.Key} has {group.Count()} raw OS skips (limit {limit}). Use NativeWindowsGate.Require(reason), "
                + "NativeLinuxGate.Require(reason) or the NativeLinuxOnly attribute.");
            problems.AddRange(group.Select(site => site.Location).Order(StringComparer.Ordinal));
        }
        problems.ShouldBeEmpty(string.Join(Environment.NewLine, problems));
    }

    [Test]
    public void Counts_sites_including_hooks_and_early_returns_but_not_tool_checks_or_comments()
    {
        RawSites("""
            class Example {
                [Before(Test)] void Hook() {
                    if (OperatingSystem.IsWindows()) return;
                    Skip.Test("Windows");
                }
                Example() { if (!IsWindows) throw new TUnit.Core.Exceptions.SkipTestException("ConPTY"); }
                void F() {
                    var linux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
                    Skip.Unless(linux, "Linux");
                }
                void G() { Skip.When(OperatingSystem.IsLinux(), "Windows"); }
                void H() { NativeWindowsGate.Require("Windows"); if (!HaveTool) Skip.Test("missing"); }
                // if (!IsWindows) Skip.Test("Windows");
                void I() { if (!OperatingSystem.IsLinux()) Skip.Test("Linux"); if (!HaveTool) Skip.Test("missing"); }
                [RunOn(OS.Windows)] void J() { }
            }
            """).ShouldBe([4, 6, 9, 11, 14, 15]);
    }

    private static IEnumerable<int> RawSites(string text)
    {
        if (!text.Contains("RunOn", StringComparison.Ordinal) && !text.Contains("Skip", StringComparison.Ordinal))
            yield break;
        var tree = CSharpSyntaxTree.ParseText(text);
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is AttributeSyntax attribute && attribute.Name.GetLastToken().ValueText is "RunOn" or "RunOnAttribute")
            {
                yield return Line(node);
                continue;
            }
            var skip = node switch
            {
                InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } =>
                    call.Expression.GetLastToken().ValueText == "Skip" && call.Name.Identifier.ValueText is "Test" or "When" or "Unless",
                ObjectCreationExpressionSyntax creation => creation.Type.GetLastToken().ValueText == "SkipTestException",
                _ => false,
            };
            if (!skip) continue;
            if (OsGuarded(node))
                yield return Line(node);
        }

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }

    private static bool OsGuarded(SyntaxNode skip)
    {
        static bool OsCheck(SyntaxNode expression) => expression.DescendantTokens().Any(t =>
            t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText is "OperatingSystem" or "OSPlatform" or "IsOSPlatform"
                or "IsWindows" or "IsLinux" or "IsMacOS");

        var member = skip.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
        if (member is null) return false;
        var conditions = skip.Ancestors().TakeWhile(a => a != member).OfType<IfStatementSyntax>().Select(i => i.Condition).ToList();
        if (skip is InvocationExpressionSyntax call && call.ArgumentList.Arguments.Count > 1)
            conditions.Add(call.ArgumentList.Arguments[0].Expression);
        // Includes an early return on the supported host, and switches on the host.
        if (conditions.Count == 0) return OsCheck(member);
        if (conditions.Any(OsCheck)) return true;
        return member.DescendantNodes().OfType<VariableDeclaratorSyntax>().Any(local =>
            local.Initializer is { } value && OsCheck(value)
            && conditions.Any(c => c.DescendantTokens().Any(t => t.ValueText == local.Identifier.ValueText)));
    }
}
