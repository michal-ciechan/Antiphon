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
    [Arguments("raw format quotes", "var value = $$\"\"\"{{n,6:\"items\"}}\"\"\";")]
    [Arguments("comments in a hole", "var value = $\"{F(/* } \" */ 1, // } \"\n2)}\";")]
    [Arguments("delimiters in object initializers", "var value = $$\"\"\"{{new P { X = $\"{n}\" }}}\"\"\";")]
    [Arguments("preprocessor text and comments", "#region unmatched \" /*\n// $\"{\n/* @\"\n*/\n#endregion")]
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
    [Arguments("var value = \"truncated", 2, "string", false)]
    [Arguments("var value = @\"truncated", 4, "verbatim string", true)]
    [Arguments("var value = \"\"\"\ntruncated", 2, "raw string", false)]
    [Arguments("var value = '\\", 2, "character literal", false)]
    [Arguments("var value = $\"{F(\n\"truncated", 3, "string", false)]
    [Arguments("var value = 1; /* truncated", 2, "block comment", false)]
    [Arguments("var value = $$\"unrecognised\";", 2, "string delimiter", false)]
    public void Reports_where_lexing_failed(string code, int line, string construct, bool markerBefore)
    {
        var census = Read(code, markerBefore);

        var failure = $"lexer-failure:{Source}:{line}:{construct}";
        string[] expectedProblems = markerBefore ? [failure] : [failure, "row-without-marker:" + MarkerKey];
        string[] expectedMarkers = markerBefore ? [MarkerKey] : [];
        census.Ok.ShouldBeFalse();
        census.Problems.ShouldBe(expectedProblems);
        census.MarkerKeys.ShouldBe(expectedMarkers);
    }

    private static LinuxOnlyCensusResult Read(string code, bool markerBefore = false)
    {
        using var fixture = NightlyFixture.Create("c2300-lexer");
        Directory.CreateDirectory(fixture.PathOf("tests"));
        var markedClass = "[" + LinuxOnlyCensus.Name + "(\"fixture\")]\npublic sealed class MarkedTests { }\n";
        var body = markerBefore ? markedClass + code : code + "\n" + markedClass;
        File.WriteAllText(fixture.PathOf(Source), "// lexer fixture\n" + body);
        return LinuxOnlyCensus.Run(fixture.Root, Policy, catalog: null);
    }
}
