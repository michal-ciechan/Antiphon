using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-0621. The roster is read from the tests, not a hand-kept list: each row is a phrase a test
/// requires in a <c>server/Bundles/**/*.md</c> file, and the class that requires it. Running this
/// class prints the rows, and prints an asserted phrase that stands in a bundle but could not be
/// traced as possibly pinned. Bundle prose is not a source of the list.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class BundlePinnedPhraseRosterTests
{
    [Test]
    public void direct_read_should_contain_is_a_pin()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    Read("server/Bundles/stage-code.md").ShouldContain("slot=");
                }
            }
            """);

        pins.ShouldBe([Pin("server/Bundles/stage-code.md", "slot=")]);
    }

    [Test]
    public void path_segments_and_a_local_are_a_pin()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    var code = ReadCollapsed("server", "Bundles", "stage-review.md");
                    code.ShouldContain("checkpoint-tool run");
                }
            }
            """);

        pins.ShouldBe([Pin("server/Bundles/stage-review.md", "checkpoint-tool run")]);
    }

    [Test]
    public void argument_rows_pin_only_bundle_paths()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                [Arguments("server/Bundles/delegate-basics.md")]
                [Arguments("AGENTS.md")]
                public void T(string relative)
                {
                    Read(relative).ShouldContain("one build at a time");
                }
            }
            """);

        pins.ShouldBe([Pin("server/Bundles/delegate-basics.md", "one build at a time")]);
    }

    [Test]
    public void ternary_on_the_path_selects_the_bundle_phrases()
    {
        var pins = Pins("""
            public class Sample
            {
                static readonly string[] BundlePhrases = ["only-bundle"];
                static readonly string[] Phrases = ["only-agents", "server2"];

                [Test]
                [Arguments("server/Bundles/orchestrator.md")]
                [Arguments("AGENTS.md")]
                public void T(string relative)
                {
                    var text = Read(relative);
                    var expected = relative == "server/Bundles/orchestrator.md" ? BundlePhrases : Phrases;
                    foreach (var phrase in expected)
                        text.ShouldContain(phrase);
                }
            }
            """, Read);

        pins.ShouldBe([Pin("server/Bundles/orchestrator.md", "only-bundle")]);

        static string? Read(string path) => path == "server/Bundles/orchestrator.md"
            ? "only-bundle and also server2"
            : null;
    }

    [Test]
    public void switch_cases_keep_each_bundle_phrases()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                [Arguments("server/Bundles/delegate-basics.md")]
                [Arguments("server/Bundles/orchestrator.md")]
                public void T(string relative)
                {
                    var text = Read(relative);
                    switch (relative)
                    {
                        case "server/Bundles/delegate-basics.md":
                            text.ShouldContain("only-basics");
                            return;
                        case "server/Bundles/orchestrator.md":
                            text.ShouldContain("only-orchestrator");
                            return;
                    }
                }
            }
            """, Read);

        pins.ShouldBe([
            Pin("server/Bundles/delegate-basics.md", "only-basics"),
            Pin("server/Bundles/orchestrator.md", "only-orchestrator"),
        ]);

        static string? Read(string path) => path switch
        {
            "server/Bundles/delegate-basics.md" => "only-basics only-orchestrator",
            "server/Bundles/orchestrator.md" => "only-basics only-orchestrator",
            _ => null,
        };
    }

    [Test]
    public void composed_role_pins_the_file_that_holds_the_phrase()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    Compose(AgentTaskRole.Code).ShouldContain("only-in-stage");
                    Compose(AgentTaskRole.Code).ShouldContain("only-in-basics");
                    Compose(AgentTaskRole.Code).ShouldContain("only-in-fragment");
                }

                static string Compose(AgentTaskRole role) =>
                    InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, role)).Text;
            }
            """, Read);

        pins.ShouldBe([
            Pin("server/Bundles/Fragments/git-common.md", "only-in-fragment"),
            Pin("server/Bundles/delegate-basics.md", "only-in-basics"),
            Pin("server/Bundles/stage-code.md", "only-in-stage"),
        ]);

        static string? Read(string path) => path switch
        {
            "server/Bundles/stage-code.md" => "only-in-stage",
            "server/Bundles/delegate-basics.md" => "only-in-basics {{GIT-COMMON}}",
            "server/Bundles/Fragments/git-common.md" => "only-in-fragment",
            _ => null,
        };
    }

    [Test]
    public void helper_require_pins_the_bundle_the_caller_read()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    Require(Read("server/Bundles/delegate-basics.md"), "Parking will not autosave");
                }

                static void Require(string text, string phrase) => text.ShouldContain(phrase);
            }
            """);

        pins.ShouldBe([Pin("server/Bundles/delegate-basics.md", "Parking will not autosave")]);
    }

    [Test]
    public void absence_assertions_and_comments_are_not_pins()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    var text = Read("server/Bundles/stage-code.md");
                    // text.ShouldContain("hidden");
                    text.ShouldContain("kept");
                    text.ShouldNotContain("absent");
                }
            }
            """);

        pins.ShouldBe([Pin("server/Bundles/stage-code.md", "kept")]);
    }

    [Test]
    public void concatenated_const_is_one_phrase()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    const string detection = "alpha " + "beta";
                    Read("server/Bundles/check-interpreter.md").ShouldContain(detection);
                }
            }
            """);

        pins.ShouldBe([Pin("server/Bundles/check-interpreter.md", "alpha beta")]);
    }

    [Test]
    public void loop_over_text_sources_pins_the_phrase_on_each_bundle()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    var stage = InstructionBundles.TextOf(InstructionBundles.StageCode);
                    var composed = InstructionBundleComposer.Compose(
                        InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Code)).Text;
                    foreach (var text in new[] { stage, composed })
                        text.ShouldContain("actual tested SHA");
                }
            }
            """, Read);

        pins.ShouldBe([Pin("server/Bundles/stage-code.md", "actual tested SHA")]);

        static string? Read(string path) => path == "server/Bundles/stage-code.md" ? "actual tested SHA" : null;
    }

    [Test]
    public void catalog_indexer_pins_the_named_bundle()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    InstructionBundles.All["orchestrator"].Text
                        .ShouldContain("Source Markdown is the default deliverable");
                }
            }
            """, Read);

        pins.ShouldBe([Pin(
            "server/Bundles/orchestrator.md", "Source Markdown is the default deliverable")]);

        static string? Read(string path) => path == "server/Bundles/orchestrator.md"
            ? "Source Markdown is the default deliverable"
            : null;
    }

    [Test]
    public void forwarded_contract_pins_the_bundle_it_equals()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    Diagnosis.Contract.ShouldBe(InstructionBundles.TextOf(InstructionBundles.Diagnose));
                    Diagnosis.Contract.ShouldContain("the request is the whole input.");
                    DelegationReportFormatter.OrchestratorContract.ShouldBe(
                        InstructionBundles.TextOf(InstructionBundles.Orchestrator));
                    DelegationReportFormatter.OrchestratorContract.ShouldContain("Delegate everything else");
                }
            }
            """, Read);

        pins.ShouldBe([
            Pin("server/Bundles/diagnose.md", "the request is the whole input."),
            Pin("server/Bundles/orchestrator.md", "Delegate everything else"),
        ]);

        static string? Read(string path) => path switch
        {
            "server/Bundles/diagnose.md" => "the request is the whole input.",
            "server/Bundles/orchestrator.md" => "Delegate everything else",
            _ => null,
        };
    }

    [Test]
    public void loop_over_bundle_file_names_pins_each_file()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    foreach (var name in new[] { "stage-code.md", "stage-plan.md", "stage-mutation.md" })
                    {
                        var text = File.ReadAllText(Path.Combine(RepoRoot(), "server", "Bundles", name));
                        text.ShouldContain("Omit --platform unless OS needed");
                    }
                }
            }
            """, Read);

        pins.ShouldBe([
            Pin("server/Bundles/stage-code.md", "Omit --platform unless OS needed"),
            Pin("server/Bundles/stage-mutation.md", "Omit --platform unless OS needed"),
            Pin("server/Bundles/stage-plan.md", "Omit --platform unless OS needed"),
        ]);

        static string? Read(string path) => path is "server/Bundles/stage-code.md"
            or "server/Bundles/stage-plan.md" or "server/Bundles/stage-mutation.md"
            ? "Omit --platform unless OS needed"
            : null;
    }

    [Test]
    public void untraced_phrase_standing_in_a_bundle_is_possibly_pinned()
    {
        var pins = Pins("""
            public class Sample
            {
                [Test]
                public void T()
                {
                    Other.Helper.ShouldContain("stands-in-bundle");
                    Other.Helper.ShouldContain("missing-from-bundles");
                    var text = File.ReadAllTextAsync("server/Bundles/stage-code.md").Result;
                    text.ShouldContain("async-only phrase");
                }
            }
            """,
            path => path == "server/Bundles/orchestrator.md"
                ? "stands-in-bundle is here, and so is async-only phrase"
                : null,
            ["server/Bundles/orchestrator.md"]);

        pins.ShouldBe([
            Pin(BundlePinnedPhraseScanner.PossibleFile, "async-only phrase"),
            Pin(BundlePinnedPhraseScanner.PossibleFile, "stands-in-bundle"),
        ]);
    }

    [Test]
    public void files_that_do_not_mention_bundles_are_not_read()
    {
        BundlePinnedPhraseScanner.MentionsBundleInstruction(
            "text.ShouldContain(\"slot=\");").ShouldBeFalse();
        BundlePinnedPhraseScanner.MentionsBundleInstruction(
            "Read(\"server/Bundles/stage-code.md\")").ShouldBeTrue();
        BundlePinnedPhraseScanner.MentionsBundleInstruction(
            "InstructionBundleComposer.Compose()").ShouldBeTrue();
        BundlePinnedPhraseScanner.PossiblePinLimits.ShouldBe(
            "helpers or constants in another class; the other part of a partial class; IndexOf; ReadAllTextAsync");
    }

    [Test]
    public void role_bundle_map_matches_for_delegate()
    {
        var root = Antiphon.Tests.Infrastructure.DockerStackDocuments.RepoRoot;
        var bundles = File.ReadAllText(Path.Combine(root, "server", "Application", "Services", "InstructionBundles.cs"));
        bundles.ShouldContain("[Orchestrator, DelegateBasics]");
        bundles.ShouldContain("[StageKeyFor(role), DelegateBasics]");
        bundles.ShouldContain("[DelegateBasics]");
        foreach (var (member, key) in new (string Member, string Key)[]
        {
            ("DelegateBasics", "delegate-basics"),
            ("Orchestrator", "orchestrator"),
            ("StageInvestigate", "stage-investigate"),
            ("StagePlan", "stage-plan"),
            ("StageTestDesign", "stage-test-design"),
            ("StageCode", "stage-code"),
            ("StageMutation", "stage-mutation"),
            ("StageReview", "stage-review"),
        })
            bundles.ShouldContain($"public const string {member} = \"{key}\"");

        var roles = File.ReadAllText(Path.Combine(root, "server", "Domain", "Enums", "AgentTaskEnums.cs"));
        roles.ShouldContain("role is AgentTaskRole.Investigate");
        roles.ShouldContain("or AgentTaskRole.Plan");
        roles.ShouldContain("or AgentTaskRole.TestDesign");
        roles.ShouldContain("or AgentTaskRole.Code");
        roles.ShouldContain("or AgentTaskRole.Review");
        roles.ShouldContain("or AgentTaskRole.Mutation");
    }

    [Test]
    public void roster_lists_each_phrase_a_test_pins_in_a_bundle_file()
    {
        var root = Antiphon.Tests.Infrastructure.DockerStackDocuments.RepoRoot;
        var separator = Path.DirectorySeparatorChar;
        var self = Path.GetFullPath(Path.Combine(
            root, "tests", "Antiphon.Tests.Invariants", "BundlePinnedPhraseRosterTests.cs"));
        var sources = Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
                && !path.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
                && !string.Equals(Path.GetFullPath(path), self, StringComparison.Ordinal))
            .Select(path => (Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllText(path)))
            .Where(source => source.Item2.Contains("ShouldContain", StringComparison.Ordinal)
                && BundlePinnedPhraseScanner.MentionsBundleInstruction(source.Item2))
            .ToArray();
        sources.Length.ShouldBeGreaterThan(10, "test sources that contain a phrase assertion");

        var bundleFiles = Directory.EnumerateFiles(
                Path.Combine(root, "server", "Bundles"), "*.md", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .ToArray();
        var pins = BundlePinnedPhraseScanner.Scan(sources, path =>
        {
            var absolute = Path.Combine(root, path.Replace('/', separator));
            return File.Exists(absolute) ? File.ReadAllText(absolute) : null;
        }, bundleFiles);

        Console.WriteLine("POSSIBLY-PINNED-LIMITS\t" + BundlePinnedPhraseScanner.PossiblePinLimits);
        foreach (var pin in pins)
        {
            if (pin.File == BundlePinnedPhraseScanner.PossibleFile)
                Console.WriteLine($"POSSIBLY-PINNED\t{pin.ClassName}\t{pin.Phrase}");
            else
                Console.WriteLine($"BUNDLE-PIN\t{pin.File}\t{pin.ClassName}\t{pin.Phrase}");
        }

        pins.Count(pin => pin.File != BundlePinnedPhraseScanner.PossibleFile).ShouldBeGreaterThan(
            369, "the forms the review named are traced, on top of the previous roster");

        Has(pins, "server/Bundles/stage-code.md", "InstructionBundleTests", "actual tested SHA")
            .ShouldBeTrue("foreach over bundle texts must keep the stage-code source of \"actual tested SHA\"");
        Has(pins, "server/Bundles/orchestrator.md", "ChannelOutboundContractTests", "Source Markdown is the default deliverable")
            .ShouldBeTrue("InstructionBundles.All[key] must pin orchestrator.md");
        Has(pins, "server/Bundles/diagnose.md", "InstructionBundleTests", "the request is the whole input.")
            .ShouldBeTrue("Diagnosis.Contract must follow TextOf to diagnose.md");
        Has(pins, "server/Bundles/output-distiller.md", "InstructionBundleTests", "NEVER invent, round, rename or paraphrase")
            .ShouldBeTrue("OutputDistillation.Contract must follow TextOf to output-distiller.md");
        Has(pins, "server/Bundles/orchestrator.md", "InstructionBundleTests", "Delegate everything else")
            .ShouldBeTrue("OrchestratorContract must follow TextOf to orchestrator.md");
        Has(pins, "server/Bundles/stage-code.md", "TaskPlatformGuidanceTests", "Omit --platform unless OS needed")
            .ShouldBeTrue("a filename loop must pin stage-code.md");
        Has(pins, "server/Bundles/stage-plan.md", "TaskPlatformGuidanceTests", "Omit --platform unless OS needed")
            .ShouldBeTrue("a filename loop must pin stage-plan.md");
        Has(pins, "server/Bundles/stage-mutation.md", "TaskPlatformGuidanceTests", "Omit --platform unless OS needed")
            .ShouldBeTrue("a filename loop must pin stage-mutation.md");

        Has(pins, "server/Bundles/stage-code.md", "CheckpointManifestDocumentationTests", "slot=")
            .ShouldBeTrue("CheckpointManifestDocumentationTests was renamed or split, or \"slot=\" in server/Bundles/stage-code.md was reworded: update this anchor.");
        Has(pins, "server/Bundles/orchestrator.md", "StandingPipelinePolicyDocumentationTests", "never exceed the lower effective cap")
            .ShouldBeTrue("StandingPipelinePolicyDocumentationTests was renamed or split, or \"never exceed the lower effective cap\" in server/Bundles/orchestrator.md was reworded: update this anchor.");
        Has(pins, "server/Bundles/stage-code.md", "ScopedVerificationInstructionTests",
                "Closed rows plus the named affected integration classes; the Unit lane is nightly/rc.")
            .ShouldBeTrue("ScopedVerificationInstructionTests was renamed or split, or the composed stage-code phrase was reworded: update this anchor.");
        Has(pins, "server/Bundles/delegate-basics.md", "PostLandMutationContractTests", "SOURCELANDING MUTATION EXCEPTION")
            .ShouldBeTrue("PostLandMutationContractTests was renamed or split, or \"SOURCELANDING MUTATION EXCEPTION\" in server/Bundles/delegate-basics.md was reworded: update this anchor.");
    }

    private static bool Has(
        IReadOnlyList<BundlePinnedPhraseScanner.Pin> pins, string file, string className, string phrase) =>
        pins.Any(pin => pin.File == file && pin.ClassName == className
            && pin.Phrase.Contains(phrase, StringComparison.Ordinal));

    private static BundlePinnedPhraseScanner.Pin Pin(string file, string phrase) => new(file, "Sample", phrase);

    private static IReadOnlyList<BundlePinnedPhraseScanner.Pin> Pins(
        string source, Func<string, string?>? read = null, IEnumerable<string>? bundleFiles = null) =>
        BundlePinnedPhraseScanner.Scan([("snippet.cs", source)], read, bundleFiles);
}

