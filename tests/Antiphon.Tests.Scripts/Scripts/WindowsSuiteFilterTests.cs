using System.Reflection;
using Antiphon.Ci;
using Antiphon.Nightly;
using Antiphon.Tests.Application;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// scripts/windows-suite-filter prints one treenode filter from the rc profile.
/// The rows match the nightly reader. Each exclusion segment is (*&amp;(!Name)): MTP 2.2.2
/// excludes those names, and the star is what TUnit 1.44 discovers. A segment with no star
/// is one literal name and lists nothing. No GitHub workflow runs on a Windows host.
/// </summary>
[Category("Unit")]
public sealed class WindowsSuiteFilterTests
{
    private const string AssemblyName = "Antiphon.SessionRunner.Tests";

    [Test]
    public void Shipped_windows_session_runner_matches_the_rc_profile()
    {
        var root = DelegateScriptRunner.RepoRoot;
        var json = File.ReadAllText(NightlyPolicy.PolicyPath(root));
        var policy = NightlyPolicy.Read(root, "").Object;
        var expected = NightlyPolicy.ProfileExclusions(policy, "rc", "session-runner", "windows")
            .Select(Signature)
            .OrderBy(row => row, StringComparer.Ordinal)
            .ToArray();
        var rows = WindowsSuiteFilter.Read(json, "session-runner", "windows", "rc");
        rows.Select(Signature).OrderBy(row => row, StringComparer.Ordinal).ShouldBe(expected);

        var filter = WindowsSuiteFilter.TreeNode(json, "session-runner", "windows", "rc");
        WindowsSuiteFilter.TreeNode(json, "session-runner", "windows", "rc").ShouldBe(filter);
        filter.Length.ShouldBeLessThan(24_000);
        filter.ShouldContain("UnixPtyArgvAdmissionTests");
        filter.ShouldNotContain("LinuxProcFileTests");
        filter.ShouldNotContain("C0824WindowsSlotHolderTests");

        WindowsSuiteFilter.Read(json, "session-runner", "windows", "nightly").ShouldBeEmpty();
        WindowsSuiteFilter.TreeNode(json, "session-runner", "windows", "nightly").ShouldBe("/*/*/*/*");

        var tests = SessionRunnerTests(root);
        var source = tests.Select(test => test.Class + "/" + test.Method).ToHashSet(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.Methods.Count == 0)
                source.Any(name => name.StartsWith(row.Class + "/", StringComparison.Ordinal)).ShouldBeTrue(row.Class);
            foreach (var method in row.Methods)
                source.ShouldContain(row.Class + "/" + method);
        }

        Match(filter, Node("UnixPtyArgvAdmissionTests", "Malformed_inputs_reach_existing_runtime_validation")).ShouldBeFalse();
        Match(filter, Node("AgentPinPublicationTests", "V14_PublicationReplay")).ShouldBeFalse();
        Match(filter, Node("AgentPinWorkspaceStoreTests", "V34_InspectProtocolAdmission")).ShouldBeFalse();
        Match(filter, Node("LinuxProcFileTests", "Reaped_stat_read_is_an_exited_slot_process")).ShouldBeFalse();
        Match(filter, Node("LinuxProcFileTests", "Reaped_stat_read_is_an_exited_slot_process(arg)")).ShouldBeFalse();
        Match(filter, Node("LinuxProcFileTests", "Working_set_still_parses_the_resident_field")).ShouldBeTrue();
        Match(filter, Node("C0824WindowsSlotHolderTests", "Rm_lock_defers_release")).ShouldBeTrue();
        Match(filter, Node("C0824WindowsSlotHolderTests", "Cwd_census_skips_exited_process_with_retained_handle")).ShouldBeTrue();

        var whole = rows.Where(row => row.Methods.Count == 0).Select(row => row.Class).ToHashSet(StringComparer.Ordinal);
        var partial = rows.Where(row => row.Methods.Count > 0 && !whole.Contains(row.Class)).ToArray();
        foreach (var row in rows.Where(row => row.Methods.Count == 0))
            Match(filter, Node(row.Class, "Runs")).ShouldBeFalse(row.Class);
        foreach (var row in partial)
            foreach (var method in row.Methods)
            {
                Match(filter, Node(row.Class, method)).ShouldBeFalse(row.Class + "/" + method);
                Match(filter, Node(row.Class, method + "(arg)")).ShouldBeFalse(row.Class + "/" + method + "(arg)");
            }

