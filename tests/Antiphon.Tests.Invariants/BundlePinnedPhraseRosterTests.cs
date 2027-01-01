using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-0621. The roster is read from the tests, not a hand-kept list: each row is a phrase a test
/// requires in a <c>server/Bundles/**/*.md</c> file, and the class that requires it. Running this
/// class prints the rows. Bundle prose is not a source of the list.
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
            .Where(source => source.Item2.Contains("ShouldContain", StringComparison.Ordinal))
            .ToArray();
        sources.Length.ShouldBeGreaterThan(10, "test sources that contain a phrase assertion");

        var pins = BundlePinnedPhraseScanner.Scan(sources, path =>
        {
            var absolute = Path.Combine(root, path.Replace('/', separator));
            return File.Exists(absolute) ? File.ReadAllText(absolute) : null;
        });

        foreach (var pin in pins)
            Console.WriteLine($"BUNDLE-PIN\t{pin.File}\t{pin.ClassName}\t{pin.Phrase}");

        pins.Count.ShouldBeGreaterThan(0, "the roster is empty");
        foreach (var pin in pins)
        {
            var text = File.ReadAllText(Path.Combine(root, pin.File.Replace('/', separator)));
            ContainsCollapsed(text, pin.Phrase).ShouldBeTrue($"{pin.ClassName} {pin.File} {pin.Phrase}");
        }

        Has(pins, "server/Bundles/stage-code.md", "CheckpointManifestDocumentationTests", "slot=")
            .ShouldBeTrue("stage-code slot= pin");
        Has(pins, "server/Bundles/orchestrator.md", "StandingPipelinePolicyDocumentationTests", "never exceed the lower effective cap")
            .ShouldBeTrue("orchestrator cap pin");
        Has(pins, "server/Bundles/stage-code.md", "ScopedVerificationInstructionTests",
                "Closed rows plus the named affected integration classes; the Unit lane is nightly/rc.")
            .ShouldBeTrue("composed stage-code pin");
        Has(pins, "server/Bundles/delegate-basics.md", "PostLandMutationContractTests", "SOURCELANDING MUTATION EXCEPTION")
            .ShouldBeTrue("composed delegate-basics pin");
    }

    private static bool Has(
        IReadOnlyList<BundlePinnedPhraseScanner.Pin> pins, string file, string className, string phrase) =>
        pins.Any(pin => pin.File == file && pin.ClassName == className
            && pin.Phrase.Contains(phrase, StringComparison.Ordinal));

    private static bool ContainsCollapsed(string text, string phrase)
    {
        var collapsed = Collapse(text);
        var needle = Collapse(phrase);
        return collapsed.Contains(needle, StringComparison.Ordinal)
            || collapsed.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static string Collapse(string text)
    {
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }

    private static BundlePinnedPhraseScanner.Pin Pin(string file, string phrase) => new(file, "Sample", phrase);

    private static IReadOnlyList<BundlePinnedPhraseScanner.Pin> Pins(string source, Func<string, string?>? read = null) =>
        BundlePinnedPhraseScanner.Scan([("snippet.cs", source)], read);
}

/// <summary>Finds verbatim bundle phrases by reading test source. The live roster test is the command output.</summary>
internal static class BundlePinnedPhraseScanner
{
    internal readonly record struct Pin(string File, string ClassName, string Phrase);

    internal static IReadOnlyList<Pin> Scan(
        IEnumerable<(string RelativePath, string Source)> sources, Func<string, string?>? readBundle = null) => [];
}
