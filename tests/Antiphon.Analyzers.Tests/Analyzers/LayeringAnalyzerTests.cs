using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1012-ANT1015 (<see cref="LayeringAnalyzer"/>, CARD-1729) on small compilations with their own map and allow list, ported
/// from the synthetic vectors of the old syntax census (C1729LayeringGuardTests, LayeringGuardEngine). The analyzer binds names,
/// so the census's shadowing and ambiguity rules are the compiler's; the vectors stay to show a name that binds to a type is
/// reported and one that binds to anything else is not.
/// </summary>
[Category("Unit")]
public sealed class LayeringAnalyzerTests
{
    private const string Edges = """
        [edges]
        Host -> Core, Persistence, Git, Runners, Integrations, Herdr, Codex, Review, Application
        Application -> Core, Persistence, Herdr, Review
        Herdr -> Core, Persistence
        Codex -> Core, Runners
        Review -> Core, Persistence
        Git -> Core
        Runners -> Core
        Integrations -> Core
        Persistence -> Core
        Core ->
        [rules]
        """;

    private const string Map = Edges + """

        server/host/** Host
        server/core/** Core
        server/app/** Application
        server/git/** Git
        server/runner/** Runners
        server/data/** Persistence
        """;

    private const string NoRows = "strict: true";

    private static readonly MetadataReference[] Platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Where(path => Path.GetFileName(path) is var name && (name.StartsWith("System.", StringComparison.Ordinal)
            || name is "netstandard.dll" or "mscorlib.dll" or "Microsoft.CSharp.dll"))
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();

