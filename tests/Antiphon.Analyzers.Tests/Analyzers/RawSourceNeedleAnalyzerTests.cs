using Antiphon.Analyzers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1034 (<see cref="RawSourceNeedleAnalyzer"/>) on test-source fragments; the rule reads syntax, so they need not bind.
/// Moved from VolumeRetirementApplyGateTests.Multiline_raw_source_needles_are_newline_normalised.
/// </summary>
[Category("Unit")]
public sealed class RawSourceNeedleAnalyzerTests
{
    private const string Probe = "tests/Antiphon.Tests/Probe.cs";
    private const string Q = "\"\"\"";

    private static Task<string[]> Reported(string path, string source) =>
        AnalyzerRun.Reported(new RawSourceNeedleAnalyzer(), "Antiphon.Tests", AnalyzerRun.Framework, [(path, source)], mayNotCompile: true);

    private static string Method(string declaration, string body) =>
        "class C\n{\n    void M(string text)\n    {\n" + declaration + "\n" + body + "\n    }\n}\n";

    private static string Raw(string keyword, string name, params string[] lines) =>
        $"        {keyword} {name} = {Q}\n" + string.Join("\n", lines.Select(line => "            " + line)) + $"\n            {Q};";

    private static string Message(string name) =>
        $"ANT1034 {Probe}: the multi-line raw literal {name} is searched for as is; pass SourceLines({name}) or {name}.Replace(\"\\r\\n\", \"\\n\") so a CRLF checkout matches";

    [Test]
    [Arguments("text.ShouldContain(needle, Case.Sensitive);")]
    [Arguments("var found = text.Contains(needle);")]
    [Arguments("var at = text.IndexOf(needle, StringComparison.Ordinal);")]
    public async Task A_multi_line_needle_searched_for_as_is_is_reported(string use)
    {
        (await Reported(Probe, Method(Raw("var", "needle", "if [ x ]; then", "  run", "fi"), "        " + use))).ShouldBe([Message("needle")]);
        (await Reported(Probe, Method(Raw("const string", "needle", "first", "second"), "        " + use))).ShouldBe([Message("needle")]);
    }

    [Test]
    [Arguments("text.ShouldContain(SourceLines(needle));")]
    [Arguments("text.ShouldContain(needle.Replace(\"\\r\\n\", \"\\n\"));")]
    [Arguments("var lf = SourceLines(needle); text.ShouldContain(needle);")]
    public async Task A_normalised_needle_is_not_reported(string use)
    {
        (await Reported(Probe, Method(Raw("string", "needle", "first", "second"), "        " + use))).ShouldBeEmpty();
    }

    [Test]
    public async Task A_one_line_raw_literal_another_name_a_field_and_other_trees_are_not_reported()
    {
        (await Reported(Probe, Method(Raw("var", "needle", "only one line"), "        text.ShouldContain(needle);"))).ShouldBeEmpty();
        (await Reported(Probe, Method(Raw("var", "needle", "first", "second"), "        text.ShouldContain(needleText); text.ShouldBe(needle);"))).ShouldBeEmpty();
        (await Reported("src/Antiphon.Tool/Probe.cs", Method(Raw("var", "needle", "first", "second"), "        text.Contains(needle);"))).ShouldBeEmpty();
        (await Reported(Probe, "class C\n{\n    private const string Expected = " + Q + "\n        first\n        second\n        " + Q + ";\n"
            + "    void M(string written) => written.ShouldContain(Expected);\n}\n")).ShouldBeEmpty("a field is expected output, not a source needle");
    }
}