        bool Excluded(string cls, string method) =>
            whole.Contains(cls) || partial.Any(row => row.Class == cls && row.Methods.Contains(method));
        var kept = tests.Where(test => !Excluded(test.Class, test.Method)).ToArray();
        kept.ShouldNotBeEmpty();
        var sample = kept[0];
        Match(filter, Node(sample.Class, sample.Method)).ShouldBeTrue(sample.Class + "/" + sample.Method);
        var keptNames = kept.Select(test => test.Method).ToHashSet(StringComparer.Ordinal);
        foreach (var name in partial.SelectMany(row => row.Methods).Distinct(StringComparer.Ordinal))
        {
            keptNames.ShouldNotContain(name);
            keptNames.Any(keptName => keptName.Length > name.Length && keptName.StartsWith(name, StringComparison.Ordinal))
                .ShouldBeFalse(name + " is a prefix of a test the Windows job still runs");
        }
    }

    [Test]
    public void Selection_keeps_unscoped_rows_and_refuses_a_bad_row()
    {
        const string Json = """
            {
              "profiles": {
                "rc": {
                  "requiredSuites": ["session-runner"],
                  "exclusions": [
                    {"suite":"session-runner","class":"WinWhole","platform":"windows","reason":"because","owner":"CARD-1"},
                    {"suite":"session-runner","class":"LinuxOnly","methods":["Stays"],"platform":"linux","reason":"because","owner":"CARD-1"},
                    {"suite":"SESSION-RUNNER","class":"Both","methods":["Shared"],"reason":"because","owner":"CARD-1"},
                    {"suite":"other","class":"Ignored","reason":"because","owner":"CARD-1"},
                    {"suite":"session-runner","class":"b","platform":"windows","reason":"because","owner":"CARD-1"},
                    {"suite":"session-runner","class":"A","platform":"windows","reason":"because","owner":"CARD-1"},
                    {"suite":"session-runner","class":"Partial","methods":["m","B"],"platform":"windows","reason":"because","owner":"CARD-1"}
                  ]
                }
              }
            }
            """;

        var rows = WindowsSuiteFilter.Read(Json, "session-runner", "windows");
        rows.Select(Signature).ShouldBe(new[]
        {
            "WinWhole|",
            "Both|Shared",
            "b|",
            "A|",
            "Partial|m,B",
        });
        WindowsSuiteFilter.TreeNode(Json, "session-runner", "windows").ShouldBe(
            "/*/*/(*&(!A)&(!WinWhole)&(!b))/(*&(!B*)&(!Shared*)&(!m*))");

        const string Blank = """
            {"profiles":{"rc":{"requiredSuites":["x"],"exclusions":[
              {"suite":"other","class":"Blank","platform":"linux","reason":"  ","owner":"CARD-1"}
            ]}}}
            """;
        Should.Throw<InvalidOperationException>(() => WindowsSuiteFilter.Read(Blank, "session-runner", "windows"))
            .Message.ShouldContain("needs reason and owner");

        const string InvalidPlatform = """
            {"profiles":{"rc":{"requiredSuites":["x"],"exclusions":[
              {"suite":"session-runner","class":"Bad","platform":"macos","reason":"because","owner":"CARD-1"}
            ]}}}
            """;
        Should.Throw<InvalidOperationException>(() => WindowsSuiteFilter.Read(InvalidPlatform, "session-runner", "windows"))
            .Message.ShouldContain("invalid platform");
        Should.Throw<InvalidOperationException>(() => WindowsSuiteFilter.Read(Json, "session-runner", "darwin"))
            .Message.ShouldContain("unsupported exclusion platform");

        const string Meta = """
            {"profiles":{"rc":{"requiredSuites":["x"],"exclusions":[
              {"suite":"session-runner","class":"A|B","platform":"windows","reason":"because","owner":"CARD-1"}
            ]}}}
            """;
        Should.Throw<InvalidOperationException>(() => WindowsSuiteFilter.TreeNode(Meta, "session-runner", "windows"))
            .Message.ShouldContain("not a single token");
    }

    [Test]
    public void No_workflow_runs_on_a_windows_host()
    {
        var dir = Path.Combine(DelegateScriptRunner.RepoRoot, ".github", "workflows");
        var workflows = Directory.GetFiles(dir, "*.yml").OrderBy(path => path, StringComparer.Ordinal).ToArray();
        workflows.ShouldNotBeEmpty();
        foreach (var path in workflows)
        {
            foreach (var line in File.ReadAllText(path).ReplaceLineEndings("\n").Split('\n'))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("runs-on:", StringComparison.Ordinal)) continue;
                var host = trimmed["runs-on:".Length..].Trim().Trim('"', '\'');
                var comment = host.IndexOf('#');
                if (comment >= 0) host = host[..comment].Trim();
                host.Contains("windows", StringComparison.OrdinalIgnoreCase)
                    .ShouldBeFalse(Path.GetFileName(path) + " runs on " + host);
            }
        }
    }

    private static string Signature(WindowsSuiteFilter.Row row) => row.Class + "|" + string.Join(",", row.Methods);

    private static string Signature(ExclusionRow row) => row.Class + "|" + string.Join(",", row.Methods ?? []);

    private static string Node(string cls, string method) => "/" + AssemblyName + "/" + AssemblyName + "/" + cls + "/" + method;

    private static bool Match(string filter, string path)
    {
        var platform = AppDomain.CurrentDomain.GetAssemblies().First(assembly => assembly.GetName().Name == "Microsoft.Testing.Platform");
        var type = platform.GetType("Microsoft.Testing.Platform.Requests.TreeNodeFilter")
            ?? throw new InvalidOperationException("TreeNodeFilter is not in the test host");
        var ctor = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [typeof(string)], null)
            ?? throw new InvalidOperationException("TreeNodeFilter has no string constructor");
        var parsed = ctor.Invoke([filter]);
        var bag = Activator.CreateInstance(platform.GetType("Microsoft.Testing.Platform.Extensions.Messages.PropertyBag")!)!;
        var matches = type.GetMethod("MatchesFilter", [typeof(string), bag.GetType()])
            ?? throw new InvalidOperationException("MatchesFilter is missing");
        return (bool)matches.Invoke(parsed, [path, bag])!;
    }

    private static List<(string Class, string Method)> SessionRunnerTests(string root)
    {
        var found = new List<(string Class, string Method)>();
        var dir = Path.Combine(root, "tests", "Antiphon.SessionRunner.Tests");
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                continue;
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            foreach (var method in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (method.Parent is not BaseTypeDeclarationSyntax type) continue;
                if (!method.AttributeLists.SelectMany(list => list.Attributes).Any(IsTest)) continue;
                found.Add((type.Identifier.Text, method.Identifier.Text));
            }
        }

        found.ShouldNotBeEmpty();
        return found;
    }

    private static bool IsTest(AttributeSyntax attribute)
    {
        var leaf = attribute.Name.ToString().Split('.').Last();
        return leaf is "Test" or "TestAttribute";
    }
}
