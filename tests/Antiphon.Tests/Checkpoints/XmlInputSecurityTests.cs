using System.Xml;
using Antiphon.Checkpoints;
using Antiphon.Checkpoints.Coverage;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class XmlInputSecurityTests : CheckpointTestBase
{
    [Test]
    public void diagnostic_reader_refuses_declarations_and_retains_literal_controls()
    {
        var path = Path.Combine(TempDir(), "input.trx");
        foreach (var item in C1217ConditionalSkipFixture.DtdCases(C1217ConditionalSkipFixture.UnavailableTrx))
        {
            File.WriteAllText(path, item.Xml);
            var parsed = TrxReport.Parse(path);
            parsed.ExitCode.ShouldBe(item.Expected, "R3-1:diagnostic:" + item.Key);
            parsed.Ok.ShouldBe(item.Expected == 0, "R3-1:diagnostic-verdict:" + item.Key);
            File.ReadAllText(path).ShouldBe(item.Xml);
        }
    }

    private static readonly string[] Declarations =
    [
        "<!DOCTYPE Project>",
        "<!DOCTYPE Project [<!ENTITY reason 'text'>]>",
        "<!DOCTYPE Project SYSTEM 'file:///nonexistent-c1217.xml'>",
        "<!DOCTYPE Project [<!ENTITY reason SYSTEM 'file:///nonexistent-c1217.xml'>]>",
    ];

    [Test]
    public void project_readers_refuse_declarations_after_an_accepted_control()
    {
        var root = TempDir();
        var path = Path.Combine(root, "Sample.csproj");
        const string project = "<Project><ItemGroup><PackageReference Include=\"TUnit\" /></ItemGroup></Project>";
        foreach (var prefix in new[] { "", "<!-- <!DOCTYPE Project> -->" })
        {
            File.WriteAllText(path, prefix + project);
            RepeatRequest.CanonicalProject(root, path).ShouldBe(path, "R3-1:repeat-project-control");
            ProjectWriteRoots.TryCollect(root, path, "bin-security/", out _).ShouldBeNull("R3-1:closure-control");
        }
        foreach (var declaration in Declarations)
        {
            File.WriteAllText(path, declaration + project);
            Should.Throw<XmlException>(() => RepeatRequest.CanonicalProject(root, path), "R3-1:repeat-project:" + declaration);
            ProjectWriteRoots.TryCollect(root, path, "bin-security/", out _).ShouldBe(ProjectWriteRoots.ClosureRefusal, "R3-1:closure:" + declaration);
        }
    }

    [Test]
    public void coverage_project_reader_refuses_declarations_after_an_accepted_control()
    {
        var root = TempDir();
        var world = PlanCoverageFixture.WriteWorld(root);
        var path = Path.Combine(root, "tests", "Sample", "Sample.csproj");
        var command = new CoverageCommand();
        foreach (var prefix in new[] { "", "<!-- <!DOCTYPE Project> -->" })
        {
            File.WriteAllText(path, prefix + "<Project />");
            command.Run(root, world.Plan, output: new StringWriter()).ShouldBe(0, "R3-1:coverage-control");
        }
        foreach (var declaration in Declarations)
        {
            File.WriteAllText(path, declaration + "<Project />");
            var output = new StringWriter();
            command.Run(root, world.Plan, output: output).ShouldBe(2, "R3-1:coverage-project:" + declaration + output);
        }
    }

    // CARD-2586: TRX readers are bounded by the 64 MiB receipt read bound, not the 16 Mi project-file limit.
    private const int OldCap = 16 * 1024 * 1024;
    private const int TrxCap = 64 * 1024 * 1024;
    private const string TeamTest = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    [Test]
    public void diagnostic_reader_bounds_the_document_without_requiring_strict_structure()
    {
        var path = Path.Combine(TempDir(), "input.trx");
        File.WriteAllText(path, "<TestRun><Note>ordinary diagnostic</Note></TestRun>");
        TrxReport.Parse(path).Ok.ShouldBeTrue("R3-1:diagnostic-structure-control");
        var parsed = TrxReport.ParseBytes(Padded("<TestRun><Note>", TrxCap, "</Note></TestRun>"));
        parsed.Ok.ShouldBeFalse("C2586:diagnostic-document-limit");
        parsed.ExitCode.ShouldBe(2);
        parsed.Error.ShouldNotBeNull().ShouldContain("malformed TRX");
    }

    [Test]
    public void diagnostic_reader_counts_a_trx_over_the_old_cap()
    {
        // Three results whose StdOut pushes the document past 16 Mi characters, as in the 21 MB rc TRX.
        var stdout = new string('o', OldCap / 3 + 1024);
        var text = $"""
            <TestRun xmlns="{TeamTest}"><Results>
            <UnitTestResult testId="p" executionId="ep" outcome="Passed" duration="00:00:01"><Output><StdOut>{stdout}</StdOut></Output></UnitTestResult>
            <UnitTestResult testId="f" executionId="ef" outcome="Failed" duration="00:00:02"><Output><StdOut>{stdout}</StdOut><ErrorInfo><Message>boom</Message></ErrorInfo></Output></UnitTestResult>
            <UnitTestResult testId="s" executionId="es" outcome="NotExecuted" duration="00:00:00"><Output><StdOut>{stdout}</StdOut></Output></UnitTestResult>
            </Results><TestDefinitions>
            <UnitTest id="p"><TestMethod className="N.C" name="ran" /></UnitTest>
            <UnitTest id="f"><TestMethod className="N.C" name="broke" /></UnitTest>
            <UnitTest id="s"><TestMethod className="N.C" name="skipped" /></UnitTest>
            </TestDefinitions><ResultSummary outcome="Failed"><Counters total="3" executed="2" passed="1" failed="1" notExecuted="1" /></ResultSummary></TestRun>
            """;
        text.Length.ShouldBeGreaterThan(OldCap, "C2586:fixture-over-old-cap");

        var parsed = TrxReport.ParseBytes(System.Text.Encoding.UTF8.GetBytes(text));
        parsed.Error.ShouldBeNull("C2586:large-trx-accepted");
        parsed.Ok.ShouldBeTrue();
        parsed.Executed.ShouldBe(2, "C2586:executed");
        parsed.Passed.ShouldBe(1);
        parsed.Failed.ShouldBe(1);
        parsed.Skipped.ShouldBe(1);
        parsed.ExecutedNames.ShouldBe(["N.C.ran", "N.C.broke"]);
        parsed.FailureNames.ShouldBe(["N.C.broke"]);

        // The larger bound admits no declarations: a DTD/entity bomb on the same large document is still refused.
        foreach (var declaration in new[]
        {
            "<!DOCTYPE TestRun [<!ENTITY a 'lol'><!ENTITY b '&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;'><!ENTITY c '&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;'>]>",
            "<!DOCTYPE TestRun [<!ENTITY x SYSTEM 'file:///etc/passwd'>]>",
        })
        {
            var bomb = TrxReport.ParseBytes(System.Text.Encoding.UTF8.GetBytes(declaration + text.Replace("<Message>boom</Message>", "<Message>&c;&x;</Message>", StringComparison.Ordinal)));
            bomb.Ok.ShouldBeFalse("C2586:large-dtd-refused:" + declaration);
            bomb.ExitCode.ShouldBe(2);
            bomb.Executed.ShouldBe(0);
        }
    }

    [Test]
    public void strict_reader_accepts_a_trx_over_the_old_cap_and_keeps_the_bound()
    {
        var padded = C1217ConditionalSkipFixture.UnavailableTrx.Replace("<Results>",
            "<!-- " + new string('p', OldCap + 1024) + " --><Results>", StringComparison.Ordinal);
        padded.Length.ShouldBeGreaterThan(OldCap, "C2586:strict-fixture-over-old-cap");
        var strict = StrictTrxReport.ParseText(padded, 3);
        strict.Error.ShouldBeNull("C2586:strict-large-trx-accepted");
        strict.Ok.ShouldBeTrue();
        (strict.Executed, strict.Passed, strict.Skipped).ShouldBe((1, 1, 2));

        var bomb = StrictTrxReport.ParseText("<!DOCTYPE TestRun [<!ENTITY reason 'text'>]>" + padded, 3);
        bomb.Ok.ShouldBeFalse("C2586:strict-large-dtd-refused");

        var over = StrictTrxReport.ParseText(new string(' ', TrxCap + 1), 3);
        over.Ok.ShouldBeFalse();
        over.Error.ShouldBe("strict TRX document limit", "C2586:strict-document-limit");
    }

    [Test]
    public void project_readers_keep_the_16_mi_character_limit()
    {
        Should.Throw<XmlException>(() => SecureXml.Parse("<Project><!-- " + new string('x', OldCap) + " --></Project>"),
            "C2586:project-document-limit");
    }

    private static byte[] Padded(string prefix, int fill, string suffix)
    {
        var head = System.Text.Encoding.ASCII.GetBytes(prefix);
        var tail = System.Text.Encoding.ASCII.GetBytes(suffix);
        var bytes = new byte[head.Length + fill + tail.Length];
        head.CopyTo(bytes, 0);
        bytes.AsSpan(head.Length, fill).Fill((byte)'x');
        tail.CopyTo(bytes, head.Length + fill);
        return bytes;
    }
}
