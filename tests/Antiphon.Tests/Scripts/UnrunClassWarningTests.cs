using System.Collections;
using System.Xml.Linq;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>CARD-2810: the release report names classes with no real result in the last 14 days. The warning is not a gate.</summary>
[Category("Unit")]
public sealed class UnrunClassWarningTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public void Names_classes_without_a_passed_or_failed_result_by_reason()
    {
        UnrunClassWarning.Bucket("Linux-only by construction: bash. The case remains required on Linux.").ShouldBe(UnrunClassWarning.LinuxOnly);
        UnrunClassWarning.Bucket("real headed provider canary").ShouldBe(UnrunClassWarning.OptInCanary);
        UnrunClassWarning.Bucket("manual benchmark placeholder").ShouldBe(UnrunClassWarning.Other);

        var text = UnrunClassWarning.Render(new[]
        {
            Row("RanAlready", 4, "Linux-only by construction: sample. The case remains required on Linux."),
            Row("VolumeRetirementContentTests", 36, "Linux-only by construction: deletion. The case remains required on Linux."),
            Row("OutputDistillationApplyCanaryTests", 2, "real headed provider canary"),
            Row("ManualBenchmarkTests", 1, "manual benchmark placeholder"),
        }, new HashSet<string>(StringComparer.Ordinal) { "RanAlready" });

        text.ShouldContain(UnrunClassWarning.Heading);
        var linux = text.IndexOf(UnrunClassWarning.LinuxOnly, StringComparison.Ordinal);
        var canary = text.IndexOf(UnrunClassWarning.OptInCanary, StringComparison.Ordinal);
        var other = text.IndexOf(UnrunClassWarning.Other, StringComparison.Ordinal);
        (linux >= 0 && linux < canary && canary < other).ShouldBeTrue(text);
        text.ShouldContain("- VolumeRetirementContentTests (36 methods)");
        text.ShouldContain("- OutputDistillationApplyCanaryTests (2 methods)");
        text.ShouldContain("- ManualBenchmarkTests (1 method)");
        text.ShouldNotContain("RanAlready");
    }

    [Test]
    public void Trx_evidence_in_the_window_is_a_real_result()
    {
        var root = Path.Combine(Path.GetTempPath(), "card-2810-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var recent = Path.Combine(root, "recent.trx");
            var stale = Path.Combine(root, "stale.trx");
            File.WriteAllText(recent, Trx(("PresentTests", "Ran", "Passed"), ("PresentTests", "Also", "NotExecuted"), ("AbsentTests", "Skipped", "NotExecuted")));
            File.WriteAllText(stale, Trx(("StaleTests", "Old", "Failed")));
            File.SetLastWriteTimeUtc(recent, Now.UtcDateTime);
            File.SetLastWriteTimeUtc(stale, Now.UtcDateTime.AddDays(-15));
            File.WriteAllText(Path.Combine(root, "broken.trx"), "not xml");
            File.SetLastWriteTimeUtc(Path.Combine(root, "broken.trx"), Now.UtcDateTime);
            File.WriteAllText(Path.Combine(root, "suite.discovery.json"),
                """{"nodes":[{"type":"AbsentTests","method":"One"},{"type":"AbsentTests","method":"Two"},{"type":"AbsentTests","method":"One"}]}""");
            File.SetLastWriteTimeUtc(Path.Combine(root, "suite.discovery.json"), Now.UtcDateTime);

            var text = UnrunClassWarning.FromRelease(root, new[]
            {
                Exclusion("PresentTests", "Linux-only by construction: ran. The case remains required on Linux."),
                Exclusion("AbsentTests", "Linux-only by construction: never. The case remains required on Linux."),
                Exclusion("StaleTests", "opt-in canary"),
                Exclusion("ListedTests", "opt-in canary", "OnlyMethod"),
            }, Now);

            text.ShouldContain("- AbsentTests (2 methods)");
            text.ShouldContain("- ListedTests (1 method)");
            text.ShouldContain("- StaleTests (0 methods)");
            text.ShouldContain(UnrunClassWarning.LinuxOnly);
            text.ShouldContain(UnrunClassWarning.OptInCanary);
            text.ShouldNotContain("PresentTests");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void The_release_notes_include_the_warning()
    {
        var manifest = new Hashtable { ["sha"] = "abc", ["tag"] = "v1.20261228.0" };
        var warning = UnrunClassWarning.Heading + Environment.NewLine + "- SampleTests (3 methods)" + Environment.NewLine;
        var notes = ReleasePublish.NotesBody(manifest, "", new[] { "abcdef0 subject" }, warning);
        notes.ShouldContain("- SampleTests (3 methods)");
        notes.ShouldContain("Commits");
        notes.ShouldContain("- abcdef0 subject");
    }

    private static UnrunClassWarning.ClassRow Row(string name, int methods, string reason) =>
        new() { Name = name, Methods = methods, Reason = reason };

    private static AuthorityExclusion Exclusion(string name, string reason, params string[] methods) =>
        new() { Suite = "antiphon", Class = name, Reason = reason, Owner = "CARD-2810", Methods = methods };

    private static string Trx(params (string Class, string Method, string Outcome)[] rows)
    {
        var definitions = new XElement("TestDefinitions");
        var results = new XElement("Results");
        for (var i = 0; i < rows.Length; i++)
        {
            var id = (i + 1).ToString();
            definitions.Add(new XElement("UnitTest", new XAttribute("id", id),
                new XElement("TestMethod", new XAttribute("className", "Ns." + rows[i].Class), new XAttribute("name", rows[i].Method))));
            results.Add(new XElement("UnitTestResult", new XAttribute("testId", id), new XAttribute("outcome", rows[i].Outcome)));
        }
        return new XDocument(new XElement("TestRun", definitions, results)).ToString();
    }
}
