using System.Diagnostics;
using System.Text;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using TUnit.Core;
using static Antiphon.Tests.Scripts.CensusCases;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class LinuxOnlyCensusLexerTests
{
    private const string M = "[NLO(\"x\")] class MarkedTests { }";
    private const string U = "[NLO(\"x\")] class UnlistedTests { }";
    private const string Unlisted = "fixture|UnlistedTests|";
    private const string Missing = "row-without-marker:" + Marked;
    private const string Nested = "$\"{$\"{x:D2}\"}\"";

    private static string FollowedByMarker(string expression) =>
        "class Holder { string S(int x) => " + expression + "; }\n" + M;

    [Test]
    [Arguments("01 flat format", "$\"{x:D2}\"")]
    [Arguments("02 quoted separator", "$\"{string.Join(\", \", x)}\"")]
    [Arguments("03 regular regular", Nested)]
    [Arguments("04 verbatim regular", "$@\"{$\"{x:D2}\"}\"")]
    [Arguments("05 regular verbatim", "$\"{$@\"{x:D2}\"}\"")]
    [Arguments("06 regular raw", "$\"{$\"\"\"{x:D2}\"\"\"}\"")]
    [Arguments("07 raw regular", "$$\"\"\"{{ $\"{x:D2}\" }}\"\"\"")]
    [Arguments("08 raw raw", "$$\"\"\"{{ $\"\"\"{x:D2}\"\"\" }}\"\"\"")]
    [Arguments("09 initializer", "$\"{$\"{new[] { x }[0]:D2}\"}\"")]
    public void FindsLaterMarker(string name, string expression)
    {
        using var cases = new CensusCases();
        cases.Check(name, FollowedByMarker(expression));
        cases.Rows.ShouldAllPass(1);
    }

    [Test]
    public void Rc21MethodAndNeighbours()
    {
        using var cases = new CensusCases();
        cases.Check("rc21", """
            class C0824WorkspaceSlotServerTests
            {
                string Diagnostic() => ""
                    + $"phases=[{string.Join(", ", phases.TakeLast(8).Select(item => $"{item.At:O} {item.Phase}"))}], ";
                [NLO("CARD-2061: observes a real /proc working-directory holder")]
                public async Task C2061_SettledQuarantineRoundTripWithLinuxHolder(CancellationToken ct) { }
            }
            """, ["server-runner-settlement|C0824WorkspaceSlotServerTests|C2061_SettledQuarantineRoundTripWithLinuxHolder"],
            path: "tests/Antiphon.Server.RunnerSettlement.Tests/Application/C0824WorkspaceSlotServerTests.cs", policy: ShippedIn("server-runner-settlement", "C0824WorkspaceSlotServerTests"));

        foreach (var (name, expression) in new[] { ("flat", "$\"{x:D2}\""), ("nested", Nested) })
            cases.Check(name, $$"""
                class Neighbours
                {
                    [NLO("x")]
                    public void Before() { }
                    string S(int x) => {{expression}};
                    [NLO("x")]
                    public void After() { }
                    [NLO("x")]
                    public void Last() { }
                }
                """, ["fixture|Neighbours|After,Before,Last"]);
        cases.Rows.ShouldAllPass(3);
    }

    [Test]
    public void LiteralBoundaries()
    {
        using var cases = new CensusCases();
        (string Name, string Expression)[] expressions =
        [
            ("at-first", "@$\"{{ \"\"{x}\"\" }}\""),
            ("dollar-first", "$@\"{D[@\"k\"]}\""),
            ("escaped", "$\"{{ \\\"{x}\\\" }}\""),
            ("raw", "$$\"\"\"\n{ {{n,6:000}} }\n\"\"\""),
            ("longer-delimiters", "$$$\"\"\"\"\n\"\"\" {{{x}}}\n\"\"\"\""),
            ("deep", "$\"{$\"{$\"{x}\"}\"}\""),
            ("comment-char", "$\"{x /* } */ + '}'}\""),
            ("alignment-ternary", "$\"{(x > 0 ? x : -x),6:D2}\""),
            ("raw-format", "$$\"\"\"{{n,6:000}}\"\"\""),
            ("route", "$\"`{code.Content.Replace(@\"\\|\", \"|\", StringComparison.Ordinal)}`\""),
            ("codec", "$\"Probe.Class{@class}\""),
        ];
        foreach (var (name, expression) in expressions)
            cases.Check(name, FollowedByMarker(expression));

        const string z = "tests/Antiphon.Tests/ZetaTests.cs";
        const string start = "namespace Fixture;\n\npublic sealed class ZetaTests\n{\n";
        var empty = Shipped();
        cases.Check("first-close", start + "    int x = 2 /* outer /* inner */\n    * 3; [NLO(\"y\")] public void M() { }\n}",
            [], [], [$"marker-noncanonical:{z}:6"], z, empty);
        cases.Check("quoted-dollars", start + "    string V = \"" + new string('$', 131072) + "\";\n    [NLO(\"x\")]\n    public void M() { }\n}",
            [], ["antiphon|ZetaTests|M"], ["marker-without-row:antiphon|ZetaTests|M"], z, empty);

        cases.Check("raw-lookalike", "class C { string V = \"\"\"\n" + M + "\n\"\"\"; }",
            markers: [], problems: [$"marker-noncanonical:{P}:2", Missing]);
        cases.Check("record", "[NLO(\"x\")] record Outer;", ["fixture|Outer|"]);
        cases.Check("struct", "record Outer {\n[NLO(\"x\")] struct Inner { }\n}", ["fixture|Inner|"]);
        cases.Check("method", "record Outer {\nstruct Inner {\n    [NLO(\"x\")] public void RunInner() { }\n}\n}",
            ["fixture|Inner|RunInner"]);
        cases.Check("field", "class C {\n[NLO(\"x\")] int n; }", [], [], [$"marker-unparsed:{P}:2"]);
        cases.Check("multiple", "\n[NLO(\"x\"), Test] class C { }", [], [], [$"marker-noncanonical:{P}:2"]);
        cases.Check("split", "\n[NLO(\n\"x\")] class C { }", [], [], [$"marker-noncanonical:{P}:2"]);
        cases.Rows.ShouldAllPass(expressions.Length + 9);
    }

    [Test]
    public void FirstPhysicalFailure()
    {
        using var cases = new CensusCases();
        (string Name, string Text, string Id)[] broken =
        [
            ("regular", "class C { string V = \"open", "CS1010"),
            ("verbatim", "class C { string V = @\"open", "CS1039"),
            ("raw", "class C { string V = \"\"\"\ncontent", "CS8997"),
            ("block", "/* open", "CS1035"),
            ("hole", "class C { string V = $\"{123", "CS8076"),
            ("illegal-format", "class C { string V = $$\"\"\"{{n,6:\"items\"}}\"\"\"; }", "CS8076"),
        ];
        const string mapped = "\n#line 700 \"other.cs\"\n";
        foreach (var (name, text, id) in broken)
        foreach (var bom in new[] { false, true })
        foreach (var prefix in new[] { false, true })
        {
            var error = $"lexer-failure:{P}:3:{id}";
            cases.Check($"{name}-bom{bom}-marked{prefix}", (prefix ? M : "// NLO") + mapped + text,
                markers: prefix ? [Marked] : [], problems: prefix ? [error] : [error, Missing], bom: bom);
        }
        string[] expected = [$"lexer-failure:{P}:3:CS1525", Missing];
        cases.Check("two-errors", "// NLO" + mapped + "class Bad { string X = ; }\nclass Worse { int Y = ; }\n" + M,
            markers: [], problems: expected);
        cases.Check("incomplete-owner", "// NLO\n[NLO(\"x\")]\nclass MarkedTests { string X = ; }",
            markers: [], problems: expected);
        cases.Rows.ShouldAllPass(26);
    }

    [Test]
    public void OriginalMustParse()
    {
        using var cases = new CensusCases();
        cases.Check("both-arms", M + "\nclass Broken {\n#if WINDOWS\nstring Win = ;\n#else\nstring Unix = ;\n#endif\n}",
            problems: [$"lexer-failure:{P}:6:CS1525"]);
        cases.Check("project-symbol", M + "\n#if NET9_0_OR_GREATER\nclass Broken { string Value = ; }\n#endif",
            problems: [$"lexer-failure:{P}:3:CS1525"]);
        cases.Rows.ShouldAllPass(2);
    }

    [Test]
    public void DormantArms()
    {
        using var cases = new CensusCases();
        string[] both = [Marked, Unlisted];
        string[] uncovered = ["marker-without-row:" + Unlisted];
        cases.Check("nested-else", M + "\n#if false\n#if false\nclass Spare { }\n#else\n" + U + "\n#endif\n#endif",
            markers: both, problems: uncovered);
        cases.Check("sibling-elif", M + "\n#if false\nclass Spare { }\n#elif false\n" + U + "\n#endif",
            markers: both, problems: uncovered);
        cases.Check("both", "#if true\n" + M + "\n#else\n" + U + "\n#endif", both);
        const string mixed = "#if A\n" + U + "\n#elif !B && C\n[NLO(\"x\")] class FirstTests { }\n"
            + "[NLO(\"x\")] class SecondTests { }\n#else\n" + M + "\n#endif";
        string[] all = [Unlisted, "fixture|FirstTests|", "fixture|SecondTests|", Marked];
        cases.Check("mixed", mixed, all);
        cases.Check("mixed-crlf", mixed, all, bom: true);
        cases.Check("no-replay", "class Noise { string S = \"NLO\"; }\n" + mixed, all, problems: [$"marker-noncanonical:{P}:1"]);
        cases.Check("method", "class C {\n#if A\n    [NLO(\"x\")] public void Run() { }\n#endif\n}", ["fixture|C|Run"]);
        cases.Rows.ShouldAllPass(7);
    }

    [Test]
    public void ConditionalBoundaries()
    {
        using var cases = new CensusCases();
        cases.Check("unfinished", "#if false\nstring s = \"open\n#endif\n" + M);
        cases.Check("net9", "#if !NET9_0_OR_GREATER\n#error need .NET 9\n#endif\n" + M);
        cases.Check("release", "#if DEBUG || WINDOWS || !RELEASE || !NET9_0 || !ANTIPHON_NATIVE_LINUX || !ANTIPHON_NATIVE_WINDOWS || !ANTIPHON_NATIVE_MACOS\n"
            + "class Broken { string V = ; }\n#endif\n" + M);
        cases.Check("messages", "#error message\n#warning message\n" + M);
        cases.Check("inactive", "#if false\n" + M + "\n#endif");
        string[] expected = [$"marker-noncanonical:{P}:3", Missing];
        const string end = "\n#endif\nclass MarkedTests { }";
        cases.Check("comment", "#if WINDOWS\n/*\n" + M + "\n*/" + end, markers: [], problems: expected);
        cases.Check("raw", "#if WINDOWS\nclass C { string V = \"\"\"\n" + M + "\n\"\"\"; }" + end, markers: [], problems: expected);
        cases.Rows.ShouldAllPass(7);
    }

    [Test]
    public void UnresolvedIsAnError()
    {
        using var cases = new CensusCases();
        static string Refusal(int line) => $"unsupported-conditional-marker:{P}:{line}";
        cases.Check("review-2-hidden-endif", """
            [NLO("x")] partial class ListedTests {}
            #if DEBUG
            class UnlistedTests { /*
            #endif
            partial class ListedTests {
            // */
            #if DEBUG
                [NLO("x")] public void Run() {}
            #endif
            }
            #if !DEBUG
            /*
            #endif
            // */
            #endif
            """, ["fixture|ListedTests|"], problems: [Refusal(8)]);
        // A different lexical state is enough to refuse, even if the apparent type is unchanged.
        foreach (var (name, open, close) in new[]
        {
            ("block", "/*", "*/"),
            ("verbatim", "string s = @\"", "\";"),
            ("raw", "string s = \"\"\"", "\"\"\";"),
        })
        {
            cases.Check("conditional-" + name, $$"""
                class Owner {
                #if DEBUG
                {{open}}
                #endif
                #if DEBUG
                {{close}}
                    [NLO("x")] public void Run() {}
                #endif
                }
                """, [], [], [Refusal(7)]);
        }
        cases.Check("active-hidden-directives", """
            #if RELEASE
            /*
            #endif
            #if RELEASE
            */
            class Owner {
                [NLO("x")] public void Run() {}
            }
            #endif
            """, [], [], [Refusal(7)]);
        cases.Check("partial-alternatives", """
            partial class ListedTests {}
            #if DEBUG
            partial class ListedTests {
            #elif OTHER
            partial class OtherTests {
            #else
            partial class UnlistedTests {
            #endif
            #if OUTER
            #if INNER
                [NLO("x")] public void Run() {}
            #endif
            #endif
            }
            """, [], [], [Refusal(11)]);
        cases.Check("conditional-outer-type", """
            #if DEBUG
            class First {
            #else
            class Second {
            #endif
                class Inner {
                    [NLO("x")] public void Run() {}
                }
            }
            """, [], [], [Refusal(7)]);
        cases.Check("conditional-member-kind", """
            class Owner {
                [NLO("x")] public int Value
            #if DEBUG
                { get; }
            #else
                () => 0;
            #endif
            }
            """, [], [], [Refusal(2)]);
        cases.Check("literal-directives-before-owner", """"
            class Owner {
                // #if DEBUG
                /*
                #else
                */
                string verbatim = @"
                #elif OTHER
                ";
                string raw = """
                    #endif
                    """;
            #if OUTER
            #if INNER
            #elif OTHER
            #else
                // #endif
                [NLO("x")] public void Run() {}
            #endif
            #endif
            }
            """", ["fixture|Owner|Run"]);
        cases.Check("broken-view", "#if false\nclass Broken { string V = ; }\n" + M + "\n#endif",
            [], [], [$"lexer-failure:{P}:2:CS1525"]);
        const string split = "[NLO(\"x\")]\n#if WINDOWS\nclass A { }\n#else\nclass B { }\n#endif";
        cases.Check("split", split, [], [], [Refusal(1)]);
        cases.Check("wrapped", "#if false\n" + split + "\n#endif", [], [], [Refusal(2)]);
        cases.Check("header", "#if WINDOWS\nclass A {\n#else\nclass B {\n#endif\n    [NLO(\"x\")] public void M() { }\n}",
            [], [], [Refusal(6)]);
        cases.Check("separate-debug-blocks", """
            [NLO("x")] class ListedTests {
            #if DEBUG
            }
            class UnlistedTests {
            #endif
            #if DEBUG
                [NLO("x")] public void Run() {}
            #endif
            }
            """, ["fixture|ListedTests|"], problems: [Refusal(7)]);
        cases.Check("active-method-conditional-nesting", """
            class Outer {
            #if DEBUG
                record Inner {
            #endif
                [NLO("x")] public void Run() {}
            #if DEBUG
                }
            #endif
            }
            """, [], [], [Refusal(5)]);
        cases.Check("partial-header", """
            partial class A {}
            partial class A
            #if OTHER
            {}
            partial class B
            #endif
            {
            #if FIRST
            #elif OTHER
                [NLO("x")] public void Run() {}
            #endif
            }
            """, [], [], [Refusal(10)]);
        cases.Check("nested-partial-else", """
            #if DEBUG
            class Outer {
                partial struct Inner {}
                partial struct Inner {
            #region Methods
            #if OTHER
            #if EXTRA
                    void Spare() {}
            #endif
            #else
                    [NLO("x")] public void Run() {}
            #endif
            #endregion
                }
            }
            #endif
            """, ["fixture|Inner|Run"]);
        cases.Check("changed-structure", "#if false\nclass C { const string X = \"\"\"\n#if true\n" + M + "\n#endif\n\"\"\"; }\n#endif",
            [], [], [Refusal(4)]);

        var arms = Enumerable.Range(1, 257).Select(i => $"#if false\n[NLO(\"x\")] class C{i} {{ }}\n#endif").ToArray();
        cases.Check("over-cap", string.Join("\n", arms), [], [], [Refusal(770)]);
        arms[0] = "#if false\n// NLO\n[NLO(\"x\")] class C1 { }\n#endif";
        cases.Check("at-cap", string.Join("\n", arms.Take(256)), Enumerable.Range(1, 256).Select(i => $"fixture|C{i}|").ToArray());
        cases.Check("unrelated", "#if A || B || C || D || E || F || G || H || I\n#endif\n#if false\n" + M + "\n#endif");
        cases.Rows.ShouldAllPass(21);
    }
}

/// <summary>Private input trees and an ordered, multiplicity-sensitive oracle shared by the lexer and corpus cases.</summary>
internal sealed class CensusCases : IDisposable
{
    internal const string P = "tests/LexerCases.cs";
    internal const string Marked = "fixture|MarkedTests|";
    private static readonly Lazy<ExecutionPolicy> Real = new(() => NightlyPlanCases.Policy().Object);
    private static readonly ExecutionPolicy Default = Fixture([Marked]);
    private readonly NightlyFixture _fixture = NightlyFixture.Create("c2300");
    internal NightlyCaseRows Rows { get; } = new();

    internal static ExecutionPolicy Shipped(params string[] classes) => ShippedIn("antiphon", classes);

    internal static ExecutionPolicy ShippedIn(string suite, params string[] classes)
    {
        var policy = Real.Value;
        var rows = policy.Profiles["rc"].Exclusions.Where(r => r.Suite == suite && classes.Contains(r.Class)).ToArray();
        return WithRows(policy.Suites[suite], rows);
    }

    private static ExecutionPolicy Fixture(string[] keys) =>
        WithRows(new PolicySuite { Id = "fixture", Project = "tests/Fixture.csproj" }, keys.Select(key =>
        {
            var parts = key.Split('|');
            return new ProfileExclusion
            {
                Suite = parts[0], Class = parts[1], Methods = parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries),
                Platform = "windows", Owner = "CARD-2300", Reason = "Linux-only by construction: fixture."
            };
        }).ToArray());

    private static ExecutionPolicy WithRows(PolicySuite suite, ProfileExclusion[] rows) => new()
    {
        Suites = new() { [suite.Id] = suite },
        Profiles = new() { ["rc"] = new PolicyProfile { Exclusions = rows } }
    };

    internal void Check(string name, string source, string[]? rows = null, string[]? markers = null,
        string[]? problems = null, string path = P, ExecutionPolicy? policy = null, bool bom = false)
    {
        var text = source.Replace("NLO", LinuxOnlyCensus.Name, StringComparison.Ordinal);
        if (bom) text = text.ReplaceLineEndings("\r\n");
        CheckFiles(name, [(path, text)], rows ?? [Marked], markers ?? rows ?? [Marked], problems ?? [],
            policy ?? (rows == null ? Default : Fixture(rows)), bom);
    }

    internal void Corpus(string name, (string Path, string Text)[] files, string[] keys, ExecutionPolicy? policy = null) =>
        CheckFiles(name, files, keys, keys, [], policy ?? Fixture(keys), false);

    private void CheckFiles(string name, (string Path, string Text)[] files, string[] rows, string[] markers,
        string[] problems, ExecutionPolicy policy, bool bom)
    {
        var root = _fixture.PathOf(name);
        foreach (var (path, text) in files)
        {
            var start = Stopwatch.GetTimestamp();
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text, new UTF8Encoding(bom));
            Console.WriteLine($"{name} write {path} ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}");
        }
        var clock = Stopwatch.StartNew();
        var actual = LinuxOnlyCensus.Run(root, policy, null);
        var runMs = clock.Elapsed.TotalMilliseconds;
        var differences = new List<string>();
        void Compare(string label, string[] expected, string[] found)
        {
            if (!expected.SequenceEqual(found, StringComparer.Ordinal))
                differences.Add($"{label} expected [{string.Join("; ", expected)}] got [{string.Join("; ", found)}]");
        }
        Compare("rows", rows, actual.RowKeys);
        Compare("keys", markers, actual.MarkerKeys);
        Compare("paths", markers.Length == 0 ? [] : files.Select(f => f.Path).ToArray(), actual.MarkerFiles);
        Compare("problems", problems, actual.Problems);
        if (actual.Ok != (problems.Length == 0)) differences.Add($"Ok expected {problems.Length == 0} got {actual.Ok}");
        Rows.Check(differences.Count == 0, name, string.Join("\n", differences));
        Console.WriteLine($"{name} censusMs={runMs:F3} compareMs={clock.Elapsed.TotalMilliseconds - runMs:F3}");
    }

    public void Dispose()
    {
        var start = Stopwatch.GetTimestamp();
        _fixture.Dispose();
        Console.WriteLine($"disposeMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}");
    }
}
