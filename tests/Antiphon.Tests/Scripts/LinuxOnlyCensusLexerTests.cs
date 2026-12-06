using System.Text;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class LinuxOnlyCensusLexerTests
{
    private const string Source = "tests/LexerCases.cs";
    private const string MarkerKey = "fixture|MarkedTests|";
    private static readonly ExecutionPolicy Policy = ExecutionPolicy.Parse("""
        {
          "suites": { "fixture": { "project": "tests/Fixture.csproj" } },
          "profiles": { "rc": { "exclusions": [
            { "suite": "fixture", "class": "MarkedTests", "platform": "windows",
              "owner": "CARD-2300", "reason": "Linux-only by construction: fixture" }
          ] } }
        }
        """);

    [Test]
    [Arguments("regular and char", "var value = \"/* \\\"\" + '\\\'' + '\"';")]
    [Arguments("verbatim", "var value = @\"first\n/* not a comment \"\"quoted\"\"\nlast\";")]
    [Arguments("interpolation and escaped braces", "var value = $\"{{{\"/*\"}}}\";")]
    [Arguments("dollar-at", "var value = $@\"first\n{F(@\"\"\"quoted\"\"\")}\nlast\";")]
    [Arguments("at-dollar", "var value = @$\"first\n{F($\"{n}\")}\nlast\";")]
    [Arguments("raw", "var value = \"\"\"\n/* not a comment \"\"\n\"\"\";")]
    [Arguments("raw interpolation", "var value = $$\"\"\"{ {{F($\"{n}\", \"\"\"/*\"\"\")}} }\"\"\";")]
    [Arguments("nested interpolation", "var value = $\"{F($\"{n}\")}\";")]
    [Arguments("nested ternary, alignment and format", "var value = $\"{(b ? \"left\" : $\"{n,6:00}\"),10}\";")]
    [Arguments("format escaped quotes", "var value = $\"{n,6:\\\"items\\\"}\";")]
    [Arguments("verbatim format quotes", "var value = $@\"{n,6:\"\"items\"\"}\";")]
    [Arguments("raw format", "var value = $$\"\"\"{{n,6:000}}\"\"\";")]
    [Arguments("comments in a hole", "var value = $\"{F(/* } \" */ 1, // } \"\n2)}\";")]
    [Arguments("delimiters in object initializers", "var value = $$\"\"\"{{new P { X = $\"{n}\" }}}\"\"\";")]
    [Arguments("preprocessor text and comments", "#region unmatched \" /*\n// $\"{\n/* @\"\n*/\n#endregion")]
    [Arguments("disabled unfinished string", "#if false\nvar value = \"unfinished\n#endif")]
    [Arguments("nested disabled branches", "#if false\n#if true\nvar value = @\"unfinished\n#else\n/* unfinished\n#endif\n#elif false\nvar value = \"unfinished\n#endif")]
    [Arguments("disabled else", "#if true\nvar value = 1;\n#else\nvar value = \"unfinished\n#endif")]
    [Arguments("triple-dollar raw interpolation", "var value = $$$\"\"\"{{ {{{F('{', $\"{n}\")}}} }}\"\"\";")]
    [Arguments("verbatim interpolation with braces and quotes", "var value = @$\"{{{F(@\"\"\"quoted\"\"\")}}}\";")]
    [Arguments("opening brace character literal", "var value = '{';")]
    [Arguments("rc batch 91", "diagnostic = $\"Release requests={attempted}, runner replies=[{string.Join(\", \", runnerReplies)}], \"\n"
        + "    + $\"phases=[{string.Join(\", \", phases.TakeLast(8).Select(item => $\"{item.At:O} {item.Phase}\"))}], \"\n"
        + "    + $\"ledger state={slot?.State} generation={slot?.LeaseGeneration} leasedAt={slot?.LeasedAt:O} \";")]
    public void Finds_marker_after_construct(string form, string precedingCode)
    {
        var census = Read(precedingCode);

        census.Problems.ShouldBeEmpty($"{form}: {string.Join(", ", census.Problems)}");
        census.MarkerKeys.ShouldBe([MarkerKey]);
    }

    [Test]
    [Arguments("var value = \"truncated", 2, "CS1010", false)]
    [Arguments("class Broken { string Value = @\"truncated", 4, "CS1039", true)]
    [Arguments("var value = \"\"\"\ntruncated", 2, "CS8997", false)]
    [Arguments("var value = '\\", 2, "CS1010", false)]
    [Arguments("var value = $\"{F(\n\"truncated", 2, "CS8076", false)]
    [Arguments("var value = 1; /* truncated", 2, "CS1035", false)]
    [Arguments("var value = $$\"unrecognised\";", 2, "CS9004", false)]
    public void Reports_where_lexing_failed(string code, int line, string diagnosticId, bool markerBefore)
    {
        var census = Read(code, markerBefore);

        var failure = $"lexer-failure:{Source}:{line}:{diagnosticId}";
        string[] expectedProblems = markerBefore ? [failure] : [failure, "row-without-marker:" + MarkerKey];
        string[] expectedMarkers = markerBefore ? [MarkerKey] : [];
        census.Ok.ShouldBeFalse();
        census.Problems.ShouldBe(expectedProblems);
        census.MarkerKeys.ShouldBe(expectedMarkers);
    }

    [Test]
    public void Reports_raw_format_quote_as_an_unclosed_interpolation()
    {
        var census = Read("var value = $$\"\"\"{{n,6:\"items\"}}\"\"\";");

        census.Ok.ShouldBeFalse();
        census.Problems.ShouldBe(["lexer-failure:" + Source + ":2:CS8076", "row-without-marker:" + MarkerKey]);
        census.MarkerKeys.ShouldBeEmpty();
    }

    [Test]
    public void Commented_out_windows_attribute_cannot_satisfy_a_row()
    {
        var census = ReadSource("""
            #if WINDOWS
            /*
            [NLO("fixture")] public sealed class MarkedTests { }
            */
            #endif
            public sealed class MarkedTests { }
            """);

        census.Ok.ShouldBeFalse();
        census.Problems.ShouldContain("row-without-marker:" + MarkerKey);
        census.MarkerKeys.ShouldBeEmpty();
        census.MarkerFiles.ShouldBeEmpty();
    }

    [Test]
    public void Net9_guard_does_not_hide_the_marker()
    {
        var census = ReadSource("""
            #if !NET9_0_OR_GREATER
            #error Requires .NET 9 or later
            #endif
            [NLO("fixture")] public sealed class MarkedTests { }
            """);

        census.Problems.ShouldBeEmpty();
        census.MarkerKeys.ShouldBe([MarkerKey]);
        census.MarkerFiles.ShouldBe([Source]);
    }

    [Test]
    [Arguments("var value = \"[NLO(\\\"fake\\\")]\";")]
    [Arguments("var value = @\"\n[NLO(\"\"fake\"\")] public sealed class MarkedTests { }\n\";")]
    [Arguments("var value = \"\"\"\n[NLO(\"fake\")] public sealed class MarkedTests { }\n\"\"\";")]
    [Arguments("var value = $$\"\"\"\n{{42}}\n[NLO(\"fake\")] public sealed class MarkedTests { }\n\"\"\";")]
    public void Literals_in_active_and_inactive_code_cannot_satisfy_a_row(string literal)
    {
        var census = ReadSource(literal + "\n#if WINDOWS\n" + literal + "\n#endif\n"
            + "// [NLO(\"comment\")] public sealed class MarkedTests { }\n"
            + "public sealed class MarkedTests { }");

        census.Problems.ShouldContain("row-without-marker:" + MarkerKey);
        census.Problems.ShouldNotContain(problem => problem.StartsWith("lexer-failure:", StringComparison.Ordinal));
        census.MarkerKeys.ShouldBeEmpty();
        census.MarkerFiles.ShouldBeEmpty();
    }

    [Test]
    public void Inventories_elif_else_and_nested_mixed_symbol_branches()
    {
        var census = ReadSource("""
            #if A
            [NLO("first")] public sealed class FirstTests { }
            #elif B
            #if !C && D
            [NLO("nested")] public sealed class NestedTests { }
            #else
            [NLO("second")] public sealed class SecondTests { }
            #endif
            #else
            [NLO("fixture")] public sealed class MarkedTests { }
            #endif
            """);

        census.MarkerKeys.ShouldBe(["fixture|FirstTests|", "fixture|NestedTests|", "fixture|SecondTests|", MarkerKey]);
        census.Problems.ShouldBe([
            "marker-without-row:fixture|FirstTests|",
            "marker-without-row:fixture|NestedTests|",
            "marker-without-row:fixture|SecondTests|"]);
    }

    [Test]
    public void Branch_local_errors_leave_a_marker_visible_in_a_clean_configuration()
    {
        var census = ReadSource("""
            #if WINDOWS
            var value = "unfinished
            #endif
            #error Intentionally rejected build
            #warning Intentionally reported build warning
            [NLO("fixture")] public sealed class MarkedTests { }
            """);

        census.Problems.ShouldBeEmpty();
        census.MarkerKeys.ShouldBe([MarkerKey]);
    }

    [Test]
    public void Reports_only_the_first_shared_syntax_error()
    {
        var census = Read("""
            class Broken
            {
                string First = ;
                string Second = ;
            }
            """);

        census.Problems.ShouldBe(["lexer-failure:" + Source + ":4:CS1525", "row-without-marker:" + MarkerKey]);
        census.MarkerKeys.ShouldBeEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void Reports_the_open_interpolation_on_its_physical_line(bool bom)
    {
        const string source = "[NLO(\"fixture\")] public sealed class MarkedTests { }\n"
            + "class Broken { string Value() => $\"{123";
        var census = ReadSource(bom ? source.ReplaceLineEndings("\r\n") : source, bom);

        census.Problems.ShouldBe(["lexer-failure:" + Source + ":2:CS8076"]);
        census.MarkerKeys.ShouldBe([MarkerKey]);
    }

    [Test]
    public void More_than_eight_conditional_symbols_fail_closed()
    {
        var condition = string.Join(" || ", Enumerable.Range(1, 9).Select(index => "S" + index));
        var census = ReadSource("#if " + condition + "\n#endif\n"
            + "[NLO(\"fixture\")] public sealed class MarkedTests { }");

        census.Problems.ShouldBe(["lexer-failure:" + Source + ":1:conditional-symbol-cap", "row-without-marker:" + MarkerKey]);
        census.MarkerKeys.ShouldBeEmpty();
    }

    [Test]
    public void Finds_markers_in_disabled_and_active_branches()
    {
        var census = ReadSource("""
            #if false
            [NLO("inactive")]
            public sealed class UnlistedTests { }
            #else
            [NLO("active")]
            public sealed class MarkedTests { }
            #endif
            """);

        census.Problems.ShouldBe(["marker-without-row:fixture|UnlistedTests|"]);
        census.MarkerKeys.ShouldBe(["fixture|UnlistedTests|", MarkerKey]);
    }

    [Test]
    public void Active_else_is_lexed_with_crlf_and_bom()
    {
        var census = ReadSource(
            "#if false\r\n/* disabled\r\n#else\r\nvar value = \"unfinished\r\n#endif\r\n"
            + "[NLO(\"fixture\")] public sealed class MarkedTests { }", bom: true);

        census.Problems.ShouldBe(["lexer-failure:" + Source + ":4:CS1010", "row-without-marker:" + MarkerKey]);
        census.MarkerKeys.ShouldBeEmpty();
    }

    [Test]
    public void Comments_preserve_a_last_line_marker_without_a_newline()
    {
        var census = ReadSource("/* [NLO(\"block\")] */\r\n// [NLO(\"line\")]\r\n"
            + "[NLO(\"fixture\")] public sealed class MarkedTests { }", bom: true);

        census.Problems.ShouldBeEmpty();
        census.MarkerKeys.ShouldBe([MarkerKey]);
    }

    [Test]
    public void Marker_like_comment_text_in_a_string_fails_closed()
    {
        var census = ReadSource("var value = \"// [NLO(\\\"fake\\\")]\";\n"
            + "[NLO(\"fixture\")] public sealed class MarkedTests { }");

        census.Problems.ShouldBe(["marker-noncanonical:" + Source + ":1"]);
        census.MarkerKeys.ShouldBe([MarkerKey]);
    }

    private static LinuxOnlyCensusResult Read(string code, bool markerBefore = false)
    {
        const string markedClass = "[NLO(\"fixture\")]\npublic sealed class MarkedTests { }\n";
        var body = markerBefore ? markedClass + code : code + "\n" + markedClass;
        return ReadSource("// lexer fixture\n" + body);
    }

    private static LinuxOnlyCensusResult ReadSource(string source, bool bom = false)
    {
        using var fixture = NightlyFixture.Create("c2300-lexer");
        Directory.CreateDirectory(fixture.PathOf("tests"));
        File.WriteAllText(fixture.PathOf(Source), source.Replace("NLO", LinuxOnlyCensus.Name, StringComparison.Ordinal), new UTF8Encoding(bom));
        return LinuxOnlyCensus.Run(fixture.Root, Policy, catalog: null);
    }
}
