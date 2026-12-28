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

    [Test]
    public void Discovery_names_a_carried_a_never_selected_and_a_skipped_class()
    {
        var root = FreshRoot();
        try
        {
            WriteTrx(root, "recent.trx", Now, ("SkippedOnly", "One", "NotExecuted"), ("RanNow", "One", "Passed"));
            WriteTrx(root, "stale.trx", Now.AddDays(-20), ("CarriedOld", "Old", "Passed"));
            WriteDiscovery(root, "antiphon-profile.discovery.json", "NeverSelected", "CarriedOld", "SkippedOnly", "RanNow");
            var text = UnrunClassWarning.FromRelease(root, Array.Empty<AuthorityExclusion>(), Now);
            text.ShouldContain(UnrunClassWarning.NotSelected);
            text.ShouldContain("NeverSelected");
            text.ShouldContain("CarriedOld");
            text.ShouldContain("SkippedOnly");
            text.ShouldNotContain("RanNow");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void An_excluded_method_is_named_when_the_class_otherwise_ran()
    {
        var root = FreshRoot();
        try
        {
            var methods = Enumerable.Range(1, 12).Select(i => "M" + i.ToString("00")).ToArray();
            WriteTrx(root, "recent.trx", Now, ("ClassX", "M04", "Passed"));
            WriteDiscovery(root, "classx-profile.discovery.json", methods.Select(m => ("ClassX", m)).ToArray());
            var row = Exclusion("ClassX", "manual benchmark placeholder", "M01", "M02", "M03");
            var text = UnrunClassWarning.FromRelease(root, new[] { row }, Now);
            text.ShouldContain("ClassX: 3 of 12 methods without a result");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void A_windows_exclusion_is_bucketed_by_platform()
    {
        var root = FreshRoot();
        try
        {
            WriteTrx(root, "recent.trx", Now, ("AnchorTests", "Ok", "Passed"));
            var row = Exclusion("OwedTests", "The timeout boundary is proven only off Windows.");
            row.Platform = "windows";
            var text = UnrunClassWarning.FromRelease(root, new[] { row }, Now);
            var linux = text.IndexOf(UnrunClassWarning.LinuxOnly, StringComparison.Ordinal);
            var name = text.IndexOf("- OwedTests", StringComparison.Ordinal);
            (linux >= 0 && name > linux).ShouldBeTrue(text);
            text.ShouldNotContain(UnrunClassWarning.Other);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void A_long_bucket_names_its_count_and_the_twenty_oldest()
    {
        var root = FreshRoot();
        try
        {
            WriteTrx(root, "recent.trx", Now, ("AnchorTests", "Ok", "Passed"));
            var rows = new List<AuthorityExclusion> { Exclusion("ZNever", "manual benchmark placeholder") };
            WriteTrx(root, "newest.trx", Now.AddDays(-16), ("ANewest", "Old", "Failed"));
            rows.Add(Exclusion("ANewest", "manual benchmark placeholder"));
            for (var i = 1; i <= 19; i++)
            {
                var name = "B" + i.ToString("00");
                WriteTrx(root, name + ".trx", Now.AddDays(-16 - i), (name, "Old", "Failed"));
                rows.Add(Exclusion(name, "manual benchmark placeholder"));
            }
            var text = UnrunClassWarning.FromRelease(root, rows, Now);
            text.ShouldContain("21 classes");
            text.ShouldContain("- ZNever");
            text.ShouldNotContain("ANewest");
            var never = text.IndexOf("- ZNever", StringComparison.Ordinal);
            var later = text.IndexOf("- B19", StringComparison.Ordinal);
            (never >= 0 && later > never).ShouldBeTrue(text);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void An_empty_missing_or_unreadable_window_says_it_could_not_judge()
    {
        var missing = UnrunClassWarning.FromRelease(Path.Combine(Path.GetTempPath(), "card-2810-missing-" + Guid.NewGuid().ToString("N")), new[] { Exclusion("SecretTests", "opt-in canary") }, Now);
        missing.ShouldBe("could not judge: the release root is missing (0 files, 0 folders unreadable)" + Environment.NewLine);
        missing.ShouldNotContain("SecretTests");

        var empty = FreshRoot();
        try
        {
            var text = UnrunClassWarning.FromRelease(empty, new[] { Exclusion("SecretTests", "opt-in canary") }, Now);
            text.ShouldBe("could not judge: no TRX in the last 14 days (0 files, 0 folders unreadable)" + Environment.NewLine);
            text.ShouldNotContain("SecretTests");
        }
        finally
        {
            Directory.Delete(empty, true);
        }

        var stale = FreshRoot();
        try
        {
            WriteTrx(stale, "stale.trx", Now.AddDays(-20), ("SecretTests", "Old", "Passed"));
            var text = UnrunClassWarning.FromRelease(stale, new[] { Exclusion("SecretTests", "opt-in canary") }, Now);
            text.ShouldBe("could not judge: no TRX in the last 14 days (0 files, 0 folders unreadable)" + Environment.NewLine);
            text.ShouldNotContain("SecretTests");
        }
        finally
        {
            Directory.Delete(stale, true);
        }

        var broken = FreshRoot();
        try
        {
            var path = Path.Combine(broken, "broken.trx");
            File.WriteAllText(path, "not xml");
            File.SetLastWriteTimeUtc(path, Now.UtcDateTime);
            var text = UnrunClassWarning.FromRelease(broken, new[] { Exclusion("SecretTests", "opt-in canary") }, Now);
            text.ShouldBe("could not judge: the evidence could not be read (1 file, 0 folders unreadable)" + Environment.NewLine);
            text.ShouldNotContain("SecretTests");
        }
        finally
        {
            Directory.Delete(broken, true);
        }

        var hiddenRoot = FreshRoot();
        var hidden = Path.Combine(hiddenRoot, "hidden");
        Directory.CreateDirectory(hidden);
        try
        {
            WriteTrx(hidden, "pass.trx", Now, ("HiddenTests", "Ok", "Passed"));
            WriteTrx(hiddenRoot, "visible.trx", Now, ("AnchorTests", "Ok", "Passed"));
            File.SetUnixFileMode(hidden, UnixFileMode.None);
            var text = UnrunClassWarning.FromRelease(hiddenRoot, new[] { Exclusion("HiddenTests", "opt-in canary") }, Now);
            text.ShouldBe("could not judge: the evidence could not be read (0 files, 1 folder unreadable)" + Environment.NewLine);
            text.ShouldNotContain("HiddenTests");
        }
        finally
        {
            File.SetUnixFileMode(hidden, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(hiddenRoot, true);
        }
    }

    [Test]
    public void The_notes_keep_one_line_when_the_warning_does_not_fit()
    {
        var manifest = new Hashtable { ["sha"] = "abc", ["tag"] = "v1.20261228.0" };
        var warning = UnrunClassWarning.Heading + Environment.NewLine + "- UniqueUnrunClass (3 methods)" + Environment.NewLine + new string('y', 200_000);
        var notes = ReleasePublish.NotesBody(manifest, "", new[] { "abcdef0 subject" }, warning);
        notes.ShouldContain(UnrunClassWarning.Heading);
        notes.ShouldNotContain("UniqueUnrunClass");
        notes.ShouldContain("Commits");
        notes.ShouldContain("- abcdef0 subject");
    }

    private static UnrunClassWarning.ClassRow Row(string name, int methods, string reason) =>
        new() { Name = name, Methods = methods, Reason = reason };

    private static AuthorityExclusion Exclusion(string name, string reason, params string[] methods) =>
        new() { Suite = "antiphon", Class = name, Reason = reason, Owner = "CARD-2810", Methods = methods };

    private static string FreshRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "card-2810-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void WriteTrx(string dir, string name, DateTimeOffset written, params (string Class, string Method, string Outcome)[] rows)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, Trx(rows));
        File.SetLastWriteTimeUtc(path, written.UtcDateTime);
    }

    private static void WriteDiscovery(string dir, string name, params string[] classes) =>
        WriteDiscovery(dir, name, classes.Select(c => (c, "One")).ToArray());

    private static void WriteDiscovery(string dir, string name, params (string Class, string Method)[] nodes)
    {
        var body = string.Join(",", nodes.Select(n => "{\"type\":" + System.Text.Json.JsonSerializer.Serialize(n.Class) + ",\"method\":" + System.Text.Json.JsonSerializer.Serialize(n.Method) + "}"));
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "{\"nodes\":[" + body + "]}");
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime);
    }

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