    private static async Task<string[]> Reported(string allowList, IEnumerable<(string Path, string Source)> files,
        string assembly = "Antiphon.Server", params MetadataReference[] references)
    {
        var compilation = Compile(assembly, files, references);
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new LayeringAnalyzer(Map, allowList)))
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start).Select(Short).ToArray();
    }

    private static MetadataReference Image(CSharpCompilation compilation)
    {
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        emitted.Success.ShouldBeTrue(string.Join("\n", emitted.Diagnostics));
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    private static CSharpCompilation Compile(string assembly, IEnumerable<(string Path, string Source)> files, params MetadataReference[] references)
    {
        var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Source, new CSharpParseOptions(LanguageVersion.Preview), @"C:\repo\" + file.Path));
        var compilation = CSharpCompilation.Create(assembly, trees, Platform.Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable));
        var errors = compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        errors.ShouldBeEmpty("the fixture compiles: " + string.Join("\n", errors.Select(error => error.ToString())));
        return compilation;
    }

    /// <summary>A crossing as the census wrote it (from -> Type @ declaring file or project); any other diagnostic as id and message.</summary>
    private static string Short(Diagnostic diagnostic)
    {
        if (diagnostic.Id != LayeringAnalyzer.CrossingId) return diagnostic.Id + " " + diagnostic.GetMessage();
        var match = Regex.Match(diagnostic.GetMessage(), @"^(\S+) \(\w+\) names (\w+) \(\w+, (\S+)\);");
        match.Success.ShouldBeTrue(diagnostic.GetMessage());
        return match.Groups[1].Value + " -> " + match.Groups[2].Value + " @ " + match.Groups[3].Value;
    }

    [Test]
    public async Task A_core_file_naming_an_application_type_is_reported_unless_listed()
    {
        (await Reported("strict: true\n# slice test\nserver/core/Value.cs -> Svc @ server/app/Svc.cs",
        [
            ("server/app/Svc.cs", "namespace X.App; public class Svc { public static void Run() {} } public class Other {}"),
            ("server/core/Value.cs", "using X.App; namespace X.Core; class Value { Other field; void Run() { Svc.Run(); } }"),
        ])).ShouldBe(["server/core/Value.cs -> Other @ server/app/Svc.cs"]);
        (await Reported(NoRows,
        [
            ("server/app/Svc.cs", "namespace X; public class MarkerAttribute : System.Attribute {} public class Svc {}"),
            ("server/core/Value.cs", "using X; [X.Marker] class Value { string Name() => nameof(Svc); }"),
        ])).ShouldBe(["server/core/Value.cs -> MarkerAttribute @ server/app/Svc.cs", "server/core/Value.cs -> Svc @ server/app/Svc.cs"],
            "an attribute without its suffix and nameof both name the type");
    }

    [Test]
    [Arguments("color-color", "class Value { Svc Svc { get; } }")]
    [Arguments("parameter-color-color", "class Value { void M(Svc Svc) {} }")]
    [Arguments("local-color-color", "class Value { void M() { Svc Svc = null; } }")]
    [Arguments("creation-with-shadowing-member", "class Value { object Svc; object M() => new Svc(); }")]
    [Arguments("qualified-with-shadowing-member", "class Value { object Svc; X.App.Svc Other; }")]
    [Arguments("qualified-expression-with-shadowing-member", "class Value { object Svc; void M() { X.App.Svc.Run(); } }")]
    [Arguments("global-qualified-with-shadowing-member", "class Value { object Svc; global::X.App.Svc Other; }")]
    [Arguments("qualified-with-own-nested-type", "class Value { class Svc {} X.App.Svc Other; }")]
    [Arguments("static-call-shadow-elsewhere", "class Value { void M(int Svc) {} void N() => Svc.Run(); }")]
    [Arguments("property-of-other-class", "class Other { int Svc { get; } } class Value { void M() => Svc.Run(); }")]
    [Arguments("enum-member-elsewhere", "enum Other { Svc } class Value { int M() => Svc.K; }")]
    [Arguments("nameof-shadow-elsewhere", "class Other { int Svc; } class Value { string M() => nameof(Svc); }")]
    [Arguments("not-pattern-shadow-elsewhere", "class Other { int Svc; } class Value { bool M(object o) => o is not Svc; }")]
    [Arguments("or-pattern-shadow-elsewhere", "class Other { int Svc; } class Value { bool M(object o) => o is Svc or string; }")]
    [Arguments("switch-pattern-shadow-elsewhere", "class Other { int Svc; } class Value { int M(object o) => o switch { Svc => 1, _ => 0 }; }")]
    [Arguments("positional-parameter-of-other-record", "class Value { static int M(dynamic h) => h.Kind == Svc.K ? 1 : 0; } record Dto(string Svc);")]
    [Arguments("local-of-other-member", "class Value { void M() { int Svc = 0; } void N() => Svc.Run(); }")]
    [Arguments("local-of-sibling-block", "class Value { void M() { { int Svc = 0; } Svc.Run(); } }")]
    [Arguments("pattern-of-other-member", "class Value { bool M(object o) => o is int Svc; void N() => Svc.Run(); }")]
    [Arguments("lambda-parameter-elsewhere", "class Value { object M() => (int Svc) => Svc; void N() => Svc.Run(); }")]
    [Arguments("type-parameter-elsewhere", "class Other<Svc> {} class Value { Svc field; }")]
    public async Task A_name_that_binds_to_the_type_is_reported_whatever_else_shares_it(string label, string text) =>
        (await Reported(NoRows, [SvcFile, ("server/core/Value.cs", "using X.App; " + text)]))
            .ShouldBe(["server/core/Value.cs -> Svc @ server/app/Svc.cs"], label);

    [Test]
    public async Task A_using_static_or_an_alias_names_the_type_and_the_alias_is_reported_where_it_is_used()
    {
        (await Reported(NoRows, [SvcFile, ("server/core/Value.cs", "using static X.App.Svc; class Value { void N() => Run(); }")]))
            .ShouldBe(["server/core/Value.cs -> Svc @ server/app/Svc.cs"]);
        (await Reported(NoRows, [SvcFile, ("server/core/Value.cs", "using Alias = X.App.Svc; class Value { Alias field; Alias Other; }")]))
            .ShouldBe(["server/core/Value.cs -> Svc @ server/app/Svc.cs", "server/core/Value.cs -> Svc @ server/app/Svc.cs"]);
    }

    private static readonly (string Path, string Source) SvcFile =
        ("server/app/Svc.cs", "namespace X.App; public class Svc { public const int K = 1; public static void Run() {} }");

    [Test]
    public async Task Allowed_edges_listed_rows_comments_strings_and_own_declarations_are_not_reported()
    {
        (await Reported("strict: true\n# slice test\nserver/app/Listed.cs -> GitType @ server/git/GitType.cs",
        [
            ("server/host/Entry.cs", "class Entry { GitType g; Runner r; Service s; }"),
            ("server/core/Value.cs", "class Value {} enum Status { Pending }"),
            ("server/core/Member.cs", "class Member { Status status = Status.Pending; dynamic value; object Read() { object Outcome() => value.Outcome; return Outcome(); } }"),
            ("server/core/Comment.cs", "// Service\n/* Service */\n/// <see cref=\"Service\"/>\n#region Service\nclass Comment {}\n#endregion"),
            ("server/core/String.cs", "class Text { string s = \"Service\"; char c = 'S'; }"),
            ("server/core/Nested.cs", "class Outer { class Nested {} Nested field; }"),
            ("server/app/Service.cs", "class Service { Value v; Store s; } class Pending {} class Outcome {} class Nested {}"),
            ("server/app/Listed.cs", "class Listed { GitType field; }"),
            ("server/git/GitType.cs", "class GitType { Value v; }"),
            ("server/runner/Runner.cs", "class Runner {}"),
            ("server/data/Store.cs", "class Store {}"),
        ])).ShouldBeEmpty();
    }

    [Test]
    [Arguments("initializer-member", "class Value { object M() => new Holder { Kind = 0 }; }")]
    [Arguments("with-member", "class Value { object M(Holder value) => value with { Status = true }; }")]
    [Arguments("named-argument", "class Value { void M() { F(Active: true); } void F(bool Active) {} }")]
    [Arguments("property-pattern", "class Value { bool M(Holder value) => value is { Status: true }; }")]
    [Arguments("attribute-member", "[Marker(Kind = 0)] class Value {}")]
    public async Task Member_labels_are_not_type_references(string label, string text)
    {
        (await Reported(NoRows,
        [
            ("server/app/Members.cs", "class Kind {} class Active {} class Status {}"),
            ("server/core/Holder.cs", "record Holder { public int Kind { get; init; } public bool Status { get; init; } } class MarkerAttribute : System.Attribute { public int Kind { get; set; } }"),
            ("server/core/Value.cs", text),
        ])).ShouldBeEmpty(label);
    }

    [Test]
    [Arguments("value-member", "class Value { dynamic Svc; object M() => Svc.Run(); }")]
    [Arguments("property", "class Value { dynamic Svc { get; } object M() => Svc.Run(); }")]
    [Arguments("parameter", "class Value { object M(dynamic Svc) => Svc.Run(); }")]
    [Arguments("local", "class Value { object M() { dynamic Svc = null; return Svc.Run(); } }")]
    [Arguments("local-function", "class Value { object M() { int Svc() => 1; return Svc(); } }")]
    [Arguments("lambda-parameter", "class Value { object M() => (dynamic Svc) => Svc.Run(); }")]
    [Arguments("pattern-variable", "class Value { bool M(object o) => o is int Svc && Svc > 0; }")]
    [Arguments("switch-variable", "class Value { int M(object o) => o switch { int Svc => Svc, _ => 0 }; }")]
    [Arguments("primary-parameter", "class Value(int Svc) { int M() => Svc; }")]
    [Arguments("enum-member", "enum Value { Svc = 1, Other = Svc }")]
    [Arguments("foreach-variable", "class Value { void M(int[] xs) { foreach (var Svc in xs) { F(Svc); } } void F(int x) {} }")]
    [Arguments("catch-variable", "class Value { void M() { try {} catch (System.Exception Svc) { F(Svc); } } void F(object x) {} }")]
    [Arguments("generic-type-parameter", "class Value<Svc> { Svc field; object M() => default(Svc); }")]
    [Arguments("generic-method-parameter", "class Value { Svc M<Svc>(Svc s) => s; }")]
    public async Task A_name_an_enclosing_declaration_binds_is_not_reported(string label, string text)
    {
        (await Reported(NoRows, [("server/app/Svc.cs", "class Svc {}"), ("server/core/Value.cs", text)])).ShouldBeEmpty(label);
    }

    [Test]
    public async Task Nested_types_usings_and_partial_types_bind_like_the_compiler()
    {
        const string Owner = "namespace X.App; public class Owner { public sealed record Group(int Id); }";
        (await Reported(NoRows, [("server/app/Owner.cs", Owner),
            ("server/core/C.cs", "using System.Text.RegularExpressions; namespace X.Core; class C { int Count(Group g) => 0; }")]))
            .ShouldBeEmpty("a nested type counts only where its container is in scope");
        (await Reported(NoRows, [("server/app/Owner.cs", Owner), ("server/core/D.cs", "namespace X.Core; class D : X.App.Owner { Group g; }")]))
            .ShouldBe(["server/core/D.cs -> Owner @ server/app/Owner.cs", "server/core/D.cs -> Group @ server/app/Owner.cs"]);

        (string, string)[] readers = [("server/core/A.cs", "namespace X.Core; public class Reader {}"), ("server/app/B.cs", "namespace X.App; public class Reader {}")];
        (await Reported(NoRows, [.. readers, ("server/core/C.cs", "using X.App; namespace X.Client; class C { Reader field; }")]))
            .ShouldBe(["server/core/C.cs -> Reader @ server/app/B.cs"], "the using picks the Application reader");
        (await Reported(NoRows, [.. readers, ("server/core/C.cs", "using X.Core; namespace X.Client; class C { Reader field; }")]))
            .ShouldBeEmpty("the using picks the Core reader");
        (await Reported(NoRows, [.. readers, ("server/app/Usings.cs", "global using X.App;"), ("server/core/C.cs", "namespace X.Client; class C { Reader field; }")]))
            .ShouldBe(["server/core/C.cs -> Reader @ server/app/B.cs"], "a global using in another file");
        (await Reported(NoRows,
        [
            ("server/app/Reader.Part.cs", "namespace X.App; partial class Reader {}"),
            ("server/app/Reader.cs", "namespace X.App; partial class Reader {}"),
            ("server/core/C.cs", "using X.App; class C { Reader field; }"),
        ])).ShouldBe(["server/core/C.cs -> Reader @ server/app/Reader.cs"], "a partial type is one type, declared by the file named for it");
    }

    [Test]
    public async Task Another_server_project_takes_its_layer_and_project_references_wider_than_the_edges_are_reported()
    {
        // A project reference reaches the compiler as an assembly image, without the referenced project's source locations.
        var persistence = Image(Compile("Antiphon.Server.Persistence", [("server/data/Store.cs", "namespace X.Data; public class Store {}")]));
        var git = Image(Compile("Antiphon.Server.Git", [("server/git/Repo.cs", "namespace X.Git; public class Repo {}")]));
        (await Reported(NoRows,
        [
            ("server/host/Entry.cs", "class Entry { X.Git.Repo r; X.Data.Store s; }"),
            ("server/app/Service.cs", "class Service { X.Git.Repo r; X.Data.Store s; }"),
            ("server/core/Value.cs", "class Value { X.Data.Store s; }"),
        ], "Antiphon.Server", persistence, git)).ShouldBe([
            "server/app/Service.cs -> Repo @ Antiphon.Server.Git",
            "server/core/Value.cs -> Store @ Antiphon.Server.Persistence",
        ]);
        (await Reported(NoRows,
        [
            ("server/runner/Lease.cs", "class Lease { X.Data.Store s; }"),
            ("src/Antiphon.Server.Runners/Extra.cs", "public class Extra {}"),
            ("server/runner/Uses.cs", "class Uses { Extra e; }"),
        ], "Antiphon.Server.Runners", persistence)).ShouldBe(["server/runner/Lease.cs -> Store @ Antiphon.Server.Persistence"],
            "Runners references Persistence; the edge does not allow it; a file outside server/ takes the project's layer");
    }

    [Test]
    public async Task Stale_rows_unmapped_files_and_split_partial_types_are_reported()
    {
        (await Reported("strict: true\n# slice test\nserver/core/Value.cs -> Svc @ server/app/Svc.cs\nserver/git/Absent.cs -> Svc @ server/app/Svc.cs",
        [
            ("server/core/Value.cs", "class Value {}"),
            ("server/app/Svc.cs", "class Svc {}"),
            ("server/other/Unknown.cs", "class Unknown {}"),
            ("server/core/Reader.cs", "partial class Reader {}"),
            ("server/app/Reader.cs", "partial class Reader {}"),
            ("server/Migrations/Baseline.cs", "class Baseline { Svc s; }"),
            // A file the server links from outside server/ (..\scripts\lib\...): the path resolves, so it is not a server file.
            ("server/../scripts/lib/Build.cs", "class Build { Svc s; }"),
        ])).ShouldBe([
            "ANT1014 partial type Reader has parts in layers Application and Core; keep a type's parts in one layer",
            "ANT1013 server/core/Value.cs no longer names Svc; delete its row from src/Antiphon.Analyzers/Layering/allowlist.txt",
            "ANT1014 server/other/Unknown.cs matches no rule in src/Antiphon.Analyzers/Layering/layers.txt; add it to a rule",
        ]);
    }

    [Test]
    public async Task A_map_or_allow_list_that_does_not_parse_is_reported_and_nothing_else_is_checked()
    {
        (await Reported("# slice test\nserver/core/Value.cs -> Svc @ server/app/Svc.cs",
            [("server/app/Svc.cs", "class Svc {}"), ("server/core/Value.cs", "class Value { Svc s; }")]))
            .ShouldBe(["ANT1015 src/Antiphon.Analyzers/Layering/allowlist.txt: missing-mode-header"]);
    }

    [Test]
    public async Task A_test_project_is_not_checked()
    {
        (await Reported(NoRows, [("server/app/Svc.cs", "class Svc {}"), ("server/core/Value.cs", "class Value { Svc s; }")], "Antiphon.Server.Git.Tests"))
            .ShouldBeEmpty();
    }

    [Test]
    public void The_parsers_name_each_problem()
    {
        const string Row = "server/core/Value.cs -> Svc @ server/app/Svc.cs";
        (string Text, string Error)[] lists =
        [
            ("# slice test\n" + Row, "missing-mode-header"),
            ("strict: false\n# slice test\n" + Row, "missing-mode-header"),
            ("strict: true\n" + Row, "ungrouped-row:" + Row),
            ("strict: true\n# slice test\n" + Row + "\n" + Row, "duplicate-row:" + Row),
            ("strict: true\n# slice test\nnot a row", "malformed-row:not a row"),
        ];
        foreach (var (text, error) in lists)
            LayerAllowList.Parse(text).Errors.ShouldContain(error, text);
        var rows = LayerAllowList.Parse("strict: true\r\n# slice P0-A\r\n# a comment\r\n" + Row + "\r\n").Rows;
        rows.Select(row => (row.Slice, row.ToString())).ShouldBe([("P0-A", Row)]);

        LayerMap.Parse(Map).Errors.ShouldBeEmpty();
        (string Text, string Error)[] maps =
        [
            (Map + "\nserver/x/** Nowhere", "malformed-rule:server/x/** Nowhere"),
            (Map + "\nserver/{a,b/** Core", "malformed-rule:server/{a,b/** Core"),
            (Map + "\nserver/../x/** Core", "malformed-rule:server/../x/** Core"),
            (Map.Replace("Core ->", "Core -> Nowhere"), "malformed-edge:Core -> Nowhere"),
            (Map.Replace("Git -> Core", ""), "missing-edges:Git"),
            ("Core ->\n" + Map, "unknown-map-section:Core ->"),
        ];
        foreach (var (text, error) in maps)
            LayerMap.Parse(text).Errors.ShouldContain(error, error);

        var map = LayerMap.Parse(Map + "\nserver/missing/** Git");
        map.LayerOf("server/app/Deep/Svc.cs").ShouldBe("Application");
        map.LayerOf("server/elsewhere/Svc.cs").ShouldBeNull();
        map.DeadRules(["server/host/A.cs", "server/core/A.cs", "server/app/A.cs", "server/git/A.cs", "server/runner/A.cs", "server/data/A.cs"])
            .ShouldBe(["server/missing/**"]);
        map.MayDepend("Application", "Persistence").ShouldBeTrue();
        map.MayDepend("Runners", "Persistence").ShouldBeFalse();
    }
}