/// <summary>
/// Reads test source and names each verbatim phrase a containment assertion requires in a
/// <c>server/Bundles/**/*.md</c> file. Composition follows <c>InstructionBundles.ForDelegate</c>:
/// an orchestrator carries orchestrator plus delegate-basics, a stage worker carries that stage
/// plus delegate-basics, and a composed bundle pulls in the fragment its <c>{{NAME}}</c> names.
/// A phrase asserted in a bundle file that this trace cannot place is returned as
/// <see cref="PossibleFile"/>. The trace stops at a helper or constant in another class, the other
/// part of a partial class, <c>IndexOf</c>, and <c>ReadAllTextAsync</c>.
/// </summary>
internal static class BundlePinnedPhraseScanner
{
    internal readonly record struct Pin(string File, string ClassName, string Phrase);

    internal const string PossibleFile = "possibly-pinned";

    internal const string PossiblePinLimits =
        "helpers or constants in another class; the other part of a partial class; IndexOf; ReadAllTextAsync";

    const int MinPhraseLength = 4;
    const string Basics = "server/Bundles/delegate-basics.md";
    const string OrchestratorFile = "server/Bundles/orchestrator.md";

    static readonly Regex Placeholder = new(@"\{\{([A-Z][A-Z0-9-]{1,31})\}\}", RegexOptions.CultureInvariant);
    static readonly Regex KeyPattern = new("^[a-z0-9-]+$", RegexOptions.CultureInvariant);

