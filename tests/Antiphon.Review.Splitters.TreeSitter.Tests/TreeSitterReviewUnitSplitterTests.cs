using System.Runtime.InteropServices;
using Antiphon.Review.Splitters.TreeSitter;
using Antiphon.Server.Application.Interfaces;
using Shouldly;

namespace Antiphon.Review.Splitters.TreeSitter.Tests;

[Category("Unit")]
public sealed class TreeSitterReviewUnitSplitterTests
{
    private readonly IReviewUnitSplitter _splitter = new TreeSitterReviewUnitSplitter();

    [Test]
    public void Python_keeps_decorators_and_qualifies_nested_methods()
    {
        const string source = """
            label = "🦊 café"
            @cached
            class Outer:
                class Inner:
                    @staticmethod
                    async def run():
                        return label
            """;

        var spans = _splitter.Split("module.py", source, 4_000, CancellationToken.None);

        spans.Select(span => (span.Kind, span.Name)).ShouldBe([
            ("statement", "assignment"), ("class", "Outer"), ("class", "Outer.Inner"), ("method", "Outer.Inner.run"),
        ]);
        source[spans[1].Start..spans[1].End].ShouldStartWith("@cached");
        source[spans[3].Start..spans[3].End].ShouldStartWith("@staticmethod");
        source[spans[3].Start..spans[3].End].ShouldEndWith("return label");
        AssertOrdered(spans);
    }

    [Test]
    public void Cpp_keeps_templates_and_macros_and_qualifies_methods()
    {
        const string source = """
            #define ONE 1
            template<typename T>
            struct Outer {
                struct Inner {
                    T inline_value() { return ONE; }
                };
                T out_of_line();
            };
            template<typename T>
            T Outer<T>::out_of_line() { return ONE; }
            """;

        var spans = _splitter.Split("example.hpp", source, 4_000, CancellationToken.None);

        source[spans[0].Start..spans[0].End].ShouldStartWith("#define ONE");
        spans[0].Kind.ShouldBe("statement");
        source[spans[1].Start..spans[1].End].ShouldStartWith("template<typename T>");
        spans.Where(span => span.Kind == "struct").Select(span => span.Name).ShouldBe(["Outer", "Outer.Inner"]);
        spans.Where(span => span.Kind == "method").Select(span => span.Name)
            .ShouldBe(["Outer.Inner.inline_value", "Outer.out_of_line", "Outer<T>.out_of_line"]);
        source[spans[^1].Start..spans[^1].End].ShouldStartWith("template<typename T>");
        AssertOrdered(spans);
    }

    [Test]
    public void C_groups_struct_fields_and_functions_and_uses_statements_for_macros()
    {
        const string source = """
            #ifndef STATE_H
            #define STATE_H
            #define READY 1
            typedef struct State {
                int ready;
            } State;
            int check(State *state) { return state->ready == READY; }
            #endif
            """;

        var spans = _splitter.Split("state.c", source, 4_000, CancellationToken.None);

        spans.Select(span => span.Kind).ShouldBe(["statement", "statement", "statement", "struct", "statement", "function"]);
        spans.Single(span => span.Kind == "struct").Name.ShouldBe("State");
        spans[^1].Name.ShouldBe("check");
        AssertOrdered(spans);
    }

    [Test]
    public void Unsupported_or_malformed_input_returns_no_structural_spans()
    {
        _splitter.Supports("config.yaml").ShouldBeFalse();
        _splitter.Split("config.yaml", "key: val", 4_000, CancellationToken.None).ShouldBeEmpty();
        _splitter.Split("module.py", "def broken(:", 4_000, CancellationToken.None).ShouldBeEmpty();
    }

    // CARD-2707: TreeSitter.DotNet ships 27 grammars; the splitter names only Python, C and Cpp, and every other one
    // (verilog alone is 18 MB a platform) was copied into every output. The parse tests above prove these four load.
    [Test]
    public void Output_carries_only_the_grammars_the_splitter_loads()
    {
        var native = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native");
        var grammars = Directory.EnumerateFiles(native)
            .Select(Path.GetFileNameWithoutExtension)
            .Select(name => name!.StartsWith("lib", StringComparison.Ordinal) ? name[3..] : name)
            .Where(name => name.StartsWith("tree-sitter", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

        grammars.ShouldBe(["tree-sitter", "tree-sitter-c", "tree-sitter-cpp", "tree-sitter-python"]);
    }

    // CARD-2707: the splitter turns a missing library into empty spans, so a language added without its library in
    // Directory.Build.targets would stop splitting silently. Load every language it names.
    [Test]
    public void Every_language_the_splitter_names_loads_from_the_output()
    {
        var missing = TreeSitterReviewUnitSplitter.GrammarByExtension.Values.Distinct().Where(grammar => !Loads(grammar)).ToArray();

        missing.ShouldBeEmpty("add the library name to AntiphonKeepCurrentPlatformNativeAssets in Directory.Build.targets");
    }

    private static bool Loads(string grammar)
    {
        try
        {
            using var language = new global::TreeSitter.Language(grammar);
            return true;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
    }

    private static void AssertOrdered(IReadOnlyList<ReviewUnitSpan> spans)
    {
        for (var i = 1; i < spans.Count; i++)
            spans[i].Start.ShouldBeGreaterThanOrEqualTo(spans[i - 1].End);
    }
}