    static readonly Dictionary<string, string> StageFiles = new(StringComparer.Ordinal)
    {
        ["Investigate"] = "server/Bundles/stage-investigate.md",
        ["Plan"] = "server/Bundles/stage-plan.md",
        ["TestDesign"] = "server/Bundles/stage-test-design.md",
        ["Code"] = "server/Bundles/stage-code.md",
        ["Mutation"] = "server/Bundles/stage-mutation.md",
        ["Review"] = "server/Bundles/stage-review.md",
    };

    static readonly HashSet<string> Specialists = new(StringComparer.Ordinal) { "Check", "Distill", "Diagnose" };

    internal static bool MentionsBundleInstruction(string source) =>
        source.Contains("Bundles", StringComparison.Ordinal)
        || source.Contains("InstructionBundle", StringComparison.Ordinal);

    internal static IReadOnlyList<Pin> Scan(
        IEnumerable<(string RelativePath, string Source)> sources,
        Func<string, string?>? readBundle = null,
        IEnumerable<string>? bundleFiles = null)
    {
        var bundleTexts = new List<string>();
        if (readBundle != null && bundleFiles != null)
        {
            foreach (var file in bundleFiles)
            {
                var text = readBundle(file);
                if (!string.IsNullOrEmpty(text))
                    bundleTexts.Add(Collapse(text));
            }
        }

        var pins = new HashSet<Pin>();
        var options = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None);
        foreach (var (path, source) in sources)
        {
            if (!source.Contains("ShouldContain", StringComparison.Ordinal))
                continue;
            var root = CSharpSyntaxTree.ParseText(source, options, path).GetRoot();
            foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                foreach (var pin in new Walker(type, readBundle, bundleTexts).Collect())
                    pins.Add(pin);
            }
        }

        return pins
            .OrderBy(pin => pin.File, StringComparer.Ordinal)
            .ThenBy(pin => pin.ClassName, StringComparer.Ordinal)
            .ThenBy(pin => pin.Phrase, StringComparer.Ordinal)
            .ToArray();
    }

    static string Collapse(string text)
    {
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }

    static bool Contains(string? text, string phrase)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        var collapsed = Collapse(text);
        return collapsed.Contains(phrase, StringComparison.Ordinal)
            || collapsed.Contains(phrase, StringComparison.OrdinalIgnoreCase);
    }

    static bool ExtractBundle(string text, out string file)
    {
        file = "";
        if (string.IsNullOrEmpty(text))
            return false;
        var normalised = text.Replace('\\', '/');
        var start = normalised.IndexOf("server/Bundles/", StringComparison.Ordinal);
        if (start < 0)
            return false;
        var relative = normalised[start..];
        var end = relative.IndexOfAny(['"', '\'', ' ', ')', ',']);
        if (end >= 0)
            relative = relative[..end];
        if (!relative.EndsWith(".md", StringComparison.Ordinal) || relative.Contains("..", StringComparison.Ordinal))
            return false;
        file = relative;
        return true;
    }

    static string Kebab(string member)
    {
        var kebab = Regex.Replace(member, "([a-z0-9])([A-Z])", "$1-$2").ToLowerInvariant();
        return KeyPattern.IsMatch(kebab) ? kebab : "";
    }

    static string SimpleName(NameSyntax name) => name switch
    {
        QualifiedNameSyntax qualified => qualified.Right.Identifier.Text,
        IdentifierNameSyntax identifier => identifier.Identifier.Text,
        GenericNameSyntax generic => generic.Identifier.Text,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.Text,
        _ => name.ToString(),
    };

    static string TypeName(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.Text,
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        GenericNameSyntax generic => generic.Identifier.Text,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.Text,
        _ => "",
    };

    static string MethodName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.Text,
        GenericNameSyntax generic => generic.Identifier.Text,
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        MemberBindingExpressionSyntax member => member.Name.Identifier.Text,
        _ => "",
    };

    static string? StringLiteral(ExpressionSyntax? expression)
    {
        if (expression is LiteralExpressionSyntax literal
            && literal.IsKind(SyntaxKind.StringLiteralExpression)
            && literal.Token.Value is string text)
            return text;
        return null;
    }

    sealed class Sym
    {
        public HashSet<string> RawFiles { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ComposedFiles { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Phrases { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Roles { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Kinds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Keys { get; } = new(StringComparer.Ordinal);
        public HashSet<int> DirectTextParams { get; } = new();
        public HashSet<int> PathBackedTextParams { get; } = new();
        public HashSet<int> PhraseParams { get; } = new();
        public HashSet<int> RoleParams { get; } = new();
        public int? ParamIndex { get; set; }
        public Conditional? WhenPath { get; set; }

        public static Sym Phrase(string text)
        {
            var sym = new Sym();
            sym.Phrases.Add(text);
            return sym;
        }

        public static Sym Parameter(int index) => new() { ParamIndex = index };

        public bool IsPhraseOnly =>
            Phrases.Count > 0
            && RawFiles.Count == 0
            && ComposedFiles.Count == 0
            && Roles.Count == 0
            && Kinds.Count == 0
            && Keys.Count == 0
            && DirectTextParams.Count == 0
            && PathBackedTextParams.Count == 0
            && PhraseParams.Count == 0
            && RoleParams.Count == 0
            && ParamIndex == null
            && WhenPath == null;
    }

    sealed class Conditional
    {
        public int PathParam { get; init; }
        public string EqualsPath { get; init; } = "";
        public Sym WhenEqual { get; init; } = new();
        public Sym Otherwise { get; init; } = new();
    }

    sealed class PinSite
    {
        public Sym Receiver { get; init; } = new();
        public Sym Phrase { get; init; } = new();
    }

    sealed class Summary
    {
        public List<PinSite> Sites { get; } = [];
        public Sym Return { get; set; } = new();
        public bool IsTest { get; set; }
        public List<IReadOnlyList<Sym>> ArgumentRows { get; } = [];
    }

    sealed class Walker
    {
        readonly ClassDeclarationSyntax _type;
        readonly Func<string, string?>? _readBundle;
        readonly Dictionary<string, Sym> _fields = new(StringComparer.Ordinal);
        readonly Dictionary<string, Summary> _methods = new(StringComparer.Ordinal);
        readonly Dictionary<string, Sym> _locals = new(StringComparer.Ordinal);
        readonly Dictionary<string, Summary> _localFunctions = new(StringComparer.Ordinal);
        readonly Dictionary<int, Sym> _overrides = new();
        readonly Dictionary<string, Sym> _forwards = new(StringComparer.Ordinal);
        readonly HashSet<string> _analyzing = new(StringComparer.Ordinal);
        readonly HashSet<string> _traced = new(StringComparer.Ordinal);
        readonly HashSet<string> _untraced = new(StringComparer.Ordinal);
        readonly List<string> _bundleTexts;
        List<PinSite> _sites = [];
        Sym _return = new();

        public Walker(ClassDeclarationSyntax type, Func<string, string?>? readBundle, List<string> bundleTexts)
        {
            _type = type;
            _readBundle = readBundle;
            _bundleTexts = bundleTexts;
        }

        public IEnumerable<Pin> Collect()
        {
            for (var pass = 0; pass < 2; pass++)
            {
                foreach (var field in _type.Members.OfType<FieldDeclarationSyntax>())
                {
                    foreach (var variable in field.Declaration.Variables)
                    {
                        if (variable.Initializer == null)
                            continue;
                        _fields[variable.Identifier.Text] = Eval(variable.Initializer.Value);
                    }
                }
            }

            var methods = _type.Members.OfType<MethodDeclarationSyntax>().ToArray();
            for (var pass = 0; pass < 4; pass++)
            {
                foreach (var method in methods)
                    AnalyzeMethod(method);
            }

            var pins = new List<Pin>();
            foreach (var method in methods)
            {
                var key = Key(method.Identifier.Text, method.ParameterList.Parameters.Count);
                if (!_methods.TryGetValue(key, out var summary) || !summary.IsTest)
                    continue;
                var rows = summary.ArgumentRows.Count == 0
                    ? new List<IReadOnlyList<Sym>> { Array.Empty<Sym>() }
                    : summary.ArgumentRows;
                foreach (var row in rows)
                    Emit(summary.Sites, row, pins);
            }

            _untraced.ExceptWith(_traced);
            if (_bundleTexts.Count > 0)
            {
                foreach (var phrase in _untraced)
                {
                    if (_bundleTexts.Any(text => text.Contains(phrase, StringComparison.Ordinal)
                        || text.Contains(phrase, StringComparison.OrdinalIgnoreCase)))
                        pins.Add(new Pin(PossibleFile, _type.Identifier.Text, phrase));
                }
            }

            return pins;
        }

        void AnalyzeMethod(MethodDeclarationSyntax method)
        {
            _localFunctions.Clear();
            var functions = method.DescendantNodes().OfType<LocalFunctionStatementSyntax>().ToArray();
            for (var pass = 0; pass < 3; pass++)
            {
                foreach (var function in functions)
                {
                    var summary = AnalyzeBody(
                        function.Identifier.Text,
                        function.ParameterList,
                        function.Body,
                        function.ExpressionBody,
                        function.AttributeLists);
                    _localFunctions[Key(function.Identifier.Text, function.ParameterList.Parameters.Count)] = summary;
                }
            }

            var methodSummary = AnalyzeBody(
                method.Identifier.Text,
                method.ParameterList,
                method.Body,
                method.ExpressionBody,
                method.AttributeLists);
            _methods[Key(method.Identifier.Text, method.ParameterList.Parameters.Count)] = methodSummary;
        }

        Summary AnalyzeBody(
            string name,
            ParameterListSyntax parameters,
            BlockSyntax? body,
            ArrowExpressionClauseSyntax? expressionBody,
            SyntaxList<AttributeListSyntax> attributes)
        {
            var key = Key(name, parameters.Parameters.Count);
            _analyzing.Add(key);
            var savedLocals = _locals.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            var savedSites = _sites;
            var savedReturn = _return;
            _locals.Clear();
            _sites = [];
            _return = new Sym();
            for (var index = 0; index < parameters.Parameters.Count; index++)
                _locals[parameters.Parameters[index].Identifier.Text] = Sym.Parameter(index);

            if (body != null)
                Visit(body);
            else if (expressionBody != null)
                _return = Eval(expressionBody.Expression);

            var summary = new Summary { Return = _return, IsTest = HasAttribute(attributes, "Test") };
            summary.Sites.AddRange(_sites);
            if (summary.IsTest)
                summary.ArgumentRows.AddRange(ArgumentRows(attributes));

            _locals.Clear();
            foreach (var pair in savedLocals)
                _locals[pair.Key] = pair.Value;
            _sites = savedSites;
            _return = savedReturn;
            _analyzing.Remove(key);
            return summary;
        }

        static string Key(string name, int arity) => name + "#" + arity.ToString(System.Globalization.CultureInfo.InvariantCulture);

        static bool HasAttribute(SyntaxList<AttributeListSyntax> lists, string name) =>
            lists.SelectMany(list => list.Attributes).Any(attribute => SimpleName(attribute.Name) == name);

        static List<IReadOnlyList<Sym>> ArgumentRows(SyntaxList<AttributeListSyntax> lists)
        {
            var rows = new List<IReadOnlyList<Sym>>();
            foreach (var attribute in lists.SelectMany(list => list.Attributes))
            {
                if (SimpleName(attribute.Name) is not ("Arguments" or "ArgumentsAttribute"))
                    continue;
                if (attribute.ArgumentList == null)
                    continue;
                var row = new List<Sym>();
                foreach (var argument in attribute.ArgumentList.Arguments)
                {
                    var text = StringLiteral(argument.Expression);
                    row.Add(text == null ? new Sym() : Sym.Phrase(text));
                }

                rows.Add(row);
            }

            return rows;
        }

        void Emit(List<PinSite> sites, IReadOnlyList<Sym> arguments, List<Pin> pins)
        {
            foreach (var site in sites)
            {
                var receiver = Substitute(site.Receiver, arguments);
                var phrase = Finish(Substitute(site.Phrase, arguments), arguments);
                var resolved = receiver.RawFiles.Count > 0 || receiver.ComposedFiles.Count > 0;
                foreach (var text in phrase.Phrases)
                {
                    var collapsed = Collapse(text);
                    if (collapsed.Length < MinPhraseLength)
                        continue;
                    if (!resolved)
                    {
                        _untraced.Add(collapsed);
                        continue;
                    }

                    _traced.Add(collapsed);
                    foreach (var file in receiver.RawFiles)
                        Accept(file, composed: false, collapsed, pins);
                    foreach (var file in receiver.ComposedFiles)
                        Accept(file, composed: true, collapsed, pins);
                }
            }
        }

        void Accept(string file, bool composed, string phrase, List<Pin> pins)
        {
            if (!composed)
            {
                if (_readBundle == null || Contains(_readBundle(file), phrase))
                    pins.Add(new Pin(file, _type.Identifier.Text, phrase));
                return;
            }

            if (_readBundle == null)
            {
                pins.Add(new Pin(file, _type.Identifier.Text, phrase));
                return;
            }

            var text = _readBundle(file);
            if (Contains(text, phrase))
            {
                pins.Add(new Pin(file, _type.Identifier.Text, phrase));
                return;
            }

            if (text == null)
                return;
            foreach (Match match in Placeholder.Matches(text))
            {
                var fragment = "server/Bundles/Fragments/" + match.Groups[1].Value.ToLowerInvariant() + ".md";
                if (Contains(_readBundle(fragment), phrase))
                    pins.Add(new Pin(fragment, _type.Identifier.Text, phrase));
            }
        }

        Sym Substitute(Sym body, IReadOnlyList<Sym> arguments)
        {
            var result = Copy(body);
            result.DirectTextParams.Clear();
            result.PathBackedTextParams.Clear();
            result.PhraseParams.Clear();
            result.RoleParams.Clear();
            result.ParamIndex = null;
            result.WhenPath = null;

            foreach (var index in body.DirectTextParams)
            {
                if (index < arguments.Count)
                    MergeText(result, arguments[index]);
            }

            foreach (var index in body.PathBackedTextParams)
            {
                if (index < arguments.Count)
                    MergePathBacked(result, arguments[index]);
            }

            foreach (var index in body.PhraseParams)
            {
                if (index < arguments.Count)
                    MergePhrases(result, arguments[index]);
            }

            foreach (var index in body.RoleParams)
            {
                if (index < arguments.Count)
                    ApplyRole(result, arguments[index]);
            }

            if (body.ParamIndex is int param && param < arguments.Count)
                MergeAll(result, arguments[param]);

            if (body.WhenPath is { } conditional)
                result.WhenPath = new Conditional
                {
                    PathParam = Remap(conditional.PathParam, arguments),
                    EqualsPath = conditional.EqualsPath,
                    WhenEqual = Substitute(conditional.WhenEqual, arguments),
                    Otherwise = Substitute(conditional.Otherwise, arguments),
                };

            return result;
        }

        static int Remap(int index, IReadOnlyList<Sym> arguments) =>
            index < arguments.Count && arguments[index].ParamIndex is int remapped ? remapped : index;

        Sym Finish(Sym phrase, IReadOnlyList<Sym> arguments)
        {
            if (phrase.WhenPath is not { } conditional)
                return phrase;
            string? actual = null;
            if (conditional.PathParam < arguments.Count)
                actual = arguments[conditional.PathParam].Phrases.FirstOrDefault();
            var chosen = actual == conditional.EqualsPath ? conditional.WhenEqual : conditional.Otherwise;
            var result = Copy(phrase);
            result.WhenPath = null;
            MergePhrases(result, chosen);
            return result;
        }

        static void MergeText(Sym target, Sym source)
        {
            target.RawFiles.UnionWith(source.RawFiles);
            target.ComposedFiles.UnionWith(source.ComposedFiles);
            target.DirectTextParams.UnionWith(source.DirectTextParams);
            target.PathBackedTextParams.UnionWith(source.PathBackedTextParams);
            if (source.ParamIndex is int index)
                target.DirectTextParams.Add(index);
        }

        static void MergePathBacked(Sym target, Sym source)
        {
            foreach (var phrase in source.Phrases)
            {
                if (ExtractBundle(phrase, out var file))
                    target.RawFiles.Add(file);
            }

            foreach (var key in source.Keys)
            {
                if (KeyPattern.IsMatch(key))
                    target.RawFiles.Add("server/Bundles/" + key + ".md");
            }

            target.PathBackedTextParams.UnionWith(source.PathBackedTextParams);
            if (source.ParamIndex is int index)
                target.PathBackedTextParams.Add(index);
        }

        static void MergePhrases(Sym target, Sym source)
        {
            target.Phrases.UnionWith(source.Phrases);
            target.PhraseParams.UnionWith(source.PhraseParams);
            if (source.ParamIndex is int index)
                target.PhraseParams.Add(index);
            if (source.WhenPath != null && target.WhenPath == null)
                target.WhenPath = source.WhenPath;
        }

        static void ApplyRole(Sym target, Sym role)
        {
            foreach (var name in role.Roles)
            {
                if (StageFiles.TryGetValue(name, out var file))
                    target.ComposedFiles.Add(file);
            }

            if (role.ParamIndex is int index)
                target.RoleParams.Add(index);
            target.RoleParams.UnionWith(role.RoleParams);
        }

        static void MergeAll(Sym target, Sym source)
        {
            MergeText(target, source);
            MergePhrases(target, source);
            target.Roles.UnionWith(source.Roles);
            target.Kinds.UnionWith(source.Kinds);
            target.Keys.UnionWith(source.Keys);
            ApplyRole(target, source);
        }

        static Sym Copy(Sym source)
        {
            var copy = new Sym { ParamIndex = source.ParamIndex, WhenPath = source.WhenPath };
            copy.RawFiles.UnionWith(source.RawFiles);
            copy.ComposedFiles.UnionWith(source.ComposedFiles);
            copy.Phrases.UnionWith(source.Phrases);
            copy.Roles.UnionWith(source.Roles);
            copy.Kinds.UnionWith(source.Kinds);
            copy.Keys.UnionWith(source.Keys);
            copy.DirectTextParams.UnionWith(source.DirectTextParams);
            copy.PathBackedTextParams.UnionWith(source.PathBackedTextParams);
            copy.PhraseParams.UnionWith(source.PhraseParams);
            copy.RoleParams.UnionWith(source.RoleParams);
            return copy;
        }

        void Visit(SyntaxNode? node)
        {
            if (node == null)
                return;
            switch (node)
            {
                case BlockSyntax block:
                    foreach (var child in block.Statements)
                        Visit(child);
                    break;
                case LocalFunctionStatementSyntax:
                    break;
                case LocalDeclarationStatementSyntax declaration:
                    Bind(declaration.Declaration);
                    break;
                case ExpressionStatementSyntax expression:
                    Eval(expression.Expression);
                    break;
                case ReturnStatementSyntax { Expression: { } value }:
                    _return = Union(_return, Eval(value));
                    break;
                case IfStatementSyntax ifStatement:
                    VisitIf(ifStatement);
                    break;
                case SwitchStatementSyntax switchStatement:
                    VisitSwitch(switchStatement);
                    break;
                case ForEachStatementSyntax loop:
                    VisitForEach(loop);
                    break;
                case ForStatementSyntax loop:
                    if (loop.Declaration != null)
                        Bind(loop.Declaration);
                    Visit(loop.Statement);
                    break;
                case WhileStatementSyntax loop:
                    Visit(loop.Statement);
                    break;
                case DoStatementSyntax loop:
                    Visit(loop.Statement);
                    break;
                case TryStatementSyntax tryStatement:
                    Visit(tryStatement.Block);
                    foreach (var catchClause in tryStatement.Catches)
                        Visit(catchClause.Block);
                    if (tryStatement.Finally != null)
                        Visit(tryStatement.Finally.Block);
                    break;
                case UsingStatementSyntax usingStatement:
                    if (usingStatement.Declaration != null)
                        Bind(usingStatement.Declaration);
                    Visit(usingStatement.Statement);
                    break;
                case LockStatementSyntax lockStatement:
                    Visit(lockStatement.Statement);
                    break;
                case CheckedStatementSyntax checkedStatement:
                    Visit(checkedStatement.Block);
                    break;
                case UnsafeStatementSyntax unsafeStatement:
                    Visit(unsafeStatement.Block);
                    break;
                case YieldStatementSyntax:
                    break;
                default:
                    break;
            }
        }

        void VisitIf(IfStatementSyntax ifStatement)
        {
            if (TryPathEquals(ifStatement.Condition, out var index, out var path) && ExtractBundle(path, out _))
            {
                var had = _overrides.TryGetValue(index, out var previous);
                _overrides[index] = Sym.Phrase(path);
                Visit(ifStatement.Statement);
                if (had && previous != null)
                    _overrides[index] = previous;
                else
                    _overrides.Remove(index);
                if (ifStatement.Else != null)
                    Visit(ifStatement.Else.Statement);
                return;
            }

            Visit(ifStatement.Statement);
            if (ifStatement.Else != null)
                Visit(ifStatement.Else.Statement);
        }

        void VisitSwitch(SwitchStatementSyntax switchStatement)
        {
            var index = ParamIndexOf(switchStatement.Expression);
            if (index == null)
            {
                foreach (var section in switchStatement.Sections)
                    foreach (var statement in section.Statements)
                        Visit(statement);
                return;
            }

            foreach (var section in switchStatement.Sections)
            {
                var labels = CaseLabels(section).Where(label => label != null && ExtractBundle(label, out _)).Cast<string>().ToArray();
                if (labels.Length == 0)
                {
                    foreach (var statement in section.Statements)
                        Visit(statement);
                    continue;
                }

                foreach (var label in labels)
                {
                    var had = _overrides.TryGetValue(index.Value, out var previous);
                    _overrides[index.Value] = Sym.Phrase(label);
                    foreach (var statement in section.Statements)
                        Visit(statement);
                    if (had && previous != null)
                        _overrides[index.Value] = previous;
                    else
                        _overrides.Remove(index.Value);
                }
            }
        }

        static IEnumerable<string?> CaseLabels(SwitchSectionSyntax section)
        {
            foreach (var label in section.Labels)
            {
                switch (label)
                {
                    case CaseSwitchLabelSyntax constant:
                        yield return StringLiteral(constant.Value);
                        break;
                    case CasePatternSwitchLabelSyntax pattern when pattern.Pattern is ConstantPatternSyntax constant:
                        yield return StringLiteral(constant.Expression);
                        break;
                }
            }
        }

        void VisitForEach(ForEachStatementSyntax loop)
        {
            var element = Elements(Eval(loop.Expression));
            var had = _locals.TryGetValue(loop.Identifier.Text, out var previous);
            _locals[loop.Identifier.Text] = element;
            Visit(loop.Statement);
            if (had && previous != null)
                _locals[loop.Identifier.Text] = previous;
            else
                _locals.Remove(loop.Identifier.Text);
        }

        void Bind(VariableDeclarationSyntax declaration)
        {
            foreach (var variable in declaration.Variables)
            {
                if (variable.Initializer != null)
                    _locals[variable.Identifier.Text] = Eval(variable.Initializer.Value);
            }
        }

        Sym Eval(ExpressionSyntax expression)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return Eval(parenthesized.Expression);
                case CastExpressionSyntax cast:
                    return Eval(cast.Expression);
                case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } suffix:
                    return Eval(suffix.Operand);
                case AssignmentExpressionSyntax { Left: IdentifierNameSyntax identifier } assignment:
                    var assigned = Eval(assignment.Right);
                    _locals[identifier.Identifier.Text] = assigned;
                    return assigned;
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) && literal.Token.Value is string text:
                    return Sym.Phrase(text);
                case IdentifierNameSyntax identifier:
                    return Lookup(identifier.Identifier.Text);
                case MemberAccessExpressionSyntax member:
                    return EvalMember(member);
                case InvocationExpressionSyntax invocation:
                    return EvalInvocation(invocation);
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } addition:
                    return EvalAdd(addition);
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } coalesce:
                    return Union(Eval(coalesce.Left), Eval(coalesce.Right));
                case ConditionalExpressionSyntax conditional:
                    return EvalConditional(conditional);
                case ImplicitArrayCreationExpressionSyntax array:
                    return FromInitializer(array.Initializer);
                case ArrayCreationExpressionSyntax array:
                    return array.Initializer == null ? new Sym() : FromInitializer(array.Initializer);
                case CollectionExpressionSyntax collection:
                    return FromCollection(collection);
                case InitializerExpressionSyntax initializer:
                    return FromInitializer(initializer);
                case ElementAccessExpressionSyntax access:
                    return EvalElement(access);
                case InterpolatedStringExpressionSyntax:
                    return new Sym();
                case SimpleLambdaExpressionSyntax lambda:
                    VisitLambda([lambda.Parameter], lambda.Body);
                    return new Sym();
                case ParenthesizedLambdaExpressionSyntax lambda:
                    VisitLambda(lambda.ParameterList.Parameters, lambda.Body);
                    return new Sym();
                case AnonymousMethodExpressionSyntax anonymous:
                    VisitLambda(anonymous.ParameterList?.Parameters.ToArray() ?? [], anonymous.Body);
                    return new Sym();
                default:
                    return new Sym();
            }
        }

        void VisitLambda(IReadOnlyList<ParameterSyntax> parameters, SyntaxNode? body)
        {
            var saved = _locals.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            foreach (var parameter in parameters)
                _locals[parameter.Identifier.Text] = new Sym();
            switch (body)
            {
                case StatementSyntax statement:
                    Visit(statement);
                    break;
                case ExpressionSyntax expression:
                    Eval(expression);
                    break;
            }

            _locals.Clear();
            foreach (var pair in saved)
                _locals[pair.Key] = pair.Value;
        }

        Sym EvalAdd(BinaryExpressionSyntax addition)
        {
            var left = Eval(addition.Left);
            var right = Eval(addition.Right);
            if (left.IsPhraseOnly && right.IsPhraseOnly && left.Phrases.Count * right.Phrases.Count <= 16)
            {
                var combined = new Sym();
                foreach (var prefix in left.Phrases)
                {
                    foreach (var suffix in right.Phrases)
                        combined.Phrases.Add(prefix + suffix);
                }

                return combined;
            }

            return Union(AsText(left), AsText(right));
        }

        Sym EvalConditional(ConditionalExpressionSyntax conditional)
        {
            if (TryPathEquals(conditional.Condition, out var index, out var path))
            {
                return new Sym
                {
                    WhenPath = new Conditional
                    {
                        PathParam = index,
                        EqualsPath = path,
                        WhenEqual = Eval(conditional.WhenTrue),
                        Otherwise = Eval(conditional.WhenFalse),
                    },
                };
            }

            return Union(Eval(conditional.WhenTrue), Eval(conditional.WhenFalse));
        }

        Sym EvalMember(MemberAccessExpressionSyntax member)
        {
            var name = member.Name.Identifier.Text;
            var type = TypeName(member.Expression);
            if (type == "AgentTaskRole")
            {
                var role = new Sym();
                role.Roles.Add(name);
                return role;
            }

            if (type == "AgentTaskKind")
            {
                var kind = new Sym();
                kind.Kinds.Add(name);
                return kind;
            }

            if (type == "InstructionBundles")
            {
                if (name == "All")
                    return new Sym();
                var key = new Sym();
                var kebab = Kebab(name);
                if (kebab.Length > 0)
                    key.Keys.Add(kebab);
                return key;
            }

            if (name == "Text")
                return Eval(member.Expression);
            if (_forwards.TryGetValue(ForwardKey(member), out var forwarded))
                return forwarded;
            return new Sym();
        }

        Sym EvalElement(ElementAccessExpressionSyntax access)
        {
            if (access.Expression is MemberAccessExpressionSyntax member
                && TypeName(member.Expression) == "InstructionBundles"
                && member.Name.Identifier.Text == "All")
            {
                var result = new Sym();
                if (access.ArgumentList.Arguments.Count > 0)
                    AddCatalogKey(result, Eval(access.ArgumentList.Arguments[0].Expression));
                return result;
            }

            return AsText(Eval(access.Expression));
        }

        static void AddCatalogKey(Sym result, Sym key)
        {
            foreach (var phrase in key.Phrases)
                AddBundleKey(result, phrase);
            foreach (var bundleKey in key.Keys)
                AddBundleKey(result, bundleKey);
            if (key.ParamIndex is int index)
                result.PathBackedTextParams.Add(index);
        }

        static void AddBundleKey(Sym result, string phrase)
        {
            if (ExtractBundle(phrase, out var file))
                result.RawFiles.Add(file);
            else if (KeyPattern.IsMatch(phrase))
                result.RawFiles.Add("server/Bundles/" + phrase + ".md");
        }

        Sym EvalInvocation(InvocationExpressionSyntax invocation)
        {
            var name = MethodName(invocation);
            if (name is "ShouldNotContain" or "DoesNotContain")
                return new Sym();
            if (name == "ShouldContain")
            {
                PinShouldContain(Receiver(invocation), invocation.ArgumentList);
                return new Sym();
            }

            if (name == "ShouldBe")
            {
                RememberForward(invocation);
                return new Sym();
            }

            if (name is "ShouldBeTrue" && ReceiverInvocation(invocation) is { } contains && MethodName(contains) == "Contains")
            {
                PinShouldContain(Receiver(contains), contains.ArgumentList);
                return new Sym();
            }

            if (IsReader(invocation))
                return Read(invocation);
            if (invocation.Expression is MemberAccessExpressionSyntax && name == "ForDelegate")
                return ForDelegate(invocation);
            if (invocation.Expression is MemberAccessExpressionSyntax && name == "TextOf")
                return TextOf(invocation);
            if (invocation.Expression is MemberAccessExpressionSyntax member && name == "Compose" && TypeName(member.Expression) == "InstructionBundleComposer")
                return invocation.ArgumentList.Arguments.Count == 0 ? new Sym() : Eval(invocation.ArgumentList.Arguments[0].Expression);

            var key = Key(name, invocation.ArgumentList.Arguments.Count);
            if (!_analyzing.Contains(key)
                && (_localFunctions.TryGetValue(key, out var summary) || _methods.TryGetValue(key, out summary)))
            {
                var arguments = invocation.ArgumentList.Arguments.Select(argument => Eval(argument.Expression)).ToArray();
                foreach (var site in summary.Sites)
                    _sites.Add(new PinSite { Receiver = Substitute(site.Receiver, arguments), Phrase = Substitute(site.Phrase, arguments) });
                return Substitute(summary.Return, arguments);
            }

            return Propagate(invocation);
        }

        void RememberForward(InvocationExpressionSyntax invocation)
        {
            if (Receiver(invocation) is not MemberAccessExpressionSyntax receiver)
                return;
            if (invocation.ArgumentList.Arguments.Count == 0)
                return;
            var argument = invocation.ArgumentList.Arguments[0].Expression;
            if (!IsForwardSource(argument))
                return;
            var target = Eval(argument);
            if (target.RawFiles.Count == 0 && target.ComposedFiles.Count == 0)
                return;
            var key = ForwardKey(receiver);
            if (!_forwards.TryGetValue(key, out var existing))
            {
                existing = new Sym();
                _forwards[key] = existing;
            }

            existing.RawFiles.UnionWith(target.RawFiles);
            existing.ComposedFiles.UnionWith(target.ComposedFiles);
        }

        static bool IsForwardSource(ExpressionSyntax expression)
        {
            if (expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Text" } member)
                expression = member.Expression;
            if (expression is InvocationExpressionSyntax invocation && MethodName(invocation) == "TextOf")
            {
                return invocation.Expression is MemberAccessExpressionSyntax access
                    && TypeName(access.Expression) == "InstructionBundles";
            }

            return expression is ElementAccessExpressionSyntax accessExpression
                && accessExpression.Expression is MemberAccessExpressionSyntax all
                && TypeName(all.Expression) == "InstructionBundles"
                && all.Name.Identifier.Text == "All";
        }

        static string ForwardKey(ExpressionSyntax expression) =>
            string.Concat(expression.ToString().Where(ch => !char.IsWhiteSpace(ch)));

        Sym Propagate(InvocationExpressionSyntax invocation)
        {
            var result = new Sym();
            if (invocation.Expression is MemberAccessExpressionSyntax member)
                MergeText(result, Eval(member.Expression));
            foreach (var argument in invocation.ArgumentList.Arguments)
                MergeText(result, Eval(argument.Expression));
            return result;
        }

        static bool IsReader(InvocationExpressionSyntax invocation)
        {
            var name = MethodName(invocation);
            if (invocation.Expression is IdentifierNameSyntax)
                return name is "Read" or "ReadRepoFile" or "ReadCollapsed";
            return name is "Read" or "ReadAllText" or "ReadAll" or "ReadRepoFile" or "ReadCollapsed";
        }

        Sym Read(InvocationExpressionSyntax invocation)
        {
            var result = new Sym();
            var segments = new List<List<string>>();
            var parameters = new HashSet<int>();
            foreach (var argument in invocation.ArgumentList.Arguments)
                CollectPath(argument.Expression, segments, parameters);
            foreach (var joined in ExpandPaths(segments))
            {
                if (ExtractBundle(joined, out var file))
                    result.RawFiles.Add(file);
            }

            foreach (var index in parameters)
                result.PathBackedTextParams.Add(index);
            return result;
        }

        void CollectPath(ExpressionSyntax expression, List<List<string>> segments, HashSet<int> parameters)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    CollectPath(parenthesized.Expression, segments, parameters);
                    break;
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) && literal.Token.Value is string text:
                    segments.Add([text.Replace('\\', '/')]);
                    break;
                case InvocationExpressionSyntax invocation when MethodName(invocation) == "Combine":
                    foreach (var argument in invocation.ArgumentList.Arguments)
                        CollectPath(argument.Expression, segments, parameters);
                    break;
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } addition:
                    CollectPath(addition.Left, segments, parameters);
                    CollectPath(addition.Right, segments, parameters);
                    break;
                case IdentifierNameSyntax identifier:
                    var sym = Lookup(identifier.Identifier.Text);
                    if (sym.ParamIndex is int index)
                        parameters.Add(index);
                    var alternatives = new List<string>();
                    foreach (var phrase in sym.Phrases)
                        alternatives.Add(phrase.Replace('\\', '/'));
                    foreach (var key in sym.Keys)
                        alternatives.Add(key);
                    if (alternatives.Count > 0)
                        segments.Add(alternatives);
                    break;
                case InterpolatedStringExpressionSyntax:
                    break;
            }
        }

        static IEnumerable<string> ExpandPaths(List<List<string>> segments)
        {
            if (segments.Count == 0)
                yield break;
            var current = new List<string> { "" };
            foreach (var segment in segments)
            {
                var next = new List<string>();
                foreach (var prefix in current)
                {
                    foreach (var alternative in segment)
                    {
                        var piece = alternative.Trim('/');
                        if (piece.Length == 0)
                            continue;
                        next.Add(prefix.Length == 0 ? piece : prefix + "/" + piece);
                        if (next.Count >= 32)
                            break;
                    }

                    if (next.Count >= 32)
                        break;
                }

                if (next.Count == 0)
                    yield break;
                current = next;
            }

            foreach (var path in current)
                yield return path;
        }

        Sym ForDelegate(InvocationExpressionSyntax invocation)
        {
            var arguments = invocation.ArgumentList.Arguments;
            var kind = arguments.Count > 0 ? Eval(arguments[0].Expression) : new Sym();
            var role = arguments.Count > 1 ? Eval(arguments[1].Expression) : new Sym();
            var result = new Sym();
            if (kind.Kinds.Contains("Orchestrator"))
            {
                result.ComposedFiles.Add(OrchestratorFile);
                result.ComposedFiles.Add(Basics);
                return result;
            }

            if (role.Roles.Count > 0 && role.Roles.All(Specialists.Contains) && role.ParamIndex == null && role.RoleParams.Count == 0)
                return result;

            result.ComposedFiles.Add(Basics);
            foreach (var name in role.Roles)
            {
                if (StageFiles.TryGetValue(name, out var file))
                    result.ComposedFiles.Add(file);
            }

            if (role.ParamIndex is int index)
                result.RoleParams.Add(index);
            result.RoleParams.UnionWith(role.RoleParams);
            return result;
        }

        Sym TextOf(InvocationExpressionSyntax invocation)
        {
            var result = new Sym();
            if (invocation.ArgumentList.Arguments.Count == 0)
                return result;
            var argument = Eval(invocation.ArgumentList.Arguments[0].Expression);
            foreach (var phrase in argument.Phrases)
            {
                if (ExtractBundle(phrase, out var file))
                    result.RawFiles.Add(file);
                else if (KeyPattern.IsMatch(phrase))
                    result.RawFiles.Add("server/Bundles/" + phrase + ".md");
            }

            foreach (var key in argument.Keys)
            {
                if (KeyPattern.IsMatch(key))
                    result.RawFiles.Add("server/Bundles/" + key + ".md");
            }

            return result;
        }

        void PinShouldContain(ExpressionSyntax? receiverExpression, ArgumentListSyntax arguments)
        {
            var receiver = receiverExpression == null ? new Sym() : Eval(receiverExpression);
            var phraseExpression = PhraseArgument(arguments);
            var phrase = phraseExpression == null ? new Sym() : Eval(phraseExpression);
            if (receiver.RawFiles.Count == 0 && receiver.ComposedFiles.Count == 0
                && receiver.DirectTextParams.Count == 0 && receiver.PathBackedTextParams.Count == 0
                && receiver.ParamIndex == null)
            {
                foreach (var argument in arguments.Arguments)
                {
                    if (argument.Expression == phraseExpression)
                        continue;
                    var text = StringLiteral(argument.Expression);
                    if (text != null && ExtractBundle(text, out var file))
                    {
                        var copy = Copy(receiver);
                        copy.RawFiles.Add(file);
                        receiver = copy;
                    }
                }
            }

            if (receiver.ParamIndex is int receiverParam)
            {
                var copy = Copy(receiver);
                copy.DirectTextParams.Add(receiverParam);
                receiver = copy;
            }

            if (phrase.ParamIndex is int phraseParam)
            {
                var copy = Copy(phrase);
                copy.PhraseParams.Add(phraseParam);
                phrase = copy;
            }

            _sites.Add(new PinSite { Receiver = receiver, Phrase = phrase });
        }

        static ExpressionSyntax? Receiver(InvocationExpressionSyntax invocation) =>
            invocation.Expression is MemberAccessExpressionSyntax member ? member.Expression : null;

        static InvocationExpressionSyntax? ReceiverInvocation(InvocationExpressionSyntax invocation) =>
            invocation.Expression is MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax inner } ? inner : null;

        static ExpressionSyntax? PhraseArgument(ArgumentListSyntax arguments)
        {
            foreach (var argument in arguments.Arguments)
            {
                if (argument.NameColon?.Name.Identifier.Text == "expected")
                    return argument.Expression;
            }

            foreach (var argument in arguments.Arguments)
            {
                if (argument.NameColon == null)
                    return argument.Expression;
            }

            return null;
        }

        Sym Lookup(string name)
        {
            if (_locals.TryGetValue(name, out var local))
                return Materialize(local);
            return _fields.TryGetValue(name, out var field) ? field : new Sym();
        }

        Sym Materialize(Sym sym)
        {
            if (_overrides.Count == 0)
                return sym;
            if (sym.ParamIndex is int index && _overrides.TryGetValue(index, out var forced))
                return forced;
            if (sym.PathBackedTextParams.Count == 0)
                return sym;
            var copy = Copy(sym);
            foreach (var backed in sym.PathBackedTextParams)
            {
                if (!_overrides.TryGetValue(backed, out var path))
                    continue;
                foreach (var phrase in path.Phrases)
                {
                    if (ExtractBundle(phrase, out var file))
                        copy.RawFiles.Add(file);
                }

                copy.PathBackedTextParams.Remove(backed);
            }

            return copy;
        }

        int? ParamIndexOf(ExpressionSyntax expression)
        {
            if (expression is not IdentifierNameSyntax identifier)
                return null;
            if (!_locals.TryGetValue(identifier.Identifier.Text, out var sym))
                return null;
            return sym.ParamIndex;
        }

        bool TryPathEquals(ExpressionSyntax expression, out int index, out string path)
        {
            index = -1;
            path = "";
            if (expression is not BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression } equals)
                return false;
            if (ParamIndexOf(equals.Left) is int left && StringLiteral(equals.Right) is { } right)
            {
                index = left;
                path = right;
                return true;
            }

            if (ParamIndexOf(equals.Right) is int rightIndex && StringLiteral(equals.Left) is { } leftText)
            {
                index = rightIndex;
                path = leftText;
                return true;
            }

            return false;
        }

        static Sym Elements(Sym collection)
        {
            if (collection.WhenPath != null)
            {
                var conditional = new Sym { WhenPath = collection.WhenPath };
                CopySources(conditional, collection);
                return conditional;
            }

            var element = new Sym();
            element.Phrases.UnionWith(collection.Phrases);
            element.PhraseParams.UnionWith(collection.PhraseParams);
            CopySources(element, collection);
            return element;
        }

        static void CopySources(Sym target, Sym source)
        {
            target.RawFiles.UnionWith(source.RawFiles);
            target.ComposedFiles.UnionWith(source.ComposedFiles);
            target.DirectTextParams.UnionWith(source.DirectTextParams);
            target.PathBackedTextParams.UnionWith(source.PathBackedTextParams);
            target.Keys.UnionWith(source.Keys);
        }

        static void MergeCollected(Sym target, Sym source)
        {
            MergeText(target, source);
            MergePhrases(target, source);
            target.Keys.UnionWith(source.Keys);
        }

        Sym FromInitializer(InitializerExpressionSyntax initializer)
        {
            var sym = new Sym();
            foreach (var expression in initializer.Expressions)
                MergeCollected(sym, Eval(expression));
            return sym;
        }

        Sym FromCollection(CollectionExpressionSyntax collection)
        {
            var sym = new Sym();
            foreach (var element in collection.Elements)
            {
                if (element is ExpressionElementSyntax expression)
                    MergeCollected(sym, Eval(expression.Expression));
                else if (element is SpreadElementSyntax spread)
                    MergeCollected(sym, Eval(spread.Expression));
            }

            return sym;
        }

        static Sym AsText(Sym source)
        {
            var text = new Sym();
            MergeText(text, source);
            return text;
        }

        static Sym Union(Sym left, Sym right)
        {
            var text = AsText(left);
            MergeText(text, right);
            MergePhrases(text, left);
            MergePhrases(text, right);
            text.Roles.UnionWith(left.Roles);
            text.Roles.UnionWith(right.Roles);
            text.Kinds.UnionWith(left.Kinds);
            text.Kinds.UnionWith(right.Kinds);
            text.Keys.UnionWith(left.Keys);
            text.Keys.UnionWith(right.Keys);
            return text;
        }
    }
}
